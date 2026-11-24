using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IndustrialDataSim.Web;

/// <summary>
/// The web container: the interview page, its API and the plant hosting
/// service.
///
/// Safety: the page has no login. It listens on loopback by default and is
/// meant to be published only on the host (127.0.0.1:&lt;port&gt;) or a trusted
/// network. Requests are limited to 64 KiB; bodies must be JSON; Host headers
/// must be in FLOWSIM_WEB_ALLOWED_HOSTS; and every state-changing request
/// (POST, DELETE) whose Origin header is present must come from the page's own
/// origin. Browsers always send Origin on these requests, so another web page
/// cannot drive the API; scripts on the host that send no Origin are allowed.
/// </summary>
public static class WebApp
{
    public const long MaxRequestBytes = 64 * 1024;
    /// <summary>One attachment upload: a 10 MB file as base64 (4/3 larger) plus its JSON wrapper.</summary>
    public const long MaxAttachmentRequestBytes = AttachmentReader.MaxFileBytes / 3 * 4 + 64 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static WebApplication Build(WebOptions options, WebServices services)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseUrls(options.Urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxRequestBytes;
            k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
            k.AddServerHeader = false;
        });
        builder.Logging.ClearProviders(); // the container logs JSON lines through JsonLog only
        // PlantHost finishes an in-flight Historian batch before returning; give it time.
        builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(150));
        builder.Services.AddSingleton(services);
        var hosting = new PlantHostingService(services.Plants, services.Registry, services.Historian, services.Dataset, services.Log, services.HostingOptions);
        builder.Services.AddSingleton(hosting);
        if (options.HostPlants) builder.Services.AddHostedService(_ => hosting);

        var app = builder.Build();
        var allowedHosts = options.AllowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant()).ToHashSet();
        app.Use(async (context, next) =>
        {
            if (Refusal(context, allowedHosts) is { } refusal) { await refusal.ExecuteAsync(context); return; }
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";
            await next(context);
        });
        app.UseDefaultFiles();
        // no-cache: the browser keeps the files but asks again (ETag) on every
        // load, so a new image's page and script are used at once instead of a
        // cached copy from the previous version.
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(app.Environment.WebRootPath),
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache"
        });

        if (options.CheckGageAtStartup)
            app.Lifetime.ApplicationStarted.Register(() => _ = services.Gage.Check(force: false, app.Lifetime.ApplicationStopping));
        app.Lifetime.ApplicationStarted.Register(() => services.Log.Write("web.started", null, new
        {
            urls = app.Urls.ToArray(),
            message = "The interview page is up. It has no login: publish it only on this host (127.0.0.1) or a trusted network."
        }));

        MapInterviews(app, services, hosting, new WebPlantDirectory(services, hosting));
        MapPlants(app, services, hosting);
        MapDesigns(app, services);
        MapBrowse(app, services, hosting);
        app.MapGet("/api/health", async (bool? refresh, CancellationToken stop) =>
        {
            var gage = refresh == true ? await services.Gage.Check(force: true, stop) : services.Gage.Current;
            string database;
            try { services.Plants.List(); database = "ok"; }
            catch (RuntimeFailure failure) { database = failure.Error.Code; }
            return Results.Json(new
            {
                status = gage.Ok && database == "ok" ? "ok" : "degraded",
                database,
                gage
            }, Json);
        });
        return app;
    }

    /// <summary>Host, origin and content-type checks. Null when the request may proceed.</summary>
    private static IResult? Refusal(HttpContext context, HashSet<string> allowedHosts)
    {
        string host = context.Request.Host.Host.ToLowerInvariant();
        if (!allowedHosts.Contains(host) && !allowedHosts.Contains("*"))
            return Error(StatusCodes.Status421MisdirectedRequest, "web.host_not_allowed", "This page only answers on the host names in FLOWSIM_WEB_ALLOWED_HOSTS. Open it as http://localhost:<port>, or add the name you use to that setting.");
        bool changesState = HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method) || HttpMethods.IsPut(context.Request.Method);
        if (!changesState) return null;
        if (context.Request.Headers.Origin is { Count: > 0 } origin)
        {
            string own = $"{context.Request.Scheme}://{context.Request.Host}";
            if (!string.Equals(origin.ToString(), own, StringComparison.OrdinalIgnoreCase))
                return Error(StatusCodes.Status403Forbidden, "web.cross_origin", "This request came from another web page. Use the interview page itself to change interviews and plants.");
        }
        if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
        {
            string? type = context.Request.ContentType;
            if (type is null || !type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return Error(StatusCodes.Status415UnsupportedMediaType, "web.json_required", "Send the request body as JSON with Content-Type: application/json.");
        }
        return null;
    }

    internal static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = new { code, message } }, Json, statusCode: status);

    private static IResult Failure(RuntimeFailure failure, int status = StatusCodes.Status409Conflict) => Error(status, failure.Error.Code, failure.Message);

    /// <summary>
    /// Reads a small JSON object body; null when the body is missing or not an
    /// object. A body over the 64 KiB limit throws BodyTooLarge, which the
    /// callers turn into 413.
    /// </summary>
    private static async Task<JsonObject?> Body(HttpRequest request)
    {
        try { return await JsonNode.ParseAsync(request.Body) as JsonObject; }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge) { throw new BodyTooLarge(); }
        catch (Exception error) when (error is JsonException or BadHttpRequestException) { return null; }
    }

    private sealed class BodyTooLarge : Exception;

    private static IResult TooLarge() => Error(StatusCodes.Status413PayloadTooLarge, "web.request_too_large", $"Requests are limited to {MaxRequestBytes / 1024} KiB. Send a shorter message.");

    // ---------------- interviews ----------------

    private static void MapInterviews(WebApplication app, WebServices services, PlantHostingService hosting, IPlantDirectory directory)
    {
        // + New plant: a new interview of the page's flavor (3.0 design). With
        // {"basedOn": "<design id>"} ("Start from this" on the Designs view) it is a design
        // interview that starts from that saved design: the design is its draft (when it
        // finished), and the interviewer is told to change or rename it with design_plant.
        app.MapPost("/api/interviews", async (HttpContext context) =>
        {
            JsonObject? body;
            try { body = await Body(context.Request); } catch (BodyTooLarge) { return TooLarge(); }
            Guid? basedOn = null;
            if (body?["basedOn"] is JsonNode basedOnNode)
            {
                if (basedOnNode is not JsonValue value || !value.TryGetValue(out string? text) || !Guid.TryParse(text, out var parsed))
                    return Error(StatusCodes.Status400BadRequest, "interview.invalid_based_on", "basedOn is the id (a UUID) of a saved design, as the Designs view lists it.");
                basedOn = parsed;
            }
            try
            {
                DesignRecord? baseDesign = null;
                if (basedOn is { } designId)
                {
                    if (services.Designs is null)
                        return Error(StatusCodes.Status503ServiceUnavailable, "designs.unavailable", "This page has no design store, so it cannot start from a saved design. Check FLOWSIM_PG_CONNECTION.");
                    baseDesign = services.Designs.Get(designId);
                    if (baseDesign is null)
                        return Error(StatusCodes.Status404NotFound, "design.not_found", "No saved design has this id. Pick one from the Designs view.");
                }
                string flavor = baseDesign is null ? services.NewInterviewFlavor : InterviewFlavors.Design;
                var session = InterviewSession.Start(services.Library, new LazyModel(services), services.Interviews, services.InterviewOptions, services.Clock, directory,
                    services.Designs, flavor);
                if (baseDesign is not null) StartFromDesign(services, session.Id, baseDesign);
                services.Log.Write("interview.started", null, new { interviewId = session.Id, flavor, basedOn });
                var record = services.Interviews.Load(session.Id)!;
                return Results.Json(View(services, record, false), Json, statusCode: StatusCodes.Status201Created);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapGet("/api/interviews/{id:guid}", (Guid id) =>
        {
            try
            {
                return services.Interviews.Load(id) is { } record
                    ? Results.Json(View(services, record, services.Gate.IsBusy(id)), Json)
                    : NotFound();
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        // A file for the interview: JSON {"name": "…", "data": "<base64>"}, read,
        // checked and converted by AttachmentReader, stored, and referenced by id
        // in the next message. This endpoint alone accepts a large body.
        app.MapPost("/api/interviews/{id:guid}/attachments", async (Guid id, HttpContext context) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxAttachmentRequestBytes;
            JsonObject? body;
            try { body = await Body(context.Request); }
            catch (BodyTooLarge)
            {
                return Error(StatusCodes.Status413PayloadTooLarge, "interview.attachment_too_large", $"Attach files up to {AttachmentReader.MaxFileBytes / 1024 / 1024} MB; split or export a smaller part.");
            }
            string? name = body?["name"] is JsonValue n && n.TryGetValue(out string? s1) ? s1 : null;
            string? data = body?["data"] is JsonValue d && d.TryGetValue(out string? s2) ? s2 : null;
            if (string.IsNullOrWhiteSpace(name) || data is null)
                return Error(StatusCodes.Status400BadRequest, "interview.attachment_required", "Send {\"name\": \"file name\", \"data\": \"base64 content\"} to attach a file.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { return Error(StatusCodes.Status400BadRequest, "interview.attachment_unreadable", "The file content was not valid base64. Attach the file again from the page."); }
            try
            {
                var record = services.Interviews.Load(id);
                if (record is null) return NotFound();
                if (services.Interviews.CountAttachments(id) >= AttachmentReader.MaxFilesPerInterview)
                    return Error(StatusCodes.Status409Conflict, "interview.too_many_attachments", $"An interview can hold {AttachmentReader.MaxFilesPerInterview} files. Describe the rest in a message, or start a new plant.");
                var attachment = AttachmentReader.Read(id, name, bytes, services.Clock());
                services.Interviews.SaveAttachment(attachment);
                services.Log.Write("interview.attachment", null, new { interviewId = id, attachmentId = attachment.Id, kind = attachment.Kind, sizeBytes = attachment.SizeBytes, truncated = attachment.Truncated });
                return Results.Json(new
                {
                    id = attachment.Id, name = attachment.Name, kind = attachment.Kind, sizeBytes = attachment.SizeBytes,
                    characters = attachment.Text?.Length, truncated = attachment.Truncated
                }, Json, statusCode: StatusCodes.Status201Created);
            }
            catch (RuntimeFailure failure) when (failure.Error.Code.StartsWith("interview.attachment", StringComparison.Ordinal))
            {
                return Failure(failure, StatusCodes.Status400BadRequest);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapPost("/api/interviews/{id:guid}/messages", async (Guid id, HttpContext context) =>
        {
            JsonObject? body;
            try { body = await Body(context.Request); } catch (BodyTooLarge) { return TooLarge(); }
            string text = body?["text"] is JsonValue textValue && textValue.TryGetValue(out string? typed) ? typed.Trim() : "";
            var attachments = new List<Guid>();
            foreach (var item in body?["attachments"] as JsonArray ?? [])
            {
                if (item is not JsonValue v || !v.TryGetValue(out string? raw) || !Guid.TryParse(raw, out var attachmentId))
                    return Error(StatusCodes.Status400BadRequest, "interview.attachment_not_found", "An attachment id was not valid. Remove the file and attach it again.");
                attachments.Add(attachmentId);
            }
            int limit = (services.InterviewOptions ?? new InterviewOptions()).MaxUserMessageCharacters;
            if (text.Length == 0 && attachments.Count == 0) return Error(StatusCodes.Status400BadRequest, "interview.empty_message", "Type a message for the interviewer, or attach a file.");
            if (text.Length > limit) return Error(StatusCodes.Status400BadRequest, "interview.message_too_long", $"Keep a message under {limit} characters.");
            if (attachments.Distinct().Count() > AttachmentReader.MaxFilesPerMessage)
                return Error(StatusCodes.Status400BadRequest, "interview.too_many_attachments", $"Attach at most {AttachmentReader.MaxFilesPerMessage} files to one message; send the rest with the next one.");
            if (attachments.FirstOrDefault(a => services.Interviews.LoadAttachment(id, a) is null) is var missing && missing != Guid.Empty)
                return Error(StatusCodes.Status400BadRequest, "interview.attachment_not_found", "An attached file is no longer stored for this interview. Remove it and attach it again.");

            var gate = services.Gate.TryEnter(id);
            if (gate is null)
                return Error(StatusCodes.Status409Conflict, "interview.busy", "The interviewer is still answering your previous message. Wait for that answer, then send the next one.");
            InterviewSession session;
            try
            {
                var record = services.Interviews.Load(id);
                if (record is null) { gate.Dispose(); return NotFound(); }
                // An approved interview carries on as a change to its plant (InterviewState.LockedSimulation).
                session = InterviewSession.Resume(id, services.Library, new LazyModel(services), services.Interviews, services.InterviewOptions, services.Clock, directory, services.Designs);
            }
            catch (RuntimeFailure failure) { gate.Dispose(); return Failure(failure, StatusCodes.Status503ServiceUnavailable); }

            // The turn runs to completion and is stored even if the browser goes
            // away; the stream only relays its events. The gate is released when
            // the turn ends, not when the request does.
            var events = Channel.CreateUnbounded<(string Event, object Data)>();
            var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            // A 3.0 design runs 10 to 30 minutes inside one turn, with minutes between
            // progress events. A comment line every 15 seconds keeps the stream (and any
            // proxy in front of the page) from treating the quiet response as dead; the
            // page ignores it. It stops with the turn.
            using var keepAlive = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(KeepAliveInterval);
                try { while (await timer.WaitForNextTickAsync(keepAlive.Token)) events.Writer.TryWrite((KeepAliveEvent, new object())); }
                catch (OperationCanceledException) { /* the turn ended */ }
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    var turn = await session.Send(text, e =>
                    {
                        if (e.Kind == InterviewEventKind.Stopped && e.Code?.StartsWith("gage.", StringComparison.Ordinal) == true) services.Gage.ReportFailure(e.Code, e.Text);
                        events.Writer.TryWrite((EventName(e.Kind), e.Data is null ? new { text = e.Text, code = e.Code } : (object)new { text = e.Text, code = e.Code, data = e.Data }));
                    }, stopping, attachments);
                    if (turn.ModelCalls > 0) services.Gage.ReportWorking();
                    services.Log.Write("interview.turn", null, new
                    {
                        interviewId = id, outcome = turn.Outcome, modelCalls = turn.ModelCalls, toolRounds = turn.ToolRounds,
                        inputTokens = turn.Usage.InputTokens, outputTokens = turn.Usage.OutputTokens, cacheReadTokens = turn.Usage.CacheReadTokens
                    });
                    events.Writer.TryWrite(("done", new { outcome = turn.Outcome, previewReady = session.State.PreviewJson is not null }));
                }
                catch (RuntimeFailure failure)
                {
                    events.Writer.TryWrite(("failure", new { code = failure.Error.Code, text = failure.Message }));
                }
                catch (OperationCanceledException)
                {
                    events.Writer.TryWrite(("failure", new { code = "web.stopping", text = "The container is shutting down. Reopen the page when it is back; the interview continues where it stopped." }));
                }
                catch (Exception error)
                {
                    services.Log.Write("interview.unexpected", null, new { interviewId = id, type = error.GetType().Name });
                    events.Writer.TryWrite(("failure", new { code = "web.unexpected", text = "The interview service failed unexpectedly. Reload the page and send the message again." }));
                }
                finally
                {
                    gate.Dispose();
                    keepAlive.Cancel();
                    events.Writer.TryComplete();
                }
            });

            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await foreach (var (name, data) in events.Reader.ReadAllAsync(CancellationToken.None))
            {
                try
                {
                    await context.Response.WriteAsync(name == KeepAliveEvent ? ": keep-alive\n\n" : $"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    // The browser left; the turn carries on and the page reloads it from the store.
                }
            }
            return Results.Empty;
        });

        app.MapPost("/api/interviews/{id:guid}/approve", async (Guid id, HttpContext context) =>
        {
            JsonObject? body;
            try { body = await Body(context.Request); } catch (BodyTooLarge) { return TooLarge(); }
            if (body?["confirm"] is not JsonValue confirm || !confirm.TryGetValue(out bool confirmed) || !confirmed)
                return Error(StatusCodes.Status400BadRequest, "approve.confirm_required", "Approving builds and runs the plant. Send {\"confirm\": true} from the confirmation step in the page.");
            bool replace = body?["replaceExisting"] is JsonValue r && r.TryGetValue(out bool replacing) && replacing;
            using var gate = services.Gate.TryEnter(id);
            if (gate is null)
                return Error(StatusCodes.Status409Conflict, "interview.busy", "The interviewer is still answering. Wait for the answer and review the preview, then approve.");
            try { return await Approve(id, replace, services, hosting, context.RequestAborted); }
            catch (RuntimeFailure failure) { return Failure(failure); }
        });

        // The Gage kit for the interview's current draft, before (or after) it is
        // built: the names, tables and tags are the ones the plant gets.
        app.MapGet("/api/interviews/{id:guid}/gage/{kind}", (Guid id, string kind, string? format) =>
        {
            try
            {
                var record = services.Interviews.Load(id);
                if (record is null) return NotFound();
                if (record.DraftModelJson is null)
                    return Error(StatusCodes.Status409Conflict, "gage.no_draft", "There is no plant plan yet. Finish the interview until the preview is ready.");
                if (InterviewState.IsDesign(record.DraftModelJson))
                {
                    // A 3.0 draft: the kit from the design, with the names the plant gets when it is built.
                    var loadedDesign = IndustrialDataSim.Core.Design.DesignLoader.Load(record.DraftModelJson, services.Clock());
                    if (!loadedDesign.IsValid) return Error(StatusCodes.Status409Conflict, "gage.draft_invalid", "The design no longer validates. Ask the interviewer to run the design again from this one, then preview it.");
                    var design = loadedDesign.Design!;
                    string designDataset = record.ApprovedSimulation is { } builtDesign
                        ? services.Registry.Find(builtDesign)?.Dataset ?? services.Dataset ?? builtDesign
                        : services.Datasets is not null ? design.Simulation : services.Dataset ?? design.Simulation;
                    return DesignGageKit(kind, format, record.NeedsJson, design, designDataset);
                }
                var loaded = PlantModelLoader.Load(record.DraftModelJson, services.Clock());
                if (!loaded.IsValid) return Error(StatusCodes.Status409Conflict, "gage.draft_invalid", "The plan no longer validates. Ask the interviewer to compose and preview it again.");
                string dataset = record.ApprovedSimulation is { } built
                    ? services.Registry.Find(built)?.Dataset ?? services.Dataset ?? built
                    : services.Datasets is not null ? loaded.Model!.Simulation : services.Dataset ?? loaded.Model!.Simulation;
                return GageKit(kind, format, services, record.NeedsJson, loaded.Model!, dataset);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        // A stop or start the interviewer proposed (propose_plant_action): the
        // user confirms or cancels it here, from the bar in the page.
        app.MapPost("/api/interviews/{id:guid}/plant-action", async (Guid id, HttpContext context) =>
        {
            JsonObject? body;
            try { body = await Body(context.Request); } catch (BodyTooLarge) { return TooLarge(); }
            bool confirmed = body?["confirm"] is JsonValue c && c.TryGetValue(out bool yes) && yes;
            using var gate = services.Gate.TryEnter(id);
            if (gate is null) return Error(StatusCodes.Status409Conflict, "interview.busy", "The interviewer is still answering. Wait for the answer, then confirm.");
            try
            {
                var record = services.Interviews.Load(id);
                if (record is null) return NotFound();
                var needs = record.NeedsJson is null ? new JsonObject() : JsonNode.Parse(record.NeedsJson)!.AsObject();
                if (needs[InterviewTools.PendingActionKey] is not JsonObject pending)
                    return Error(StatusCodes.Status409Conflict, "plant_action.none", "There is no stop or start waiting for confirmation. Ask the interviewer again.");
                string plant = pending["plant"]?.GetValue<string>() ?? "", action = pending["action"]?.GetValue<string>() ?? "";
                needs.Remove(InterviewTools.PendingActionKey);
                services.Interviews.SaveState(id, needs.ToJsonString(), record.DraftModelJson, record.PreviewJson);
                string text;
                if (!confirmed) text = $"Cancelled: {plant} was not {(action == "stop" ? "stopped" : "started")}.";
                else
                {
                    if (Ownership(services, plant) is { } refused) return refused;
                    if (action == "stop")
                    {
                        services.Registry.SetHostingEnabled(plant, false);
                        await hosting.StopPlant(plant);
                        text = $"{plant} was stopped. Start it again to continue where it left off.";
                    }
                    else
                    {
                        services.Registry.SetHostingEnabled(plant, true);
                        hosting.StartPlant(plant);
                        text = $"{plant} is starting. It catches up on the time it was stopped, then runs live.";
                    }
                    services.Log.Write("plant." + (action == "stop" ? "stop_requested" : "start_requested"), plant, new { interviewId = id, message = "Confirmed from the interview." });
                }
                services.Interviews.Append(id, [("notice", new JsonObject { ["code"] = "plant_action", ["text"] = text }.ToJsonString(), null)], record.Status == InterviewStatus.InTurn ? InterviewStatus.Open : record.Status);
                return Results.Json(new { plant, action, done = confirmed, message = text }, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure); }
        });

        // A change to an existing plant continues in the interview that built it
        // (change_plant). The page calls this to take the hand-off: it is cleared
        // here, and the page opens the target interview and sends the request there.
        app.MapPost("/api/interviews/{id:guid}/handoff", (Guid id) =>
        {
            try
            {
                var record = services.Interviews.Load(id);
                if (record is null) return NotFound();
                var needs = record.NeedsJson is null ? new JsonObject() : JsonNode.Parse(record.NeedsJson)!.AsObject();
                if (needs[InterviewTools.HandoffKey] is not JsonObject handoff)
                    return Error(StatusCodes.Status409Conflict, "handoff.none", "There is no plant change waiting to be opened.");
                needs.Remove(InterviewTools.HandoffKey);
                services.Interviews.SaveState(id, needs.ToJsonString(), record.DraftModelJson, record.PreviewJson);
                string plant = handoff["plant"]?.GetValue<string>() ?? "";
                if (!Guid.TryParse(handoff["interviewId"]?.GetValue<string>(), out var target) || services.Interviews.Load(target) is null)
                    return Error(StatusCodes.Status409Conflict, "handoff.missing", $"The interview that built {plant} is no longer stored. Design the change as a new plant instead.");
                return Results.Json(new { plant, interviewId = target, request = handoff["request"]?.GetValue<string>() ?? "" }, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });
    }

    /// <summary>How often a quiet event stream gets a comment line (see the messages endpoint).</summary>
    internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    private const string KeepAliveEvent = ":";


    private static object View(WebServices services, InterviewRecord record, bool busy) =>
        InterviewView.Build(record, services.Library, services.Datasets is not null, services.Dataset, busy, services.Clock(), services.Designs);

    /// <summary>
    /// "Start from this": records the saved design on the new interview (needs.basedOn) and,
    /// when it finished (it has its design JSON and did not fail), makes it the draft so it can
    /// be previewed as it is. A failed design is only the base: design_plant continues it.
    /// </summary>
    private static void StartFromDesign(WebServices services, Guid interviewId, DesignRecord design)
    {
        var summary = design.Summary;
        bool usable = design.DesignJson is not null && summary.Status != DesignStatus.Failed;
        var needs = new JsonObject
        {
            [InterviewState.BasedOnKey] = new JsonObject
            {
                ["id"] = summary.Id.ToString("D"), ["simulation"] = summary.Simulation, ["version"] = summary.Version,
                ["status"] = summary.Status, ["industry"] = summary.Industry, ["draft"] = usable
            }
        };
        if (usable)
            needs[InterviewState.DesignKey] = new JsonObject
            {
                ["id"] = summary.Id.ToString("D"), ["version"] = summary.Version, ["status"] = summary.Status,
                ["verdict"] = design.Reviews.Count == 0 ? null : design.Reviews[^1].Verdict, ["failedStage"] = null
            };
        services.Interviews.SaveState(interviewId, needs.ToJsonString(), usable ? design.DesignJson : null, null);
    }

    private static IResult DraftInvalid(IReadOnlyList<IndustrialDataSim.Core.Validation.ValidationError> errors, bool design) => Results.Json(new
    {
        error = new
        {
            code = "approve.draft_invalid",
            message = design
                ? "The design no longer validates at the current time. Ask the interviewer to run design_plant again from this design, then preview it."
                : "The draft no longer validates at the current time. Ask the interviewer to compose and preview it again."
        },
        errors = errors.Take(10)
    }, Json, statusCode: StatusCodes.Status409Conflict);

    /// <summary>
    /// Approves a 3.0 design draft: the same steps, order and rollback as a 2.0 plan (create
    /// the plant's own Dataset, admit its tables, mark the interview approved, register and
    /// host it), with the 3.0 engine. Then the design is marked approved and the interview's
    /// other designs superseded.
    /// </summary>
    private static async Task<IResult> ApproveDesign(Guid id, InterviewRecord record, JsonObject needs, string draftHash,
        WebServices services, PlantHostingService hosting, CancellationToken stop)
    {
        var now = services.Clock();
        var anchor = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var loaded = IndustrialDataSim.Core.Design.DesignLoader.Load(record.DraftModelJson!, anchor);
        if (!loaded.IsValid) return DraftInvalid(loaded.Errors, design: true);
        var model = new DesignRuntimeModel(loaded.Design!);

        string? dataset = null;
        if (services.Datasets is { } datasets)
        {
            if (await datasets.Exists(model.Simulation, stop)) return DatasetTaken(model.Simulation);
            try { await datasets.Create(model.Simulation, stop); }
            catch (RuntimeFailure failure) when (failure.Error.Code == "historian.dataset_exists") { return DatasetTaken(model.Simulation); }
            dataset = model.Simulation;
        }
        PlantRegistration registration;
        try { registration = services.Plants.Admit(model, record.DraftModelJson!); }
        catch (RuntimeFailure)
        {
            if (dataset is not null)
            {
                try { await services.Datasets!.Delete(dataset, CancellationToken.None); }
                catch (RuntimeFailure cleanup) { services.Log.Write("plant.dataset_cleanup_failed", model.Simulation, new { code = cleanup.Error.Code, message = $"The plant was not admitted, and its new Dataset {dataset} could not be deleted again: {cleanup.Message} Delete it in Historian → Datasets." }); }
            }
            throw;
        }
        if (!services.Interviews.MarkApproved(id, model.Simulation))
            return Error(StatusCodes.Status409Conflict, "approve.already_approved", "This interview was approved by another request a moment ago. See the Plants tab.");
        needs[ApprovedDraftKey] = draftHash;
        needs[InterviewSession.ChangeBriefedKey] = false;
        services.Interviews.SaveState(id, needs.ToJsonString(), record.DraftModelJson, record.PreviewJson);
        services.Registry.Add(model.Simulation, id, dataset ?? services.Dataset, datasetCreated: dataset is not null);
        hosting.StartPlant(model.Simulation);
        MarkDesignApproved(id, needs, services);
        var tables = model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList();
        services.Log.Write("plant.approved", model.Simulation, new { interviewId = id, engine = model.Engine, anchorUtc = registration.AnchorUtc, startUtc = registration.StartUtc, tables = tables.Count, tags = model.Tags.Count, dataset = dataset ?? services.Dataset, datasetCreated = dataset is not null });
        return Results.Json(new
        {
            simulation = model.Simulation,
            engine = model.Engine,
            tablePrefix = model.TablePrefix,
            tagRoot = (string?)null,
            tagCount = model.Tags.Count,
            anchorUtc = registration.AnchorUtc,
            startUtc = registration.StartUtc,
            dataset = dataset ?? services.Dataset,
            datasetCreated = dataset is not null,
            tables,
            message = dataset is null
                ? "Approved. The plant is admitted and starting: it backfills its history, then runs live."
                : $"Approved. The Dataset {dataset} was created (purge age {PlantDatasets.PurgeAgeDays} days) and the plant is starting: it backfills its history, then runs live."
        }, Json, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>
    /// Bookkeeping after a design plant is admitted or rebuilt: the design that now runs is
    /// approved, and the interview's other ready or approved designs are superseded (they stay
    /// readable and reusable). The plant already runs, so a store failure here is logged, not
    /// returned: it never undoes the approval.
    /// </summary>
    private static void MarkDesignApproved(Guid interviewId, JsonObject needs, WebServices services)
    {
        if (services.Designs is not { } designs || !Guid.TryParse(needs[InterviewState.DesignKey]?["id"]?.GetValue<string>(), out var approved)) return;
        try
        {
            designs.MarkApproved(approved);
            foreach (var other in designs.ListByInterview(interviewId))
                if (other.Id != approved && other.Status is DesignStatus.Ready or DesignStatus.Approved) designs.MarkSuperseded(other.Id);
            if (needs[InterviewState.DesignKey] is JsonObject current) current["status"] = designs.Get(approved)?.Summary.Status;
            services.Log.Write("design.approved", null, new { interviewId, designId = approved });
        }
        catch (RuntimeFailure failure)
        {
            services.Log.Write("design.status_update_failed", null, new { interviewId, designId = approved, code = failure.Error.Code, message = "The plant was approved, but the design's status could not be updated. The Designs view may show it as ready; nothing else is affected." });
        }
    }

    // ---------------- saved designs ----------------

    /// <summary>Designs listed by GET /api/designs at most.</summary>
    public const int MaxListedDesigns = 100;

    private static void MapDesigns(WebApplication app, WebServices services)
    {
        IResult Unavailable() => Error(StatusCodes.Status503ServiceUnavailable, "designs.unavailable", "This page has no design store, so saved designs cannot be listed. Check FLOWSIM_PG_CONNECTION.");

        app.MapGet("/api/designs", (string? q) =>
        {
            if (services.Designs is not { } designs) return Unavailable();
            try
            {
                string filter = (q ?? "").Trim();
                var listed = designs.ListAll(1000)
                    .Where(d => filter.Length == 0 || d.Simulation.Contains(filter, StringComparison.OrdinalIgnoreCase) || (d.Industry?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                    .Take(MaxListedDesigns)
                    .Select(d => new
                    {
                        id = d.Id, simulation = d.Simulation, version = d.Version, status = d.Status, createdUtc = d.CreatedUtc,
                        industry = d.Industry, interviewId = d.InterviewId, basedOn = d.BasedOn
                    }).ToList();
                return Results.Json(new { designs = listed }, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapGet("/api/designs/{id:guid}", (Guid id) =>
        {
            if (services.Designs is not { } designs) return Unavailable();
            try
            {
                var design = designs.Get(id);
                if (design is null) return Error(StatusCodes.Status404NotFound, "design.not_found", "No saved design has this id. Pick one from the Designs view.");
                var view = DesignPlanView.Describe(design, includeStages: true);
                // Every stage call as it happened (outputs stay in the store; the plan below shows the result).
                view["calls"] = new JsonArray(design.Stages.Select(c => (JsonNode)new JsonObject
                {
                    ["sequence"] = c.Sequence, ["stage"] = c.Stage, ["attempt"] = c.Attempt, ["startedUtc"] = c.StartedUtc, ["finishedUtc"] = c.FinishedUtc,
                    ["accepted"] = c.OutputJson is not null && c.ErrorsJson is null, ["errors"] = ErrorCount(c.ErrorsJson)
                }).ToArray());
                view["reviews"] = new JsonArray(design.Reviews.Select(r => (JsonNode)new JsonObject
                {
                    ["round"] = r.Round, ["verdict"] = r.Verdict, ["createdUtc"] = r.CreatedUtc, ["findings"] = SafeParse(r.FindingsJson)
                }).ToArray());
                view["plan"] = design.DesignJson is null ? null : DesignPlanView.Plan(design.DesignJson, services.Clock());
                return Results.Json(view, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });
    }

    private static int ErrorCount(string? errorsJson) => SafeParse(errorsJson) is JsonArray errors ? errors.Count : errorsJson is null ? 0 : 1;

    private static JsonNode? SafeParse(string? json)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    private const string ApprovedDraftKey = InterviewState.ApprovedDraftKey;
    private static string DraftHash(string draftJson) => InterviewState.DraftHash(draftJson);

    private static async Task<IResult> Approve(Guid id, bool replace, WebServices services, PlantHostingService hosting, CancellationToken stop)
    {
        var record = services.Interviews.Load(id);
        if (record is null) return NotFound();
        if (record.DraftModelJson is null || record.PreviewJson is null)
            return Error(StatusCodes.Status409Conflict, "approve.no_preview", "There is no current preview to approve. Ask the interviewer to show the preview, review it, then approve.");
        var needs = record.NeedsJson is null ? new JsonObject() : JsonNode.Parse(record.NeedsJson)!.AsObject();
        string draftHash = DraftHash(record.DraftModelJson);
        if (record.ApprovedSimulation is { } existing)
        {
            if (needs[ApprovedDraftKey]?.GetValue<string>() == draftHash)
                return Error(StatusCodes.Status409Conflict, "approve.unchanged", $"This plan is what {existing} already runs. Ask the interviewer for a change, review the new preview, then approve.");
            if (!replace)
                return Error(StatusCodes.Status400BadRequest, "approve.replace_confirm_required", $"Approving rebuilds {existing}: its current tables and the tag history in its Dataset are deleted. Confirm both steps in the page (it sends replaceExisting: true).");
            return await Rebuild(id, record, existing, needs, draftHash, services, hosting);
        }

        if (InterviewState.IsDesign(record.DraftModelJson)) return await ApproveDesign(id, record, needs, draftHash, services, hosting, stop);

        // The anchor is fixed now, in whole seconds like the CLI; the history ends here.
        var now = services.Clock();
        var anchor = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var loaded = PlantModelLoader.Load(record.DraftModelJson, anchor);
        if (!loaded.IsValid)
            return Results.Json(new
            {
                error = new { code = "approve.draft_invalid", message = "The draft no longer validates at the current time. Ask the interviewer to compose and preview it again." },
                errors = loaded.Errors.Take(10)
            }, Json, statusCode: StatusCodes.Status409Conflict);
        var model = loaded.Model!;

        // The plant's own Dataset, named like the simulation, is created first.
        // A name some Dataset already has is refused, so the page never writes
        // to a Dataset it did not create. If admission then fails, the new
        // Dataset is deleted again, leaving nothing behind.
        string? dataset = null;
        if (services.Datasets is { } datasets)
        {
            if (await datasets.Exists(model.Simulation, stop)) return DatasetTaken(model.Simulation);
            try { await datasets.Create(model.Simulation, stop); }
            catch (RuntimeFailure failure) when (failure.Error.Code == "historian.dataset_exists") { return DatasetTaken(model.Simulation); }
            dataset = model.Simulation;
        }
        PlantRegistration registration;
        try { registration = services.Plants.Admit(model, record.DraftModelJson); }
        catch (RuntimeFailure)
        {
            if (dataset is not null)
            {
                try { await services.Datasets!.Delete(dataset, CancellationToken.None); }
                catch (RuntimeFailure cleanup) { services.Log.Write("plant.dataset_cleanup_failed", model.Simulation, new { code = cleanup.Error.Code, message = $"The plant was not admitted, and its new Dataset {dataset} could not be deleted again: {cleanup.Message} Delete it in Historian → Datasets." }); }
            }
            throw;
        }
        if (!services.Interviews.MarkApproved(id, model.Simulation))
            return Error(StatusCodes.Status409Conflict, "approve.already_approved", "This interview was approved by another request a moment ago. See the Plants tab.");
        needs[ApprovedDraftKey] = draftHash;
        needs[InterviewSession.ChangeBriefedKey] = false;
        services.Interviews.SaveState(id, needs.ToJsonString(), record.DraftModelJson, record.PreviewJson);
        services.Registry.Add(model.Simulation, id, dataset ?? services.Dataset, datasetCreated: dataset is not null);
        hosting.StartPlant(model.Simulation);
        services.Log.Write("plant.approved", model.Simulation, new { interviewId = id, anchorUtc = registration.AnchorUtc, startUtc = registration.StartUtc, tables = PlantSchema.TablesFor(model).Count, dataset = dataset ?? services.Dataset, datasetCreated = dataset is not null });
        return Results.Json(new
        {
            simulation = model.Simulation,
            tablePrefix = model.TablePrefix,
            tagRoot = model.TagRoot,
            anchorUtc = registration.AnchorUtc,
            startUtc = registration.StartUtc,
            dataset = dataset ?? services.Dataset,
            datasetCreated = dataset is not null,
            tables = PlantSchema.TablesFor(model).Select(t => PlantSchema.PhysicalName(model, t.Purpose)).ToList(),
            message = dataset is null
                ? "Approved. The plant is admitted and starting: it backfills its history, then runs live."
                : $"Approved. The Dataset {dataset} was created (purge age {PlantDatasets.PurgeAgeDays} days) and the plant is starting: it backfills its history, then runs live."
        }, Json, statusCode: StatusCodes.Status201Created);
    }

    private static IResult DatasetTaken(string name) => Error(StatusCodes.Status409Conflict, "approve.dataset_exists",
        $"Historian already has a Dataset named {name}. Each plant gets a new Dataset named after it, and the page never writes to one it did not create. Ask the interviewer to give the plant another name, or delete that Dataset in Historian if it is no longer needed, then approve again.");

    private static string EventName(InterviewEventKind kind) => kind switch
    {
        InterviewEventKind.AssistantText => "assistant_text",
        InterviewEventKind.ToolActivity => "tool_activity",
        InterviewEventKind.PreviewReady => "preview_ready",
        InterviewEventKind.Stopped => "stopped",
        InterviewEventKind.Refusal => "refusal",
        InterviewEventKind.DesignProgress => "design_progress",
        _ => "error"
    };

    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, "interview.not_found", "No interview with this id is stored. Start a new interview.");

    /// <summary>
    /// Creates the Gage model on the first call, so a missing Pulse setting
    /// stops the turn with its explanation (a gage.* Stopped event) instead of
    /// failing the request before the page can show it.
    /// </summary>
    private sealed class LazyModel(WebServices services) : IInterviewModel
    {
        private IInterviewModel? model;
        public Task<Anthropic.Models.Messages.Message> CreateMessage(GageMessageRequest request, CancellationToken stop) => (model ??= services.Model()).CreateMessage(request, stop);
    }

    // ---------------- plants ----------------

    private static void MapPlants(WebApplication app, WebServices services, PlantHostingService hosting)
    {
        app.MapGet("/api/plants", () =>
        {
            try
            {
                // Only plants this page built; BluebirdBev and other tools' plants are never listed.
                var entries = services.Registry.List().ToDictionary(e => e.Simulation, StringComparer.Ordinal);
                var plants = PagePlants.List(services).Select(r =>
                {
                    entries.TryGetValue(r.Simulation, out var entry);
                    return new
                    {
                        r.Simulation, r.TablePrefix, r.AnchorUtc, r.StartUtc, r.AppliedSequence, r.TagCursorUtc,
                        snapshotUtc = services.Plants.SnapshotUtc(r.Simulation),
                        resentBatches = r.UncertainBatches,
                        sendingInProgress = r.SendingUntilUtc is not null,
                        managed = true,
                        dataset = entry?.Dataset ?? services.Dataset,
                        datasetCreated = entry?.DatasetCreated == true,
                        hosting = PagePlants.Status(services, hosting, r.Simulation)
                    };
                }).ToList();
                return Results.Json(new { datasetPurgeAgeDays = services.Datasets is null ? (int?)null : PlantDatasets.PurgeAgeDays, plants }, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapPost("/api/plants/{name}/stop", async (string name) =>
        {
            if (Ownership(services, name) is { } refused) return refused;
            services.Registry.SetHostingEnabled(name, false);
            await hosting.StopPlant(name);
            services.Log.Write("plant.stop_requested", name, new { message = "Stopped from the page." });
            return Results.Json(new { simulation = name, hosting = hosting.Status(name) }, Json);
        });

        app.MapPost("/api/plants/{name}/start", (string name) =>
        {
            if (Ownership(services, name) is { } refused) return refused;
            services.Registry.SetHostingEnabled(name, true);
            hosting.StartPlant(name);
            return Results.Json(new { simulation = name, hosting = hosting.Status(name) }, Json);
        });

        app.MapDelete("/api/plants/{name}", async (string name, bool? confirm, bool? deleteDataset) =>
        {
            if (confirm != true)
                return Error(StatusCodes.Status400BadRequest, "remove.confirm_required", "Removing drops the plant's tables. Confirm in the page (it sends ?confirm=true).");
            if (Ownership(services, name) is { } refused) return refused;
            try
            {
                // Read the entry first: removing the plant deletes its registry row.
                var entry = services.Registry.Find(name);
                string? dataset = entry?.DatasetCreated == true ? entry.Dataset : null;
                if (deleteDataset == true && (dataset is null || services.Datasets is null))
                {
                    string target = (entry?.Dataset ?? services.Dataset) is { } other ? "the Dataset " + other : "a Dataset";
                    return Error(StatusCodes.Status409Conflict, "remove.dataset_not_owned",
                        $"This plant writes to {target} that the page did not create, so the page never deletes it. Remove the plant without deleting its Dataset. Nothing was removed.");
                }

                await hosting.StopPlant(name);
                int dropped = services.Plants.Remove(name);
                hosting.Forget(name);
                if (deleteDataset != true)
                {
                    services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset = entry?.Dataset, datasetDeleted = false });
                    return Results.Json(new { simulation = name, droppedTables = dropped, datasetDeleted = false,
                        message = entry?.Dataset is { } kept
                            ? $"Tables and registration removed. The Dataset {kept} and its tags were kept; delete it in Historian when it is no longer needed."
                            : "Tables and registration removed. Historian tags already published are not affected." }, Json);
                }
                try { await services.Datasets!.Delete(dataset!, CancellationToken.None); }
                catch (RuntimeFailure failure)
                {
                    services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset, datasetDeleted = false, code = failure.Error.Code });
                    return Error(StatusCodes.Status502BadGateway, "remove.dataset_failed",
                        $"The plant's tables and registration were removed, but its Dataset {dataset} could not be deleted: {failure.Message} Delete it in Historian → Datasets.");
                }
                services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset, datasetDeleted = true });
                return Results.Json(new { simulation = name, droppedTables = dropped, datasetDeleted = true,
                    message = $"Tables, registration and the Dataset {dataset} with all its tags were removed." }, Json);
            }
            catch (RuntimeFailure failure) { return Failure(failure); }
        });

        // Each download serves either engine: a 2.0 plant from its model as before, a 3.0
        // plant from its design (DesignConnectSpec, DemoGuide.Design.cs).
        app.MapGet("/api/plants/{name}/connect-spec", (string name, string? format) => Download(services, name, model => format == "json"
            ? Results.Text(JsonSerializer.Serialize(PlantConnectSpec.Json(model), new JsonSerializerOptions(Json) { WriteIndented = true }), "application/json")
            : Results.Text(PlantConnectSpec.Markdown(model), "text/markdown; charset=utf-8"),
            (_, design) => format == "json"
                ? Results.Text(JsonSerializer.Serialize(DesignConnectSpec.Json(design, services.Registry.Find(name)?.Dataset ?? services.Dataset), new JsonSerializerOptions(Json) { WriteIndented = true }), "application/json")
                : Results.Text(DesignConnectSpec.Markdown(design), "text/markdown; charset=utf-8")));

        app.MapGet("/api/plants/{name}/atlas-starter", (string name) => Download(services, name, model =>
        {
            var spec = JsonSerializer.SerializeToNode(PlantConnectSpec.Json(model), Json)!;
            return Results.Text(spec["atlas"]!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), "application/json");
        }, (_, design) =>
        {
            var spec = JsonSerializer.SerializeToNode(DesignConnectSpec.Json(design, services.Registry.Find(name)?.Dataset ?? services.Dataset), Json)!;
            return Results.Text(spec["atlas"]!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), "application/json");
        }));

        // The Gage kit of a built plant: prompts, and the Connect and Atlas briefs to hand Gage.
        app.MapGet("/api/plants/{name}/gage/{kind}", (string name, string kind, string? format) => Download(services, name, model =>
            GageKit(kind, format, services, FindInterview(services, name)?.NeedsJson, model, services.Registry.Find(name)?.Dataset ?? services.Dataset),
            (_, design) => DesignGageKit(kind, format, FindInterview(services, name)?.NeedsJson, design, services.Registry.Find(name)?.Dataset ?? services.Dataset)));

        app.MapGet("/api/plants/{name}/demo-guide", (string name, string? format) => Download(services, name, model =>
        {
            var interview = services.Interviews.ApprovedSimulations().Contains(name) ? FindInterview(services, name) : null;
            string? dataset = services.Registry.Find(name)?.Dataset ?? services.Dataset;
            var guide = DemoGuide.Build(services.DemoGuideTemplate, services.Library, interview?.NeedsJson, model, dataset, services.Clock());
            return format == "html" ? Results.Text(guide.Html, "text/html; charset=utf-8") : Results.Text(guide.Markdown, "text/markdown; charset=utf-8");
        }, (registration, design) =>
        {
            // The story moments and KPIs come from the plant's history so far, as the live plant wrote it.
            var interview = services.Interviews.ApprovedSimulations().Contains(name) ? FindInterview(services, name) : null;
            string? dataset = services.Registry.Find(name)?.Dataset ?? services.Dataset;
            var now = services.Clock();
            var through = registration.TagCursorUtc is { } cursor && cursor < now ? cursor : now;
            var insight = services.Insights.Get(design, registration.ModelSha256, through);
            var guide = DemoGuide.BuildDesign(design, interview?.NeedsJson, insight, dataset, now);
            return format == "html" ? Results.Text(guide.Html, "text/html; charset=utf-8") : Results.Text(guide.Markdown, "text/markdown; charset=utf-8");
        }));
    }

    /// <summary>Stop, start and remove are only for plants approved in a web interview (flowsim_interviews.approved_simulation).</summary>
    /// <summary>
    /// Replaces a running plant with this interview's new draft, under the same
    /// name: stop it, empty its own Dataset (delete and create it again, same
    /// name and purge age), drop its tables, admit the new model with the anchor
    /// fixed now, and start it. Connect and Atlas setups that use its tables and
    /// tags keep working; the old data is gone. Each step that can fail before
    /// the tables are dropped leaves the old plant as it was and restarts it.
    /// </summary>
    private static async Task<IResult> Rebuild(Guid id, InterviewRecord record, string existing, JsonObject needs, string draftHash,
        WebServices services, PlantHostingService hosting)
    {
        if (Ownership(services, existing) is { } refused) return refused;
        var now = services.Clock();
        var anchor = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        // A design interview rebuilds with the 3.0 engine, a 2.0 interview with the 2.0 engine:
        // the order of the steps and the rollback below are the same for both.
        bool design = InterviewState.IsDesign(record.DraftModelJson!);
        IPlantRuntimeModel model;
        string? tagRoot = null;
        if (design)
        {
            var loadedDesign = IndustrialDataSim.Core.Design.DesignLoader.Load(record.DraftModelJson!, anchor);
            if (!loadedDesign.IsValid) return DraftInvalid(loadedDesign.Errors, design: true);
            model = new DesignRuntimeModel(loadedDesign.Design!);
        }
        else
        {
            var loaded = PlantModelLoader.Load(record.DraftModelJson!, anchor);
            if (!loaded.IsValid) return DraftInvalid(loaded.Errors, design: false);
            model = new LegacyPlantModel(loaded.Model!);
            tagRoot = loaded.Model!.TagRoot;
        }
        if (model.Simulation != existing)
            return Error(StatusCodes.Status409Conflict, "approve.name_changed", $"The new draft is named {model.Simulation}, but this interview changes {existing}. Ask the interviewer to {(design ? "design" : "compose")} it again as {existing}.");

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
                return Error(StatusCodes.Status502BadGateway, "approve.dataset_failed",
                    $"{existing} was not rebuilt: its Dataset {dataset} could not be emptied ({failure.Message}). Its tables are unchanged. Check Historian → Datasets, then approve again.");
            }
        }
        int dropped = services.Plants.Remove(existing);
        hosting.Forget(existing);
        PlantRegistration registration;
        try { registration = services.Plants.Admit(model, record.DraftModelJson!); }
        catch (RuntimeFailure failure)
        {
            services.Log.Write("plant.rebuild_failed", existing, new { step = "admit", code = failure.Error.Code, droppedTables = dropped });
            return Error(StatusCodes.Status500InternalServerError, "approve.rebuild_failed",
                $"{existing}'s old tables were removed, but the new plan could not be admitted: {failure.Message} Ask the interviewer to {(design ? "design" : "compose")} and preview the change again, then approve.");
        }
        services.Registry.Add(existing, id, dataset ?? entry?.Dataset ?? services.Dataset, datasetCreated: dataset is not null);
        services.Registry.SetHostingEnabled(existing, true);
        hosting.StartPlant(existing);
        needs[ApprovedDraftKey] = draftHash;
        needs[InterviewSession.ChangeBriefedKey] = false;
        services.Interviews.SaveState(id, needs.ToJsonString(), record.DraftModelJson, record.PreviewJson);
        services.Interviews.SetStatus(id, InterviewStatus.Approved);
        if (design) MarkDesignApproved(id, needs, services);
        services.Log.Write("plant.rebuilt", existing, new { interviewId = id, engine = model.Engine, anchorUtc = registration.AnchorUtc, startUtc = registration.StartUtc, droppedTables = dropped, datasetEmptied = dataset is not null });
        return Results.Json(new
        {
            simulation = existing, replaced = true,
            tablePrefix = model.TablePrefix, tagRoot,
            anchorUtc = registration.AnchorUtc, startUtc = registration.StartUtc,
            dataset = dataset ?? entry?.Dataset ?? services.Dataset, datasetEmptied = dataset is not null,
            tables = model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList(),
            message = $"{existing} was rebuilt from the new plan: its old tables{(dataset is null ? "" : " and the tag history in " + dataset)} were deleted, and it is backfilling, then runs live."
        }, Json, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>The Gage kit of a 3.0 design (a draft or a built plant), from the design: prompts, Connect brief, Atlas brief.</summary>
    private static IResult DesignGageKit(string kind, string? format, string? needsJson, IndustrialDataSim.Core.Design.PlantDesign design, string? dataset)
    {
        IResult Markdown(string text, string suffix) => Results.File(System.Text.Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8", $"{design.Simulation}-{suffix}.md");
        switch (kind)
        {
            case "prompts":
                var prompts = DemoGuide.DesignGagePrompts(design, dataset);
                return format == "json" ? Results.Json(prompts, Json) : Markdown(DemoGuide.GagePromptsMarkdown(prompts, design.Simulation), "gage-prompts");
            case "connect":
                return Markdown(DemoGuide.DesignConnectBrief(design, needsJson, dataset), "gage-connect");
            case "atlas":
                return Markdown(DemoGuide.DesignAtlasBrief(design, needsJson, dataset), "gage-atlas");
            default:
                return Error(StatusCodes.Status404NotFound, "gage.unknown_kit", "The Gage kit has prompts, connect and atlas.");
        }
    }

    /// <summary>One part of the Gage kit, as a file to save: prompts (Markdown, or JSON with format=json), or the Connect or Atlas brief.</summary>
    private static IResult GageKit(string kind, string? format, WebServices services, string? needsJson, PlantModel model, string? dataset)
    {
        string File(string suffix) => $"{model.Simulation}-{suffix}.md";
        IResult Markdown(string text, string suffix) => Results.File(System.Text.Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8", File(suffix));
        switch (kind)
        {
            case "prompts":
                var prompts = DemoGuide.GagePrompts(services.Library, needsJson, model, dataset);
                return format == "json" ? Results.Json(prompts, Json) : Markdown(DemoGuide.GagePromptsMarkdown(prompts, model), "gage-prompts");
            case "connect":
                return Markdown(DemoGuide.GageConnectBrief(services.Library, needsJson, model, dataset), "gage-connect");
            case "atlas":
                return Markdown(DemoGuide.GageAtlasBrief(services.Library, needsJson, model, dataset), "gage-atlas");
            default:
                return Error(StatusCodes.Status404NotFound, "gage.unknown_kit", "The Gage kit has prompts, connect and atlas.");
        }
    }

    /// <summary>
    /// The plant browser: read-only views of the plants this page built. A plant
    /// the page did not build answers 404 browse.not_found, the same as a name
    /// that does not exist. Reads are not logged.
    /// </summary>
    private static void MapBrowse(WebApplication app, WebServices services, PlantHostingService hosting)
    {
        var browser = new PlantBrowser(services, hosting);
        IResult Run(Func<object> read)
        {
            try { return Results.Json(read(), Json); }
            catch (BrowseRefusal refusal) { return Error(refusal.Status, refusal.Code, refusal.Message); }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        }
        app.MapGet("/api/browse/{name}", (string name) => Run(() => browser.Summary(name)));
        app.MapGet("/api/browse/{name}/tables", (string name) => Run(() => browser.Tables(name)));
        app.MapGet("/api/browse/{name}/overview", async (string name, CancellationToken stop) =>
        {
            try { return Results.Json(await browser.Overview(name, stop), Json); }
            catch (BrowseRefusal refusal) { return Error(refusal.Status, refusal.Code, refusal.Message); }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });
        app.MapGet("/api/browse/{name}/series", (string name) => Run(() => browser.Series(name)));
        app.MapGet("/api/browse/{name}/trend", async (string name, string[]? tag, DateTimeOffset? start, DateTimeOffset? end, CancellationToken stop) =>
        {
            try { return Results.Json(await browser.Trend(name, tag ?? [], start, end, stop), Json); }
            catch (BrowseRefusal refusal) { return Error(refusal.Status, refusal.Code, refusal.Message); }
            catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
        });
        app.MapGet("/api/browse/{name}/tables/{table}/rows", (string name, string table, string? sort, string? dir, string? q, bool? deleted, int? page) =>
            Run(() => browser.Rows(name, table, sort, dir, q, deleted == true, page ?? 1)));
    }

    private static IResult? Ownership(WebServices services, string name)
    {
        try
        {
            if (!services.Interviews.ApprovedSimulations().Contains(name))
                return Error(StatusCodes.Status403Forbidden, "plant.not_owned", "This plant was not approved from this page, so the page does not stop, start or remove it. Use the tool that created it (for example plant remove in its own container).");
            return null;
        }
        catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
    }

    /// <summary>A plant's download, rendered by <paramref name="render"/> for a 2.0 plant and by <paramref name="renderDesign"/> for a 3.0 plant.</summary>
    private static IResult Download(WebServices services, string name, Func<PlantModel, IResult> render,
        Func<PlantRegistration, IndustrialDataSim.Core.Design.PlantDesign, IResult> renderDesign)
    {
        try
        {
            var registration = services.Plants.Registration(name);
            if (registration is null) return Error(StatusCodes.Status404NotFound, "plant.not_admitted", "No plant with this name is registered in flow_data_sim.");
            if (registration.Engine == PlantEngines.Design)
            {
                var design = IndustrialDataSim.Core.Design.DesignLoader.Load(registration.ModelJson, registration.AnchorUtc);
                if (!design.IsValid) return Error(StatusCodes.Status409Conflict, "plant.stored_model_invalid", "The stored design no longer validates with this version of the simulator.");
                return renderDesign(registration, design.Design!);
            }
            var loaded = PlantModelLoader.Load(registration.ModelJson, registration.AnchorUtc);
            if (!loaded.IsValid) return Error(StatusCodes.Status409Conflict, "plant.stored_model_invalid", "The stored model no longer validates with this version of the simulator.");
            return render(loaded.Model!);
        }
        catch (RuntimeFailure failure) { return Failure(failure, StatusCodes.Status503ServiceUnavailable); }
    }

    /// <summary>The interview that approved a plant, for its needs profile. Looked up through the web registry.</summary>
    internal static InterviewRecord? FindInterview(WebServices services, string simulation)
    {
        var entry = services.Registry.List().FirstOrDefault(e => e.Simulation == simulation);
        return entry is null || entry.InterviewId == Guid.Empty ? null : services.Interviews.Load(entry.InterviewId);
    }
}
