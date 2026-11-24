using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Interview;

/// <summary>The model behind the interview. Production uses <see cref="GageInterviewModel"/>; tests script replies.</summary>
public interface IInterviewModel
{
    /// <summary>One Messages API call. Failures are <see cref="RuntimeFailure"/>s with gage.* codes that explain what to fix.</summary>
    Task<Message> CreateMessage(GageMessageRequest request, CancellationToken stop);
}

/// <summary>Claude through the Pulse Gage proxy (phase 5).</summary>
public sealed class GageInterviewModel(GageClient client) : IInterviewModel
{
    public Task<Message> CreateMessage(GageMessageRequest request, CancellationToken stop) => client.CreateMessage(request, stop);
}

public enum InterviewEventKind
{
    /// <summary>Text the interviewer wrote, to show in the chat.</summary>
    AssistantText,
    /// <summary>A tool is running, for example "Checking the plant model…".</summary>
    ToolActivity,
    /// <summary>A new preview is stored and can be shown.</summary>
    PreviewReady,
    /// <summary>The turn ended early (round or length limit, unexpected stop). The user can send a message to continue.</summary>
    Error,
    /// <summary>Gage could not be used ("explain and stop"): Text names the Pulse setting to fix.</summary>
    Stopped,
    /// <summary>The model declined the request.</summary>
    Refusal,
    /// <summary>
    /// Progress of the AI design pipeline (design_plant): Code is the event
    /// (design.stage, design.review, design.done) and Data its details
    /// (<see cref="Design.DesignProgress.ToJson"/>).
    /// </summary>
    DesignProgress
}

public sealed record InterviewEvent(InterviewEventKind Kind, string Text, string? Code = null)
{
    /// <summary>Structured details for the page (design progress); null for the other kinds.</summary>
    public JsonObject? Data { get; init; }
}

public static class InterviewOutcome
{
    public const string Completed = "completed", Stopped = "stopped", Refused = "refused", RoundLimit = "round_limit", LengthLimit = "length_limit", UnexpectedStop = "unexpected_stop";
}

/// <summary>How one user turn ended, with the tokens it used.</summary>
public sealed record InterviewTurnResult(string Outcome, InterviewUsage Usage, int ModelCalls, int ToolRounds);

public sealed class InterviewOptions
{
    /// <summary>Tool rounds allowed in one user turn before the turn is cut off.</summary>
    public int MaxToolRounds { get; init; } = 12;
    /// <summary>Always sent; GageClient streams, so a large value does not risk an HTTP timeout.</summary>
    public int MaxTokens { get; init; } = 16000;
    public int MaxUserMessageCharacters { get; init; } = 8000;
    /// <summary>
    /// Runs every interview as the 3.0 design flavor (<see cref="InterviewFlavors.Design"/>),
    /// whatever its stored flavor, and makes <see cref="InterviewSession.Start"/> create design
    /// interviews when no flavor is given. Off by default: the stored flavor decides (the web
    /// page creates design interviews explicitly). design_plant also needs a design store.
    /// </summary>
    public bool DesignTools { get; init; }
}

/// <summary>
/// One interview: a manual tool loop on the Gage client that the app owns.
///
/// A user turn appends the user's message, then repeats: ask the model; if it
/// called tools, run them all and return every result in one user message;
/// until the model ends its turn. Every message is stored before the next step
/// (append-only), and the status says whether a turn is in progress, so a
/// process killed mid-turn resumes exactly where it stopped
/// (<see cref="NeedsContinue"/>, <see cref="Continue"/>).
///
/// Stop reasons:
/// - end_turn / stop_sequence: the turn is complete;
/// - tool_use: run the tools and continue (at most MaxToolRounds rounds);
/// - max_tokens: continue once, telling the model it was cut off; a second
///   cut-off ends the turn with an Error event;
/// - refusal: the reply is not kept in the history; the page shows a plain message;
/// - anything else: kept where valid, and the turn ends with an Error event.
/// A gage.* failure (no model reachable, policy, throttling …) ends the turn
/// with a Stopped event carrying the explanation; nothing is retried.
/// </summary>
public sealed class InterviewSession
{
    private readonly IInterviewModel model;
    private readonly IInterviewStore store;
    private readonly InterviewTools tools;
    private readonly InterviewOptions options;
    private readonly IDesignStore? designs;
    private readonly Func<DateTimeOffset> clock;
    private readonly string systemPrompt;
    /// <summary>The replayable history (user and assistant messages), each as the exact JSON stored.</summary>
    private readonly List<string> history = [];
    private string status;

