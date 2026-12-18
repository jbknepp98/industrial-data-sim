using System.Text.Json.Nodes;
using IndustrialDataSim.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace IndustrialDataSim.Web;

/// <summary>
/// The design-file endpoints: thin HTTP over <see cref="DesignFileService"/>. A design file
/// travels in a JSON body as <c>{"design": { … }}</c> (the file as an object, or as a string
/// holding it), with the options beside it. These routes accept bodies up to
/// <see cref="MaxDesignFileRequestBytes"/>; every other route keeps the 64 KiB limit. The host,
/// origin and content-type guard applies as everywhere. Errors are <c>{error: {code, message}}</c>,
/// plus <c>errors</c> (code, path, message) when a design did not validate.
/// </summary>
public static partial class WebApp
{
    /// <summary>Request limit of the design-file routes: a design file up to 2 MiB.</summary>
    public const long MaxDesignFileRequestBytes = DesignFileService.MaxDesignBytes;

    private static void MapDesignFiles(WebApplication app, DesignFileService designFiles)
    {
        app.MapPost("/api/design-files/validate", Handler(context =>
            WithDesign(context, (design, _) => Task.FromResult(Results.Json(designFiles.Validate(design), Json)))));

        app.MapPost("/api/design-files/preview", Handler(context =>
            WithDesign(context, (design, body) =>
            {
                int hours = Integer(body, "hours") ?? DesignFileService.DefaultPreviewHours;
                return Task.FromResult(Results.Json(designFiles.Preview(design, hours), Json));
            })));

        app.MapPost("/api/design-files", Handler(context =>
            WithDesign(context, async (design, body) =>
                Results.Json(await designFiles.Build(design, Integer(body, "backfillDays"), context.RequestAborted), Json, statusCode: StatusCodes.Status201Created))));

        app.MapPut("/api/design-files/{name}", async (string name, HttpContext context) =>
            await WithDesign(context, async (design, body) =>
            {
                bool confirm = body["confirm"] is JsonValue value && value.TryGetValue(out bool confirmed) && confirmed;
                return Results.Json(await designFiles.Update(name, design, confirm, context.RequestAborted), Json);
            }));

        app.MapPost("/api/design-files/integration-spec", Handler(context =>
            WithDesign(context, (design, _) => Task.FromResult(Results.Json(designFiles.IntegrationSpecFromFile(design), Json)))));

        app.MapGet("/api/design-files", () => Answer(() => Results.Json(new { plants = designFiles.List() }, Json)));
        app.MapGet("/api/design-files/{name}", (string name) => Answer(() => Results.Json(designFiles.Status(name), Json)));
        app.MapGet("/api/design-files/{name}/stories", (string name, int? pastDays, int? aheadDays) => Answer(() =>
            Results.Json(designFiles.Stories(name, pastDays ?? DesignFileService.DefaultPastDays, aheadDays ?? DesignFileService.DefaultAheadDays), Json)));
        app.MapGet("/api/design-files/{name}/integration-spec", (string name, string? format) => Answer(() =>
        {
            var spec = designFiles.IntegrationSpec(name);
            return format == "markdown" ? Results.Text(spec.Markdown, "text/markdown; charset=utf-8") : Results.Json(spec, Json);
        }));
    }

    /// <summary>A body-reading handler as a route handler, so its result is written (not a RequestDelegate, whose result would be dropped).</summary>
    private static Delegate Handler(Func<HttpContext, Task<IResult>> handle) => handle;

    private static IResult Answer(Func<IResult> read)
    {
        try { return read(); }
        catch (DesignFileRefusal refusal) { return Refused(refusal); }
        catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
    }

    internal static IResult Refused(DesignFileRefusal refusal) => refusal.Issues.Count == 0
        ? Error(refusal.Status, refusal.Code, refusal.Message)
        : Results.Json(new { error = new { code = refusal.Code, message = refusal.Message }, errors = refusal.Issues }, Json, statusCode: refusal.Status);

    /// <summary>
    /// Reads a design-file request (up to 2 MiB) and hands the design text and the whole body to
    /// <paramref name="handle"/>; answers the request's own mistakes and any refusal.
    /// </summary>
    private static async Task<IResult> WithDesign(HttpContext context, Func<string, JsonObject, Task<IResult>> handle)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxDesignFileRequestBytes;
        JsonObject? body;
        try { body = await Body(context.Request); }
        catch (BodyTooLarge)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "design_file.too_large",
                $"Design-file requests are limited to {MaxDesignFileRequestBytes / 1024 / 1024} MiB. Shorten descriptions or split the plant.");
        }
        if (body is null)
            return Error(StatusCodes.Status400BadRequest, "design_file.body_required", "Send a JSON object: {\"design\": { the design file }} with the route's options beside it.");
        string? design = body["design"] switch
        {
            JsonObject file => file.ToJsonString(),
            JsonValue text when text.TryGetValue(out string? value) => value,
            _ => null
        };
        if (design is null)
            return Error(StatusCodes.Status400BadRequest, "design_file.design_required", body["kind"] is not null
                ? "The body is the design itself. Wrap it: {\"design\": { the design file }}, with options such as hours or confirm beside \"design\"."
                : "The body has no \"design\". Send {\"design\": { the design file }} (an object, or a string holding the file).");
        try { return await handle(design, body); }
        catch (DesignFileRefusal refusal) { return Refused(refusal); }
        catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        catch (OptionRefusal refusal) { return Error(StatusCodes.Status400BadRequest, "design_file.invalid_option", refusal.Message); }
    }

    private sealed class OptionRefusal(string message) : Exception(message);

    /// <summary>An optional whole-number option of the body; a value of another type is refused with what to send.</summary>
    private static int? Integer(JsonObject body, string name)
    {
        if (body[name] is null) return null;
        if (body[name] is JsonValue value && value.TryGetValue(out int number)) return number;
        throw new OptionRefusal($"{name} must be a whole number. Leave it out for the default.");
    }
}
