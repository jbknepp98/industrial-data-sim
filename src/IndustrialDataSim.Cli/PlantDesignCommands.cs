using System.Globalization;
using System.Text.Json;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Validation;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Cli;

public static partial class CliApplication
{
    /// <summary>
    /// plant design validate | preview | build: 3.0 plant designs (kind "plant-design").
    /// validate and preview are offline; build admits the design to flow_data_sim with the
    /// same rules as plant build and records engine "design", after which plant sync,
    /// status, run and remove work on it like on any plant. The anchor is "now" unless
    /// given: the history starts at anchor minus the design's backfill.
    /// </summary>
    private static int RunPlantDesignCommand(string[] args, TextWriter output)
    {
        string action = args.Length > 2 ? args[2] : "";
        bool shape = action switch
        {
            "validate" or "build" => args.Length is 4 or 5,
            "preview" => args.Length is >= 5 and <= 7,
            _ => false
        };
        if (!shape)
        {
            WriteResult(output, [new("cli.usage", "$", PlantUsage)]);
            return 2;
        }
        int hours = 24;
        if (action == "preview" && args.Length >= 6 &&
            (!int.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out hours) || hours > 720))
        {
            WriteResult(output, [new("cli.usage", "$", "hoursAfterAnchor must be a whole number from 0 through 720. " + PlantUsage)]);
            return 2;
        }
        string? anchorText = action == "preview" ? (args.Length == 7 ? args[6] : null) : (args.Length == 5 ? args[4] : null);
        var anchor = ParseAnchor(anchorText);
        if (anchor is null)
        {
            WriteResult(output, [new("cli.usage", "$", "anchorUtc must be an ISO 8601 UTC time ending in Z. " + PlantUsage)]);
            return 2;
        }
        var input = ReadPlainFile(args[3]);
        if (input.Error is not null)
        {
            WriteResult(output, [input.Error]);
            return input.ExitCode;
        }
        var loaded = DesignLoader.Load(input.Json!, anchor.Value);
        if (!loaded.IsValid)
        {
            WriteResult(output, loaded.Errors);
            return 1;
        }
        var model = new DesignRuntimeModel(loaded.Design!);
        return action switch
        {
            "validate" => WriteResponse(output, new
            {
                schemaVersion = 1, valid = true, errors = Array.Empty<ValidationError>(), simulation = model.Simulation, engine = model.Engine,
                tablePrefix = model.TablePrefix, startUtc = model.StartUtc, anchorUtc = model.AnchorUtc,
                areas = model.Design.Areas.Count, assets = model.Design.Assets.Count,
                tables = model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList(), tags = model.Tags.Count
            }, new("cli.output_limit", "$", "Response too large.")) ? 0 : 1,
            "preview" => PreviewDesign(model, args[4], hours, output),
            _ => BuildDesign(model, input.Json!, output)
        };
    }

    /// <summary>Runs the design from its start to anchor + hours, writes the preview report to a file and prints a small summary. Writes nothing else.</summary>
    private static int PreviewDesign(DesignRuntimeModel model, string target, int hours, TextWriter output)
    {
        var run = DesignEngine.Run(model.Design, model.AnchorUtc.AddHours(hours));
        var report = DesignPreview.Build(run);
        try
        {
            using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, report, JsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            WriteResult(output, [new("plant.preview_unwritable", "$", "Could not write the preview file. Check that its folder exists and that you have write permission.")]);
            return 3;
        }
        return WriteResponse(output, new
        {
            schemaVersion = 1, valid = true, errors = Array.Empty<ValidationError>(), simulation = model.Simulation, engine = model.Engine,
            startUtc = run.StartUtc, endUtc = run.EndUtc, anchorUtc = model.AnchorUtc,
            rows = report.Tables.ToDictionary(t => model.TablePrefix + t.Name, t => t.Rows),
            failures = run.Failures.Count, changes = run.Changes.Count, tags = report.Tags.Count,
            tagsOutOfRange = report.OutOfRange.Count, storyMoments = report.Moments.Count, issues = report.Issues.Count,
            notice = "Preview written. Nothing was written to Historian or Postgres."
        }, new("cli.output_limit", "$", "Response too large.")) ? 0 : 1;
    }

    /// <summary>Admits the design: creates its core and domain tables with its prefix and registers it with engine "design".</summary>
    private static int BuildDesign(DesignRuntimeModel model, string json, TextWriter output)
    {
        object result;
        try
        {
            using var store = PlantStore.FromEnvironment();
            var registration = store.Admit(model, json);
            result = new
            {
                registration.Simulation, registration.Engine, registration.TablePrefix, registration.AnchorUtc, registration.StartUtc,
                tables = PlantStore.RecordedTables(registration),
                message = "Plant design admitted and its tables created. No rows or tags were written; run plant sync or plant run."
            };
        }
        catch (RuntimeFailure failure)
        {
            WriteResult(output, [new(failure.Error.Code, "$", failure.Error.Message)]);
            return 1;
        }
        return WriteResponse(output, new { schemaVersion = 1, valid = true, errors = Array.Empty<ValidationError>(), result },
            new("cli.output_limit", "$", "Response too large.")) ? 0 : 1;
    }
}
