namespace IndustrialDataSim.Core.Design;

/// <summary>
/// Where a story event shows in a plant's data, worked out from the design alone: the tags
/// to trend for it and a one-line description. The engine uses it for the moments of a run
/// (DesignStories.cs, BuildMoments), and the design-file service for upcoming occurrences
/// that have not run yet, so both name the same tags for the same event.
/// </summary>
public static class DesignStoryLinks
{
    /// <summary>Tags listed per event at most: enough to trend, few enough to read.</summary>
    public const int MaxTags = 6;

    /// <summary>
    /// The failure mode a <c>fail</c> or <c>degrade</c> event acts on: the failure with the
    /// target's id, else the first failure (in declaration order) of the asset with that id.
    /// The engine looks failures up in the same order.
    /// </summary>
    public static DesignFailure? FailureOf(PlantDesign design, string target) =>
        design.Failures.FirstOrDefault(f => f.Id == target)
        ?? (design.Assets.Any(a => a.Id == target) ? design.Failures.FirstOrDefault(f => f.Asset == target) : null);

    /// <summary>
    /// The tags to look at for a story event, at most <see cref="MaxTags"/>, in this order:
    /// the target itself when it is a tag; the failure's symptom tags for a fail or degrade;
    /// every tag of the asset involved (the target asset, the failure's asset, the
    /// operation's asset or the tag's asset); for a material, the tags of the assets that
    /// make or use it.
    /// </summary>
    public static IReadOnlyList<string> Tags(PlantDesign design, DesignStoryEvent storyEvent)
    {
        var tags = new List<string>();
        var failure = FailureOf(design, storyEvent.Target);
        if (design.Signals.Any(s => s.Tag == storyEvent.Target)) tags.Add(storyEvent.Target);
        if (failure is not null && storyEvent.Kind is StoryEventKind.Fail or StoryEventKind.Degrade)
            tags.AddRange(failure.Symptoms.Select(s => s.Signal));
        string? asset = design.Assets.Any(a => a.Id == storyEvent.Target) ? storyEvent.Target
            : failure is not null ? failure.Asset
            : design.Operations.FirstOrDefault(o => o.Id == storyEvent.Target)?.Asset
            ?? design.Signals.FirstOrDefault(s => s.Tag == storyEvent.Target)?.Asset;
        if (asset is not null) tags.AddRange(design.Signals.Where(s => s.Asset == asset).Select(s => s.Tag));
        if (design.Materials.Any(m => m.Id == storyEvent.Target))
        {
            var makers = design.Operations.Where(o => o.Produces.Concat(o.Consumes).Any(f => f.Material == storyEvent.Target)).Select(o => o.Asset).ToHashSet(StringComparer.Ordinal);
            tags.AddRange(design.Signals.Where(s => s.Asset is { } a && makers.Contains(a)).Select(s => s.Tag));
        }
        return tags.Distinct(StringComparer.Ordinal).Take(MaxTags).ToList();
    }

    /// <summary>What the event shows: its <c>reveals</c> text, else a plain sentence for its kind.</summary>
    public static string Describe(DesignStoryEvent storyEvent) => storyEvent.Reveals ?? storyEvent.Kind switch
    {
        StoryEventKind.Fail => $"{storyEvent.Target} fails.",
        StoryEventKind.Degrade => $"{storyEvent.Target} starts to degrade before it fails.",
        StoryEventKind.Shift => $"{storyEvent.Target} shifts.",
        StoryEventKind.Hold => $"A quality check on {storyEvent.Target} fails and opens a hold.",
        StoryEventKind.RedHerring => $"{storyEvent.Target} shows an anomaly that is not the cause.",
        StoryEventKind.HiddenCause => $"{storyEvent.Target} changes; this is the underlying cause.",
        _ => $"Note on {storyEvent.Target}."
    };
}