    private InterviewSession(Guid id, InterviewLibrary library, IInterviewModel model, IInterviewStore store, InterviewOptions? options,
        Func<DateTimeOffset>? clock, InterviewRecord record, IPlantDirectory? plants, IDesignStore? designs)
    {
        Id = id;
        this.model = model;
        this.store = store;
        this.designs = designs;
        this.options = options ?? new InterviewOptions();
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Flavor = this.options.DesignTools ? InterviewFlavors.Design : record.Flavor;
        bool design = Flavor == InterviewFlavors.Design;
        tools = new InterviewTools(library, this.clock, plants, design);
        systemPrompt = design ? InterviewPrompt.BuildDesign(plants is not null) : InterviewPrompt.Build(library, plants is not null);
        status = record.Status;
        State = new InterviewState
        {
            Needs = record.NeedsJson is { } needs ? JsonNode.Parse(needs)!.AsObject() : new JsonObject(),
            DraftModelJson = record.DraftModelJson,
            PreviewJson = record.PreviewJson,
            LockedSimulation = record.ApprovedSimulation
        };
        foreach (var message in record.Messages.Where(m => m.Role is "user" or "assistant")) history.Add(message.ContentJson);
        TotalUsage = record.Messages.Where(m => m.Usage is not null).Aggregate(InterviewUsage.None, (sum, m) => sum.Add(m.Usage!));
    }

    public Guid Id { get; }
    /// <summary>The interview's flavor: the 2.0 storyline interview or the 3.0 design interview.</summary>
    public string Flavor { get; }
    public InterviewState State { get; }
    public InterviewUsage TotalUsage { get; private set; }
    public IReadOnlyList<ToolUnion> ToolDefinitions => tools.Definitions;
    public string SystemPrompt => systemPrompt;

    /// <summary>True when the process stopped in the middle of a turn; call <see cref="Continue"/> to finish it.</summary>
    public bool NeedsContinue => status == InterviewStatus.InTurn;

    /// <summary>The number of user messages the user typed (tool results and continuation notes excluded).</summary>
    public int UserMessageCount => history.Count(IsTypedUserMessage);

    /// <param name="plants">The page's plants, for the existing-plant tools; null (CLI probe, tests) leaves them out.</param>
    /// <param name="designs">Where design_plant stores designs (design interviews); null leaves design_plant unable to run.</param>
    /// <param name="flavor">The interview's flavor; null: design with <see cref="InterviewOptions.DesignTools"/>, else plant (2.0).</param>
    public static InterviewSession Start(InterviewLibrary library, IInterviewModel model, IInterviewStore store,
        InterviewOptions? options = null, Func<DateTimeOffset>? clock = null, IPlantDirectory? plants = null, IDesignStore? designs = null, string? flavor = null)
    {
        var id = Guid.NewGuid();
        var now = (clock ?? (() => DateTimeOffset.UtcNow))();
        flavor ??= options?.DesignTools == true ? InterviewFlavors.Design : InterviewFlavors.Plant;
        if (flavor == InterviewFlavors.Plant) store.Create(id, now); else store.Create(id, now, flavor);
        return new InterviewSession(id, library, model, store, options, clock, store.Load(id)!, plants, designs);
    }

    public static InterviewSession Resume(Guid id, InterviewLibrary library, IInterviewModel model, IInterviewStore store,
        InterviewOptions? options = null, Func<DateTimeOffset>? clock = null, IPlantDirectory? plants = null, IDesignStore? designs = null)
    {
        var record = store.Load(id) ?? throw new RuntimeFailure("interview.not_found", "No interview with this id is stored in flow_data_sim. Start a new interview.");
        return new InterviewSession(id, library, model, store, options, clock, record, plants, designs);
    }

