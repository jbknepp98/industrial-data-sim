using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Web;

/// <summary>Which step of a rebuild in place failed, if any (<see cref="PlantBuild.ReplaceInPlace"/>).</summary>
internal enum ReplaceFailure
{
    None,
    /// <summary>The plant's own Dataset could not be emptied. Nothing was dropped; the old plant was restarted if it ran.</summary>
    Dataset,
    /// <summary>The old tables were dropped, but the new model could not be admitted. The plant is gone until it is built again.</summary>
    Admit
}

/// <summary>
/// The outcome of <see cref="PlantBuild.ReplaceInPlace"/>. On success <see cref="Registration"/>
/// is the new plant's; <see cref="Dataset"/> is the Dataset it writes to and
/// <see cref="EmptiedDataset"/> the one that was emptied (only a Dataset the page created).
/// </summary>
internal sealed record ReplaceResult(ReplaceFailure Failure, string? FailureMessage, PlantRegistration? Registration,
    int DroppedTables, string? EmptiedDataset, string? Dataset);

/// <summary>
/// The steps every page build shares, whoever asked for it: the interview's Approve (2.0 plan
/// or 3.0 design), its rebuild in place, and the design-file service (DesignFileService.cs).
/// Each caller checks its own request first and words its own errors; the order of the steps
/// and the rollback live here once, so the paths cannot drift apart.
///
/// Order of a new build: claim the plant's own Dataset (a name Historian already has is
/// refused, so the page never writes to a Dataset it did not create), admit the tables
/// (on failure the new Dataset is deleted again), then the caller records ownership, and
/// <see cref="RegisterAndHost"/> starts it.
/// </summary>
internal static class PlantBuild
{
    /// <summary>The anchor of a new build: now, in whole seconds like the CLI. The history ends here.</summary>
    public static DateTimeOffset AnchorNow(WebServices services)
    {
        var now = services.Clock();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    /// <summary>
    /// Creates the plant's own Dataset, named like the simulation. Taken is true when
    /// Historian already has a Dataset of that name (nothing was created). Dataset is null
    /// when the page has no Historian (tests that deliver rows only).
    /// </summary>
    public static async Task<(bool Taken, string? Dataset)> ClaimDataset(WebServices services, string simulation, CancellationToken stop)
    {
        if (services.Datasets is not { } datasets) return (false, null);
        if (await datasets.Exists(simulation, stop)) return (true, null);
        try { await datasets.Create(simulation, stop); }
        catch (RuntimeFailure failure) when (failure.Error.Code == "historian.dataset_exists") { return (true, null); }
        return (false, simulation);
    }

    /// <summary>
    /// Admits the plant's tables. If admission fails, the Dataset this build just created is
    /// deleted again (a failed cleanup is logged with what to do) and the failure is rethrown.
    /// </summary>
    public static async Task<PlantRegistration> AdmitOrRelease(WebServices services, IPlantRuntimeModel model, string modelJson, string? createdDataset)
    {
        try { return services.Plants.Admit(model, modelJson); }
        catch (RuntimeFailure)
        {
            if (createdDataset is not null)
            {
                try { await services.Datasets!.Delete(createdDataset, CancellationToken.None); }
                catch (RuntimeFailure cleanup) { services.Log.Write("plant.dataset_cleanup_failed", model.Simulation, new { code = cleanup.Error.Code, message = $"The plant was not admitted, and its new Dataset {createdDataset} could not be deleted again: {cleanup.Message} Delete it in Historian → Datasets." }); }
            }
            throw;
        }
    }

    /// <summary>Records the plant in the web registry (with the interview that owns it and its Dataset) and starts hosting it.</summary>
    public static void RegisterAndHost(WebServices services, PlantHostingService hosting, string simulation, Guid interviewId, string? createdDataset)
    {
        services.Registry.Add(simulation, interviewId, createdDataset ?? services.Dataset, datasetCreated: createdDataset is not null);
        hosting.StartPlant(simulation);
    }

    /// <summary>
    /// Replaces a running plant with a new model under the same name: stop it, empty its own
    /// Dataset (delete and create it again, same name and purge age), drop its tables, admit
    /// the new model, register and start it. Connect and Atlas setups that use its tables and
    /// tags keep working; the old data is gone. A failure before the tables are dropped leaves
    /// the old plant as it was and restarts it if it was running. The caller has checked
    /// ownership and that <paramref name="model"/> has the plant's name.
    /// </summary>
    public static async Task<ReplaceResult> ReplaceInPlace(WebServices services, PlantHostingService hosting, string existing,
        IPlantRuntimeModel model, string modelJson, Guid interviewId)
    {
        var entry = services.Registry.Find(existing);
        bool wasEnabled = entry?.HostingEnabled != false;
        await hosting.StopPlant(existing);
        string? dataset = entry?.DatasetCreated == true && services.Datasets is not null ? entry.Dataset : null;
        if (dataset is not null)
        {
            try
            {
                await services.Datasets!.Delete(dataset, CancellationToken.None);
                await services.Datasets.Create(dataset, CancellationToken.None);
            }
            catch (RuntimeFailure failure)
            {
                if (wasEnabled) hosting.StartPlant(existing);
                services.Log.Write("plant.rebuild_failed", existing, new { step = "dataset", code = failure.Error.Code });
                return new(ReplaceFailure.Dataset, failure.Message, null, 0, dataset, dataset);
            }
        }
        int dropped = services.Plants.Remove(existing);
        hosting.Forget(existing);
        PlantRegistration registration;
        try { registration = services.Plants.Admit(model, modelJson); }
        catch (RuntimeFailure failure)
        {
            services.Log.Write("plant.rebuild_failed", existing, new { step = "admit", code = failure.Error.Code, droppedTables = dropped });
            return new(ReplaceFailure.Admit, failure.Message, null, dropped, dataset, dataset ?? entry?.Dataset ?? services.Dataset);
        }
        string? target = dataset ?? entry?.Dataset ?? services.Dataset;
        services.Registry.Add(existing, interviewId, target, datasetCreated: dataset is not null);
        services.Registry.SetHostingEnabled(existing, true);
        hosting.StartPlant(existing);
        return new(ReplaceFailure.None, null, registration, dropped, dataset, target);
    }
}