    /// <summary>Needs key: set once the model has been told this interview now changes a running plant.</summary>
    public const string ChangeBriefedKey = "changeBriefed";

    /// <summary>
    /// Runs one user turn. An interrupted earlier turn is finished first.
    /// <paramref name="attachments"/> are ids of files already stored for this
    /// interview (<see cref="IInterviewStore.SaveAttachment"/>); the message may
    /// be only attachments, without text.
    /// </summary>
    public async Task<InterviewTurnResult> Send(string userText, Action<InterviewEvent>? onEvent = null, CancellationToken stop = default,
        IReadOnlyList<Guid>? attachments = null)
    {
        string text = userText.Trim();
        var files = (attachments ?? []).Distinct().ToList();
        if (text.Length == 0 && files.Count == 0)
            throw new RuntimeFailure("interview.empty_message", "Type a message for the interviewer.");
        if (text.Length > options.MaxUserMessageCharacters)
            throw new RuntimeFailure("interview.message_too_long", $"Keep a message under {options.MaxUserMessageCharacters} characters.");
        if (files.Count > AttachmentReader.MaxFilesPerMessage)
            throw new RuntimeFailure("interview.too_many_attachments", $"Attach at most {AttachmentReader.MaxFilesPerMessage} files to one message; send the rest with the next one.");
        var stored = new List<StoredAttachment>();
        foreach (var fileId in files)
            stored.Add(store.LoadAttachment(Id, fileId)
                ?? throw new RuntimeFailure("interview.attachment_not_found", "An attached file is no longer stored for this interview. Remove it and attach it again."));
        if (NeedsContinue) await Continue(onEvent, stop);

        var content = new JsonArray();
        // The first turn carries the per-session facts, so the system prompt stays identical across sessions.
        if (history.Count == 0) content.Add(TextBlock(InterviewPrompt.SessionFacts(Id, clock())));
        // An interview started from a saved design ("Start from this") says so once, at its start.
        if (history.Count == 0 && State.Needs[InterviewState.BasedOnKey] is JsonObject basedOn)
            content.Add(TextBlock(InterviewPrompt.BasedOnFacts(basedOn)));
        // After approval the conversation continues as a change to the running plant: say so once.
        if (State.LockedSimulation is { } locked && State.Needs[ChangeBriefedKey]?.GetValue<bool>() != true)
        {
            content.Add(TextBlock(Flavor == InterviewFlavors.Design
                ? InterviewPrompt.DesignChangeFacts(locked, State.Needs[InterviewState.DesignKey]?["id"]?.GetValue<string>(), clock())
                : InterviewPrompt.ChangeFacts(locked, clock())));
            State.Needs[ChangeBriefedKey] = true;
            // Plants approved before this was recorded: the current draft is what runs.
            if (State.Needs[InterviewState.ApprovedDraftKey] is null && State.DraftModelJson is { } running)
                State.Needs[InterviewState.ApprovedDraftKey] = InterviewState.DraftHash(running);
            store.SaveState(Id, State.Needs.ToJsonString(), State.DraftModelJson, State.PreviewJson);
        }
        // Files before the question, as the provider recommends. Only a reference is stored.
        foreach (var file in stored) { content.Add(AttachmentReader.Reference(file)); attachmentCache[file.Id] = file; }
        if (text.Length > 0) content.Add(TextBlock(text));
        Append([("user", Message("user", content), null)], InterviewStatus.InTurn);
        return await RunTurn(onEvent ?? (_ => { }), stop);
    }

    /// <summary>Finishes a turn the process was killed in: runs pending tool calls or asks the model again.</summary>
    public Task<InterviewTurnResult> Continue(Action<InterviewEvent>? onEvent = null, CancellationToken stop = default) =>
        NeedsContinue && history.Count > 0
            ? RunTurn(onEvent ?? (_ => { }), stop)
            : Task.FromResult(new InterviewTurnResult(InterviewOutcome.Completed, InterviewUsage.None, 0, 0));

    private async Task<InterviewTurnResult> RunTurn(Action<InterviewEvent> emit, CancellationToken stop)
    {
        int rounds = 0, calls = 0;
        bool continuedAfterLength = false;
        var usage = InterviewUsage.None;
        InterviewTurnResult Result(string outcome) => new(outcome, usage, calls, rounds);

        while (true)
        {
            var last = JsonNode.Parse(history[^1])!.AsObject();
            if (last["role"]!.GetValue<string>() == "assistant")
            {
                var toolUses = ToolUses(last);
                if (toolUses.Count == 0)
                {
                    SetStatus(InterviewStatus.Open);
                    return Result(InterviewOutcome.Completed);
                }
                if (rounds >= options.MaxToolRounds)
                {
                    // Close the pending calls so the history stays valid, then hand the turn back to the user.
                    var closing = ErrorResults(toolUses, $"Not run: this turn reached its limit of {options.MaxToolRounds} tool rounds. Answer the user with what you have, and ask how to continue.");
                    Append([("user", Message("user", closing), null), Notice("round_limit")], InterviewStatus.Open);
                    emit(new(InterviewEventKind.Error, $"The interviewer used {options.MaxToolRounds} tool steps without finishing this answer. Send a message (for example \"continue\") to carry on.", "interview.round_limit"));
                    return Result(InterviewOutcome.RoundLimit);
                }
                rounds++;
                var results = new JsonArray();
                // Model calls a tool makes itself (design_plant) count in this turn; their
                // usage is stored on a notice row so it survives a reload.
                var toolUsage = InterviewUsage.None;
                var context = new ToolContext(model, designs, Id, AttachmentsSoFar, emit, stop)
                {
                    AddUsage = (used, count) => { toolUsage = toolUsage.Add(used); calls += count; },
                    UserMessages = UserMessageCount
                };
                foreach (var (toolId, name, input) in toolUses)
                {
                    emit(new(InterviewEventKind.ToolActivity, InterviewTools.Activity(name)));
                    var outcome = await tools.ExecuteAsync(name, input, State, context);
                    if (outcome.NeedsChanged || outcome.DraftChanged || outcome.PreviewChanged)
                        store.SaveState(Id, State.Needs.ToJsonString(), State.DraftModelJson, State.PreviewJson);
                    if (outcome.PreviewChanged && State.PreviewJson is not null)
                        emit(new(InterviewEventKind.PreviewReady, "The plant preview is ready."));
                    results.Add(ToolResult(toolId, outcome.Content, outcome.IsError));
                }
                usage = usage.Add(toolUsage);
                TotalUsage = TotalUsage.Add(toolUsage);
                var resultRows = new List<(string, string, InterviewUsage?)> { ("user", Message("user", results), null) };
                if (toolUsage != InterviewUsage.None) resultRows.Add(Notice("tool_model_calls", toolUsage));
                Append(resultRows, InterviewStatus.InTurn);
                continue;
            }

            // The last message is the user's (text or tool results): ask the model.
            Message reply;
            try
            {
                reply = await model.CreateMessage(new GageMessageRequest(BuildMessages(), options.MaxTokens) { System = systemPrompt, Tools = tools.Definitions }, stop);
            }
            catch (RuntimeFailure failure)
            {
                Append([Notice(failure.Error.Code)], InterviewStatus.Open);
                emit(new(InterviewEventKind.Stopped, failure.Message, failure.Error.Code));
                return Result(InterviewOutcome.Stopped);
            }
            calls++;
            var replyUsage = UsageOf(reply);
            usage = usage.Add(replyUsage);
            TotalUsage = TotalUsage.Add(replyUsage);

            var content = JsonNode.Parse(JsonSerializer.Serialize(reply.Content))!.AsArray();
            string assistantText = string.Concat(content.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "text").Select(b => b["text"]?.GetValue<string>()));
            string stopReason = reply.StopReason?.Raw() ?? "";
            var replyToolUses = ToolUses(new JsonObject { ["content"] = content.DeepClone() });

            if (stopReason == "refusal")
            {
                // Not kept: replaying refused content would only invite the same refusal.
                Append([Notice("refusal", replyUsage)], InterviewStatus.Open);
                emit(new(InterviewEventKind.Refusal, "The model declined to continue with that request. Rephrase it, or ask about a different part of the demo.", "interview.refusal"));
                return Result(InterviewOutcome.Refused);
            }

            if (assistantText.Length > 0) emit(new(InterviewEventKind.AssistantText, assistantText));
            var assistant = content.Count > 0 ? ("assistant", Message("assistant", content), replyUsage) : ((string, string, InterviewUsage?)?)null;

            switch (stopReason)
            {
                case "tool_use" when replyToolUses.Count > 0:
                    Append([assistant!.Value], InterviewStatus.InTurn);
                    continue;

                case "end_turn" or "stop_sequence" or "tool_use":
                    if (assistant is { } done && replyToolUses.Count == 0) Append([done], InterviewStatus.Open);
                    else if (assistant is { } withTools)
                        Append([withTools, ("user", Message("user", ErrorResults(replyToolUses, "Not run: the turn ended.")), null)], InterviewStatus.Open);
                    else Append([Notice("empty_reply", replyUsage)], InterviewStatus.Open);
                    return Result(InterviewOutcome.Completed);

                case "max_tokens" when !continuedAfterLength:
                {
                    continuedAfterLength = true;
                    // Continue once. Truncated tool calls may be incomplete, so they are not run.
                    var followUp = ErrorResults(replyToolUses, "Not run: your reply hit the length limit before this call was complete. Call it again.");
                    followUp.Add(TextBlock("[Note from the interview service] Your previous reply was cut off by the length limit. Continue from where it stopped, more briefly."));
                    var appended = new List<(string, string, InterviewUsage?)>();
                    if (assistant is { } partial) appended.Add(partial);
                    appended.Add(("user", Message("user", followUp), null));
                    Append(appended, InterviewStatus.InTurn);
                    continue;
                }

                default:
                {
                    // A second max_tokens, or a stop reason this loop does not expect (pause_turn,
                    // model_context_window_exceeded, a proxy's own value …): keep what is valid and stop.
                    var appended = new List<(string, string, InterviewUsage?)>();
                    if (assistant is { } kept) appended.Add(kept);
                    if (assistant is not null && replyToolUses.Count > 0)
                        appended.Add(("user", Message("user", ErrorResults(replyToolUses, "Not run: the turn ended early.")), null));
                    bool length = stopReason == "max_tokens";
                    appended.Add(Notice(length ? "length_limit" : "unexpected_stop", assistant is null ? replyUsage : null));
                    Append(appended, InterviewStatus.Open);
                    emit(length
                        ? new(InterviewEventKind.Error, "The interviewer's answer was cut off twice by the length limit. Send a message asking for a shorter answer to continue.", "interview.length_limit")
                        : new(InterviewEventKind.Error, $"The model stopped for a reason the interview does not handle ({SafeStopReason(stopReason)}). Send a message to continue.", "interview.unexpected_stop"));
                    return Result(length ? InterviewOutcome.LengthLimit : InterviewOutcome.UnexpectedStop);
                }
            }
        }
    }

    // ---------------- history ----------------

    /// <summary>Every file attached in this interview so far, in the order attached (for design_plant's brief).</summary>
    private IReadOnlyList<StoredAttachment> AttachmentsSoFar()
    {
        var files = new List<StoredAttachment>();
        var seen = new HashSet<Guid>();
        foreach (var json in history.Where(h => h.Contains("\"attachment\"", StringComparison.Ordinal)))
            foreach (var block in (JsonNode.Parse(json)?["content"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() != "attachment" || !Guid.TryParse(block["id"]?.GetValue<string>(), out var fileId) || !seen.Add(fileId)) continue;
                if (!attachmentCache.TryGetValue(fileId, out var file)) attachmentCache[fileId] = file = store.LoadAttachment(Id, fileId);
                if (file is not null) files.Add(file);
            }
        return files;
    }

    private readonly Dictionary<Guid, StoredAttachment?> attachmentCache = [];

    /// <summary>
    /// The history as the model receives it: stored messages as they are, except
    /// that each attachment reference becomes the file's document or image block.
    /// The expansion is the same on every call, so the request prefix stays stable.
    /// </summary>
    private List<MessageParam> BuildMessages() => history.Select(json =>
    {
        if (!json.Contains("\"attachment\"", StringComparison.Ordinal)) return JsonSerializer.Deserialize<MessageParam>(json)!;
        var message = JsonNode.Parse(json)!.AsObject();
        var expanded = new JsonArray();
        foreach (var block in (message["content"] as JsonArray ?? []).Select(b => b?.DeepClone()))
        {
            if (block is JsonObject reference && reference["type"]?.GetValue<string>() == "attachment")
            {
                var fileId = Guid.TryParse(reference["id"]?.GetValue<string>(), out var parsed) ? parsed : Guid.Empty;
                if (!attachmentCache.TryGetValue(fileId, out var file)) attachmentCache[fileId] = file = store.LoadAttachment(Id, fileId);
                if (file is null) expanded.Add(TextBlock($"[The attached file {reference["name"]?.GetValue<string>()} is no longer stored.]"));
                else foreach (var modelBlock in AttachmentReader.ModelBlocks(file)) expanded.Add(modelBlock?.DeepClone());
            }
            else expanded.Add(block);
        }
        message["content"] = expanded;
        return JsonSerializer.Deserialize<MessageParam>(message.ToJsonString())!;
    }).ToList();

    private void Append(IReadOnlyList<(string Role, string ContentJson, InterviewUsage? Usage)> messages, string newStatus)
    {
        store.Append(Id, messages, newStatus);
        foreach (var message in messages.Where(m => m.Role is "user" or "assistant")) history.Add(message.ContentJson);
        status = newStatus;
    }

    private void SetStatus(string newStatus)
    {
        if (status == newStatus) return;
        store.SetStatus(Id, newStatus);
        status = newStatus;
    }

    /// <summary>A notice row: what the page was told. Never replayed. Usage is kept when the reply itself is not stored.</summary>
    private static (string, string, InterviewUsage?) Notice(string code, InterviewUsage? usage = null) =>
        ("notice", new JsonObject { ["code"] = code }.ToJsonString(), usage);

    private static string Message(string role, JsonArray content) => new JsonObject { ["role"] = role, ["content"] = content }.ToJsonString();

    private static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject ToolResult(string toolUseId, string content, bool isError)
    {
        var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = toolUseId, ["content"] = content };
        if (isError) block["is_error"] = true;
        return block;
    }

    private static JsonArray ErrorResults(IEnumerable<(string Id, string Name, JsonElement Input)> toolUses, string reason) =>
        new(toolUses.Select(t => (JsonNode)ToolResult(t.Id, new JsonObject { ["valid"] = false, ["errors"] = new JsonArray(new JsonObject { ["code"] = "tool.not_run", ["path"] = "$", ["message"] = reason }) }.ToJsonString(), true)).ToArray());

    private static List<(string Id, string Name, JsonElement Input)> ToolUses(JsonObject message) =>
        (message["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(b => b["type"]?.GetValue<string>() == "tool_use")
            .Select(b => (b["id"]!.GetValue<string>(), b["name"]!.GetValue<string>(), JsonSerializer.SerializeToElement(b["input"])))
            .ToList();

    private static bool IsTypedUserMessage(string json)
    {
        var message = JsonNode.Parse(json)!.AsObject();
        if (message["role"]?.GetValue<string>() != "user") return false;
        var blocks = (message["content"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return blocks.All(b => b["type"]?.GetValue<string>() is "text" or "attachment") &&
            !blocks.Any(b => b["text"]?.GetValue<string>()?.StartsWith("[Note from the interview service]", StringComparison.Ordinal) == true);
    }

    /// <summary>A stop reason comes from the provider or proxy: show only a short run of safe characters.</summary>
    private static string SafeStopReason(string stopReason)
    {
        string safe = new(stopReason.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-').Take(60).ToArray());
        return safe.Length == 0 ? "no stop reason" : safe;
    }

    private static InterviewUsage UsageOf(Message reply) => new(reply.Usage.InputTokens, reply.Usage.OutputTokens,
        reply.Usage.CacheReadInputTokens ?? 0, reply.Usage.CacheCreationInputTokens ?? 0);
}
