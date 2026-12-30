using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CadMcp.Core;

namespace CadMcp.Providers;

public sealed record ProviderOptions(string Executable, string McpExecutable, string WorkingDirectory,
    string? Model = null, string? ReasoningEffort = null, IReadOnlyList<string>? McpArguments = null,
    int MaxSubagents = 3, string? OwnerId = null, string? CadSessionId = null, string? CadDocumentId = null, ComputerUseTarget? ComputerUseTarget = null,
    Func<bool>? ComputerUseAccessStillValid = null, ProviderAuthentication? Authentication = null)
{
    public Dictionary<string,string> CadEnvironment => new() { ["CAD_MCP_OWNER_ID"] = OwnerId ?? "", ["CAD_MCP_SESSION_ID"] = CadSessionId ?? "", ["CAD_MCP_DOCUMENT_ID"] = CadDocumentId ?? "" };
}
public sealed record ChatEvent(string Kind, string Text, ProviderTokenUsage? Usage = null, CodexRateLimits? RateLimits = null,
    string? Tool = null, string? Phase = null);
public interface IChatProvider
{
    string? SessionId { get; set; }
    Task<InputReceipt> SteerAsync(ChatInput input, CancellationToken ct);
    IAsyncEnumerable<ChatEvent> SendAsync(string prompt, CancellationToken ct, IReadOnlyList<ChatAttachment>? attachments = null);
}

public static class ProviderProcess
{
    public static ProcessStartInfo StartInfo(ProviderOptions options, IEnumerable<string> arguments)
    {
        LocalWorkPolicy.RequireLocal(options.WorkingDirectory);
        var info = new ProcessStartInfo(InstalledCodex.Resolve(options.Executable))
        {
            WorkingDirectory = options.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }
    /// <summary>
    /// Best effort: also runs as a cancellation callback, where an exception would surface in AutoCAD's UI thread or on a
    /// timer thread and end acad.exe. Kill throws AggregateException when a descendant cannot be terminated.
    /// </summary>
    public static void Stop(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine("CAD MCP: stopping the provider process failed: " + e.Message); }
    }
    public static async Task StopAndWaitAsync(Process p)
    {
        Stop(p);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { }
    }
    public static async Task FinishAsync(Process p, Task stderr)
    {
        await StopAndWaitAsync(p);
        try { await stderr.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }
    }
    public static async Task<string> DrainErrors(Process p, Func<string, string>? redactor = null)
    {
        var text = new StringBuilder();
        while (await p.StandardError.ReadLineAsync() is { } line)
        {
            string safe = redactor?.Invoke(line) ?? line;
            if (text.Length < 8192) text.AppendLine(safe[..Math.Min(safe.Length, 1024)]);
        }
        return text.ToString();
    }
    /// <summary>Observe a read that is abandoned when the process is stopped, so its fault is not reported as unobserved.</summary>
    internal static void Forget(Task? task) => task?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
}

internal static class ProviderJson
{
    internal static JsonElement Redact(JsonElement value, ProviderAuthentication? authentication)
    {
        if (authentication is null) return value;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            void Write(JsonElement item)
            {
                switch (item.ValueKind)
                {
                    case JsonValueKind.Object:
                        writer.WriteStartObject();
                        foreach (var property in item.EnumerateObject()) { writer.WritePropertyName(authentication.Redact(property.Name)); Write(property.Value); }
                        writer.WriteEndObject(); break;
                    case JsonValueKind.Array:
                        writer.WriteStartArray(); foreach (var entry in item.EnumerateArray()) Write(entry); writer.WriteEndArray(); break;
                    case JsonValueKind.String: writer.WriteStringValue(authentication.Redact(item.GetString()!)); break;
                    default: item.WriteTo(writer); break;
                }
            }
            Write(value);
        }
        using var sanitized = JsonDocument.Parse(buffer.ToArray());
        return sanitized.RootElement.Clone();
    }
    public static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    public static int? Id(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out int value) ? value : null;
    public static JsonElement Child(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) ? value : default;
}

public sealed class ClaudeProvider(ProviderOptions options) : IChatProvider
{
    public string? SessionId { get; set; }
    private readonly LiveInput live = new();
    /// <summary>Quiet period after a result that did not list its messages, before merged messages are assumed answered.</summary>
    internal TimeSpan QuietAfterResult { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(90);
    internal TimeSpan EventSilenceTimeout { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan AcknowledgementTimeout { get => live.AcknowledgementTimeout; set => live.AcknowledgementTimeout = value; }
    public Task<InputReceipt> SteerAsync(ChatInput input, CancellationToken ct) => live.SendAsync(input with { Attachments = ChatAttachments.Capture(input.Attachments) }, ct);
    // Read-only built-in tools: the working folder and the files the user attached, never anything else.
    private static readonly string[] ReadTools = ["Read", "Glob", "Grep"];
    private static readonly JsonSerializerOptions SettingsJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public string[] Arguments() => Arguments(Array.Empty<ChatAttachment>());
    /// <param name="attachments">Files of the message: Claude may read exactly these, wherever they are on disk.</param>
    public string[] Arguments(IReadOnlyList<ChatAttachment> attachments)
    {
        if (options.MaxSubagents is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(options.MaxSubagents));
        var config = JsonSerializer.Serialize(new { mcpServers = new { cad = new { command = options.McpExecutable, args = options.McpArguments ?? Array.Empty<string>(), env = options.CadEnvironment } } });
        var args = new List<string> { "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--mcp-config", config, "--strict-mcp-config", "--allowedTools", "mcp__cad__*" };
        // --allowedTools takes a list: the helper and web search permissions must directly follow it, before any other option.
        // Without the web search permission every search the agents may make is refused: print mode has nobody to ask.
        if (options.MaxSubagents > 0) args.Add("Agent(cad_researcher)");
        args.Add("WebSearch");
        // Attached files live anywhere; reading outside the working folder needs a rule per file. The rules go in
        // settings JSON: --allowedTools splits its list at spaces next to parentheses, as in "План (ред. 2).pdf".
        var readable = attachments.Where(file => file.Text is null).Select(file => ReadRule(file.Path)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (readable.Length > 0) args.AddRange(["--settings", JsonSerializer.Serialize(new { permissions = new { allow = readable } }, SettingsJson)]);
        if (!string.IsNullOrWhiteSpace(options.Model)) args.AddRange(["--model", options.Model]);
        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort)) args.AddRange(["--effort", options.ReasoningEffort]);
        if (options.MaxSubagents > 0)
        {
            var readOnlyEnvironment = new Dictionary<string, string>(options.CadEnvironment) { ["CAD_MCP_READ_ONLY"] = "1" };
            args.AddRange(["--agents", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["cad_primary"] = new
                {
                    description="CAD coordinator and sole drawing writer",
                    prompt=CadAgent.Instructions,
                    tools=new[]{"mcp__cad__*","Agent(cad_researcher)","WebSearch"}.Concat(ReadTools).ToArray()
                },
                ["cad_researcher"] = new
                {
                    description = "Read-only CAD researcher for independent drawing inspection, calculations and quality checks. Use for parallel subtasks; report evidence to the primary assistant.",
                    prompt = "Analyze the assigned CAD question independently. Use CAD tools only to read the drawing. Do not edit, run AutoLISP, export or publish. Return concise findings, measurements, assumptions and uncertainty to the primary assistant. " + CadAgent.LanguagePolicy(UiText.Language),
                    mcpServers=new object[]{new Dictionary<string,object>{["cad"] = new {command=options.McpExecutable,args=options.McpArguments??Array.Empty<string>(),env=readOnlyEnvironment}}},
                    tools = CadOperations.HelperAllowed.Concat(CadOperations.HostTools).Order(StringComparer.Ordinal).Select(tool => "mcp__cad__" + tool).Append("WebSearch").Concat(ReadTools).ToArray()
                }
            }),"--agent","cad_primary"]);
        }
        // The selected agent's prompt replaces the default system prompt, so with an agent the instructions
        // are not appended a second time. That also keeps the command line far below the Windows limit.
        // Without helpers the built-in tools are cut to the same read-only set the agents have.
        else args.AddRange(["--disallowedTools", "Agent", "--tools", string.Join(",", ReadTools.Append("WebSearch")), "--append-system-prompt", CadAgent.Instructions]);
        if (SessionId is not null) args.AddRange(["--resume", SessionId]);
        args.AddRange(["--input-format", "stream-json", "--replay-user-messages"]);
        return args.ToArray();
    }

    /// <summary>
    /// A permission rule that lets Claude read exactly one file. Claude Code matches absolute paths from the filesystem
    /// root (//path) and normalizes Windows paths to POSIX form (C:\Users becomes /c/Users); the gitignore pattern
    /// characters are escaped. Network paths get no rule: Claude Code checks those reads on its own.
    /// </summary>
    internal static string? ReadRule(string path)
    {
        string normalized;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
            normalized = "/" + char.ToLowerInvariant(path[0]) + "/" + path[3..].Replace('\\', '/');
        else if (path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal)) normalized = path;
        else return null;
        var rule = new StringBuilder("Read(/");
        foreach (char c in normalized)
        {
            if (c is '\\' or '*' or '?' or '[' or ']') rule.Append('\\');
            rule.Append(c);
        }
        return rule.Append(')').ToString();
    }

    public async IAsyncEnumerable<ChatEvent> SendAsync(string prompt, [EnumeratorCancellation] CancellationToken ct, IReadOnlyList<ChatAttachment>? attachments = null)
    {
        attachments = ChatAttachments.Capture(attachments ?? Array.Empty<ChatAttachment>());
        if (options.Authentication is { } authentication) await authentication.EnsureClaudeCompatibilityAsync(options, ct);
        var attempt = new Attempt();
        await foreach (var item in RunAsync(prompt, attachments, attempt, ct)) yield return item;
        if (!attempt.SessionMissing) yield break;
        // Claude Code keeps conversations per working folder and deletes old ones; the saved id then no longer
        // resumes and every message of the chat would fail. Start over and say so: the earlier context is gone.
        SessionId = null;
        yield return new("status", UiText.T("Прежний диалог Claude Code не найден (его удалил Claude Code или изменилась рабочая папка); начат новый диалог"));
        await foreach (var item in RunAsync(prompt, attachments, new Attempt(), ct)) yield return item;
    }

    private sealed class Attempt { public bool SessionMissing; }

    private async IAsyncEnumerable<ChatEvent> RunAsync(string prompt, IReadOnlyList<ChatAttachment> attachments, Attempt attempt, [EnumeratorCancellation] CancellationToken ct)
    {
        var start = ProviderProcess.StartInfo(options, Arguments(attachments));
        options.Authentication?.ConfigureClaude(start);
        if (options.MaxSubagents > 0) start.Environment["CLAUDE_CODE_MAX_CONCURRENT_SUBAGENTS"] = options.MaxSubagents.ToString();
        string? resumed = SessionId;
        using var p = Process.Start(start) ?? throw new IOException("Cannot start Claude Code");
        using var registration = ct.Register(() => ProviderProcess.Stop(p));
        Func<string, string>? redactor = options.Authentication is { } authentication ? authentication.Redact : null;
        var stderr = ProviderProcess.DrainErrors(p, redactor);
        var lines = new ProviderLines(p.StandardOutput.BaseStream, diagnosticRedactor: redactor);
        var textRedactor = options.Authentication?.CreateStreamRedactor();
        var summaryRedactor = options.Authentication?.CreateStreamRedactor();
        Task<JsonDocument?>? reading = null;
        bool completed = false, streamed = false, initialized = false, thinking = false, started = false;
        string? limitWarning = null;
        var pendingTools = new Dictionary<string, string>(StringComparer.Ordinal);
        var pendingArguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var startupClock = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.FromSeconds(-1);
        async Task<JsonDocument?> ReadNext()
        {
            TimeSpan budget = started ? EventSilenceTimeout : StartupTimeout - startupClock.Elapsed;
            string message = UiText.T(started
                ? "Claude Code не передавал события слишком долго. Проверьте квитанции CAD; автоматического повтора нет."
                : "Claude Code не начал задачу за отведённое время. Автоматического повтора правок нет.");
            if (budget <= TimeSpan.Zero) throw new IOException(message);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(budget);
            using var stopSilentProcess = deadline.Token.Register(() => ProviderProcess.Stop(p));
            try
            {
                var document = await lines.ReadAsync(deadline.Token);
                if (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { document?.Dispose(); throw new IOException(message); }
                return document;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException(message); }
            catch (IOException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { throw new IOException(message, error); }
        }
        try
        {
            var turns = new ClaudeTurns(Guid.NewGuid().ToString());
            var acknowledgements = new ConcurrentDictionary<string,int>();
            using var writes = new SemaphoreSlim(1,1);
            async Task WriteInput(ChatInput input,string uuid,CancellationToken token)
            {
                var message = LiveInput.ClaudeMessage(input,uuid);
                await writes.WaitAsync(token);
                try { await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(),token); await p.StandardInput.FlushAsync(token); }
                finally { writes.Release(); }
            }
            await WriteInput(new(prompt,attachments),Guid.NewGuid().ToString(),ct);
            live.Open(async (id,input,token) =>
            {
                string uuid=Guid.NewGuid().ToString();acknowledgements[uuid]=id;
                try { await WriteInput(input,uuid,token); }
                catch { acknowledgements.TryRemove(uuid,out _);throw; }
            });
            yield return new("input_ready",UiText.T("Claude принимает дополнения"));
            // After a result, Claude may still owe answers to acknowledged follow-ups, or follow-ups may still
            // await acknowledgement. Then the output is polled so the turn can finish without another line.
            bool turnActive = true;
            DateTimeOffset lastResult = DateTimeOffset.MinValue;
            while (true)
            {
                reading ??= ReadNext();
                if (!turnActive && !reading.IsCompleted)
                {
                    await Task.WhenAny(reading, Task.Delay(250, ct));
                    if (!reading.IsCompleted)
                    {
                        if (turns.Settled(DateTimeOffset.UtcNow - lastResult >= QuietAfterResult) && live.TryClose())
                        { completed = true; yield return new("completed","completed"); yield break; }
                        continue;
                    }
                }
                var json = await reading; reading = null;
                if (json is null) break;
                using (json)
                {
                    if (startupClock.Elapsed - lastHeartbeat >= TimeSpan.FromSeconds(1))
                    { lastHeartbeat = startupClock.Elapsed; yield return new("heartbeat", ""); }
                    var e = ProviderJson.Redact(json.RootElement, options.Authentication);
                    string? type = ProviderJson.Text(e, "type");
                    string? subtype = ProviderJson.Text(e, "subtype");
                    started |= type is "stream_event" or "assistant" or "user" or "result" || type == "system" && subtype == "init";
                    // Lines of a helper carry the tool call that started it; only the main agent speaks to the user.
                    bool main = ProviderJson.Child(e, "parent_tool_use_id").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
                    // session_id repeats on nearly every streamed line; report it only when it changes.
                    if (ProviderJson.Text(e, "session_id") is { } sid && sid != SessionId) { SessionId = sid; yield return new("session", sid); }
                    if (type is "stream_event" or "assistant" or "user") turnActive = true;
                    if (type == "system" && subtype == "init" && !initialized)
                    {
                        // The model Claude Code resolved for this session, e.g. claude-opus-5-5 for "opus".
                        initialized = true;
                        if (ProviderJson.Text(e, "model") is { Length: > 0 } model) yield return new("model", model);
                        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort)) yield return new("effort", options.ReasoningEffort);
                    }
                    if (type == "system" && subtype == "thinking_tokens" && ProviderJson.Child(e, "estimated_tokens") is { ValueKind: JsonValueKind.Number } estimate && estimate.TryGetInt32(out int tokens))
                        yield return new("status", UiText.T("Claude рассуждает: около ") + tokens + UiText.T(" токенов"));
                    if (options.Authentication is null && type == "rate_limit_event" && ProviderJson.Child(e, "rate_limit_info") is { ValueKind: JsonValueKind.Object } limit
                        && ProviderJson.Text(limit, "status") == "allowed_warning" && LimitWarning(limit) is { } warning && warning != limitWarning)
                    { limitWarning = warning; yield return new("status", warning); }
                    if (type == "user" && ProviderJson.Text(e, "uuid") is {} uuid && acknowledgements.TryRemove(uuid,out int receiptId))
                    {
                        turns.Acknowledge(uuid);
                        live.Resolve(receiptId,new("accepted",UiText.T("Claude принял дополнение; оно включено в очередь этой сессии")));
                    }
                    if (type == "stream_event" && main)
                    {
                        var streamEvent = ProviderJson.Child(e, "event");
                        var delta = ProviderJson.Child(streamEvent, "delta");
                        if (ProviderJson.Text(streamEvent, "type") == "content_block_start")
                        {
                            bool startsThinking = ProviderJson.Text(ProviderJson.Child(streamEvent, "content_block"), "type") == "thinking";
                            if (startsThinking && !thinking) yield return new("status", UiText.T("Claude рассуждает"));
                            thinking = startsThinking;
                        }
                        // Claude Code shows a summary of the reasoning when it has one, never the reasoning itself.
                        if (ProviderJson.Text(delta, "thinking") is { Length: > 0 } summary)
                        {
                            string safe = summaryRedactor?.Push(summary) ?? summary;
                            if (safe.Length > 0) yield return new("reasoning_summary", safe);
                        }
                        if (ProviderJson.Text(delta, "text") is { } text)
                        {
                            streamed = true; string safe = textRedactor?.Push(text) ?? text;
                            if (safe.Length > 0) yield return new("text", safe);
                        }
                    }
                    if (type == "assistant" && ProviderJson.Child(ProviderJson.Child(e, "message"), "content") is { ValueKind: JsonValueKind.Array } blocks)
                        foreach (var block in blocks.EnumerateArray())
                            if (ProviderJson.Text(block, "type") == "tool_use" && ProviderJson.Text(block, "name") is { } toolName)
                            {
                                if (ProviderJson.Text(block, "id") is { } id) { pendingTools[id] = toolName; var input = ProviderJson.Child(block, "input"); pendingArguments[id] = input.ValueKind == JsonValueKind.Undefined ? default : input.Clone(); }
                                yield return toolName is "Agent" or "Task"
                                    ? new("status", UiText.T("Помощники анализируют задачу")) : new("step", UiText.T("Выполняю ") + toolName, Tool: toolName, Phase: "running");
                            }
                    if (type == "user" && ProviderJson.Child(ProviderJson.Child(e, "message"), "content") is { ValueKind: JsonValueKind.Array } results)
                        foreach (var resultBlock in results.EnumerateArray())
                            if (ProviderJson.Text(resultBlock, "type") == "tool_result" &&
                                ProviderJson.Text(resultBlock, "tool_use_id") is { } id && pendingTools.Remove(id, out var toolName))
                            {
                                bool failed = ProviderJson.Child(resultBlock, "is_error").ValueKind == JsonValueKind.True;
                                pendingArguments.Remove(id, out var toolArguments);
                                var problem = main && toolName is not ("Agent" or "Task") ? ToolDiagnostics.Describe(toolName,
                                    CadMcp.Core.Wire.Element(new { content = ProviderJson.Child(resultBlock, "content").ValueKind == JsonValueKind.Undefined ? CadMcp.Core.Wire.Element("") : ProviderJson.Child(resultBlock, "content"), isError = failed }), failed, toolArguments) : null;
                                failed |= problem is not null;
                                if (problem is not null) yield return new("problem", problem);
                                yield return toolName is "Agent" or "Task"
                                    ? new("status", UiText.T("Объединяю результаты помощников"))
                                    : new("step", (failed ? UiText.T("Ошибка: ") : UiText.T("Завершено: ")) + toolName, Tool: toolName, Phase: failed ? "failed" : "completed");
                            }
                    if (type == "result")
                    {
                        if (main) yield return new("usage", "", AnswerMetrics.Claude(e));
                        if (ProviderJson.Child(e, "is_error").ValueKind == JsonValueKind.True)
                        {
                            string message = ResultError(e);
                            if (resumed is not null && !initialized && message.Contains("No conversation found", StringComparison.OrdinalIgnoreCase))
                            { attempt.SessionMissing = true; yield break; }
                            message = redactor?.Invoke(message) ?? message;
                            string friendly = options.Authentication is not null &&
                                (message.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase) || message.Contains("/login", StringComparison.OrdinalIgnoreCase) || message.Contains("OAuth token", StringComparison.OrdinalIgnoreCase))
                                ? UiText.T("Проверьте API-ключ Claude и доступ к оплачиваемому API; вход по подписке не заменяет выбранный API-ключ. (") + message + ")"
                                : FriendlyError(message);
                            throw new IOException("Claude Code: " + friendly);
                        }
                        if (!streamed && ProviderJson.Text(e, "result") is { } result) yield return new("text", result);
                        if (textRedactor?.Flush() is { Length: > 0 } remainingText) yield return new("text", remainingText);
                        if (summaryRedactor?.Flush() is { Length: > 0 } remainingSummary) yield return new("reasoning_summary", remainingSummary);
                        var answered = ProviderJson.Child(e, "user_message_uuids") is { ValueKind: JsonValueKind.Array } listed
                            ? listed.EnumerateArray().Select(u => u.ValueKind == JsonValueKind.String ? u.GetString() : null).OfType<string>().ToArray() : null;
                        turns.Result(answered);
                        turnActive = false; lastResult = DateTimeOffset.UtcNow; streamed = false;
                        if (turns.Settled(false) && live.TryClose())
                        { completed=true;yield return new("completed","completed");yield break; }
                        yield return new("response_completed",UiText.T("Продолжаю с учётом дополнения"));
                    }
                }
            }
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0 || !completed) throw new IOException("Claude Code ended without success. " + await stderr + lines.Skipped);
        }
        finally { live.Close(); await ProviderProcess.FinishAsync(p, stderr); ProviderProcess.Forget(reading); }
    }

    /// <summary>The text of a failed result: Claude Code puts it in result, or in errors when the turn never started.</summary>
    internal static string ResultError(JsonElement result)
    {
        if (ProviderJson.Text(result, "result") is { Length: > 0 } text) return text;
        if (ProviderJson.Child(result, "errors") is { ValueKind: JsonValueKind.Array } errors)
        {
            var listed = errors.EnumerateArray().Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() : ProviderJson.Text(error, "message")).OfType<string>().Where(s => s.Length > 0).ToArray();
            if (listed.Length > 0) return string.Join("; ", listed);
        }
        return UiText.T("ход завершился ошибкой (") + (ProviderJson.Text(result, "subtype") ?? UiText.T("без описания")) + ")";
    }

    public static string FriendlyError(string message)
    {
        if (message.Contains("issue with the selected model", StringComparison.OrdinalIgnoreCase))
            return UiText.T("Выбранная модель недоступна для этого аккаунта или версии Claude Code. Обновите список моделей и выберите другую. (") + message + ")";
        if (message.Contains("/login", StringComparison.OrdinalIgnoreCase) || message.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase) || message.Contains("OAuth token", StringComparison.OrdinalIgnoreCase))
            return UiText.T("Нужно войти в Claude Code: нажмите «Войти» в панели. (") + message + ")";
        return message;
    }

    private static string? LimitWarning(JsonElement limit)
    {
        if (ProviderJson.Child(limit, "utilization") is not { ValueKind: JsonValueKind.Number } used) return null;
        string window = ProviderJson.Text(limit, "rateLimitType") switch
        {
            "five_hour" => UiText.T("пятичасового"), "seven_day" => UiText.T("недельного"), "seven_day_opus" => UiText.T("недельного для Opus"), "seven_day_sonnet" => UiText.T("недельного для Sonnet"),
            var other => other is null ? "" : "«" + other + "»"
        };
        return UiText.T("Claude: израсходовано ") + Math.Round(used.GetDouble() * 100) + "% " + window + UiText.T(" лимита подписки");
    }
}

public sealed class CodexProvider(ProviderOptions options) : IChatProvider
{
    public string? SessionId { get; set; }
    internal TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(90);
    internal TimeSpan EventSilenceTimeout { get; set; } = TimeSpan.FromMinutes(5);
    private readonly LiveInput live = new();
    public Task<InputReceipt> SteerAsync(ChatInput input, CancellationToken ct) => live.SendAsync(input with { Attachments = ChatAttachments.Capture(input.Attachments) }, ct);
    public string[] Arguments() => Arguments(null);
    internal string[] Arguments(ICollection<string>? warnings)
    {
        if (options.MaxSubagents is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(options.MaxSubagents));
        return ["-c", "mcp_servers.cad.command=" + JsonSerializer.Serialize(options.McpExecutable),
        "-c", "mcp_servers.cad.args=" + JsonSerializer.Serialize(options.McpArguments ?? Array.Empty<string>()),
        "-c", "mcp_servers.cad.enabled=true",
        "-c", "mcp_servers.cad.env.CAD_MCP_PRIMARY_THREAD_FILE="+JsonSerializer.Serialize(CadSubagentPolicy.PrimaryThreadFile(options)),
        .. options.CadEnvironment.SelectMany(p => new[] {"-c", "mcp_servers.cad.env." + p.Key + "=" + JsonSerializer.Serialize(p.Value)}),
        .. (options.MaxSubagents>0?CadSubagentPolicy.Arguments(options, warnings):Array.Empty<string>()),
        "-c", "sandbox_workspace_write.network_access=true",
        .. ComputerUseConfiguration.Arguments(options.ComputerUseTarget),
        "-c", "agents.enabled=" + (options.MaxSubagents > 0 ? "true" : "false"),
        "-c", "agents.max_concurrent_threads_per_session=" + Math.Max(1, options.MaxSubagents),
        // The user authorized direct CAD edits. `never` disables approval dialogs, but does
        // not approve side-effecting MCP tools. Grant the local CAD server explicitly;
        // The primary may write its selected working directory; review helpers retain read-only profiles.
        "-c", "mcp_servers.cad.default_tools_approval_mode=\"approve\"",
        "-c", "mcp_servers.cad.tools.cad_edit.approval_mode=\"approve\"",
        "-c", "mcp_servers.cad.tools.cad_export.approval_mode=\"approve\"",
        "-c", "mcp_servers.cad.tools.cad_publish.approval_mode=\"approve\"",
        "-c", "mcp_servers.cad.tools.cad_lisp.approval_mode=\"approve\"",
        "-c", "mcp_servers.cad.tools.cad_focus.approval_mode=\"approve\"",
        .. (options.Authentication?.CodexArguments ?? Array.Empty<string>()), "app-server"];
    }
    public async IAsyncEnumerable<ChatEvent> SendAsync(string prompt, [EnumeratorCancellation] CancellationToken ct, IReadOnlyList<ChatAttachment>? attachments = null)
    {
        attachments = ChatAttachments.Capture(attachments ?? Array.Empty<ChatAttachment>());
        using var accessLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var monitorStop = new CancellationTokenSource();
        ct = accessLifetime.Token;
        Task accessMonitor = Task.CompletedTask;
        if (options.ComputerUseTarget is not null && options.ComputerUseAccessStillValid?.Invoke() == false)
            throw new IOException(UiText.T("Разрешение Computer Use отозвано; начните новый ход без доступа к интерфейсу."));
        var warnings = new List<string>();
        var start = ProviderProcess.StartInfo(options, Arguments(warnings));
        options.Authentication?.ConfigureCodex(start);
        using var p = Process.Start(start) ?? throw new IOException("Cannot start Codex");
        using var registration = ct.Register(() => ProviderProcess.Stop(p));
        Func<string, string>? redactor = options.Authentication is { } authentication ? authentication.Redact : null;
        var stderr = ProviderProcess.DrainErrors(p, redactor);
        var lines = new ProviderLines(p.StandardOutput.BaseStream, diagnosticRedactor: redactor);
        var summaryRedactor = options.Authentication?.CreateStreamRedactor();
        foreach (var warning in warnings) yield return new("status", warning);
        var models = new List<JsonElement>();
        string? model = null, effort = null;
        bool computerPolicyReady = false, modelReady = false, authenticationReady = options.Authentication is null, loginRequested = false, threadStarting = false;
        IReadOnlyDictionary<string, string>? deniedAumids = null;
        string? activeTurnId = null;
        var usageTracker = new CodexUsageTracker(SessionId is not null);
        var answer = new CodexAnswerBuffer();
        var startupClock = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.FromSeconds(-1);
        int resumeRetries = 0;
        using var writes = new SemaphoreSlim(1,1);
        async Task Send(object data)
        {
            await writes.WaitAsync(ct);
            try { await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(data).AsMemory(),ct);await p.StandardInput.FlushAsync(ct); }
            finally { writes.Release(); }
        }
        void Activate(string turnId)
        {
            activeTurnId = turnId;
            live.Open((id,input,token)=> Send(new { id,method="turn/steer",@params=new {threadId=SessionId,expectedTurnId=turnId,input=LiveInput.CodexContent(input)} }));
        }
        async Task Resume() => await Send(new { id = 2, method = "thread/resume", @params = new { model, threadId = SessionId, cwd = options.WorkingDirectory, developerInstructions = CadAgent.Instructions, approvalPolicy = "never", sandbox = "workspace-write", config = ComputerUseConfiguration.ThreadOverrides(options.ComputerUseTarget, deniedAumids) } });
        async Task BeginWhenReady()
        {
            if (!computerPolicyReady || !modelReady || !authenticationReady || threadStarting) return;
            threadStarting = true;
            if (SessionId is null)
                await Send(new { id = 2, method = "thread/start", @params = new { model, cwd = options.WorkingDirectory, developerInstructions = CadAgent.Instructions, approvalPolicy = "never", sandbox = "workspace-write", config = ComputerUseConfiguration.ThreadOverrides(options.ComputerUseTarget, deniedAumids) } });
            else await Resume();
        }
        async Task<JsonDocument?> ReadNext()
        {
            bool starting = activeTurnId is null;
            TimeSpan budget = starting ? StartupTimeout - startupClock.Elapsed : EventSilenceTimeout;
            string message = starting ? UiText.T("Codex не начал задачу за отведённое время. Сессия остановлена; автоматического повтора правок нет.") : UiText.T("Codex не передавал события слишком долго. Сессия остановлена; принятые AutoCAD операции нужно проверить, автоматического повтора нет.");
            if (budget <= TimeSpan.Zero) throw new IOException(message);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(budget);
            using var stopSilentProcess = deadline.Token.Register(() => ProviderProcess.Stop(p));
            try
            {
                var document = await lines.ReadAsync(deadline.Token);
                if (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { document?.Dispose(); throw new IOException(message); }
                return document;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException(message); }
            catch (IOException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { throw new IOException(message, error); }
        }
        try
        {
            if (options.ComputerUseTarget is not null && options.ComputerUseAccessStillValid is { } stillValid)
                accessMonitor = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(monitorStop.Token).ConfigureAwait(false))
                            if (!stillValid()) { accessLifetime.Cancel(); break; }
                    }
                    catch (OperationCanceledException) when (monitorStop.IsCancellationRequested) { }
                    catch (Exception) { accessLifetime.Cancel(); }
                });
            await Send(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "cad_mcp", title = "CAD MCP", version = Wire.Version } } });
            while (await ReadNext() is { } doc)
            {
                using (doc)
                {
                    var e = ProviderJson.Redact(doc.RootElement, options.Authentication);
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    // Protocol activity includes messages intentionally hidden from the transcript.
                    // It must still keep the liveness indicator and silence deadline accurate.
                    if (startupClock.Elapsed - lastHeartbeat >= TimeSpan.FromSeconds(1))
                    { lastHeartbeat = startupClock.Elapsed; yield return new("heartbeat", ""); }
                    bool isRequestOrEvent = e.TryGetProperty("method", out var method);
                    int? replyId = ProviderJson.Id(e);
                    if (replyId is >= 100 && !isRequestOrEvent)
                    {
                        if (e.TryGetProperty("error",out var inputError)) live.Resolve(replyId.Value,new("rejected",ErrorMessage(inputError)));
                        else live.Resolve(replyId.Value,new("accepted",UiText.T("Дополнение принято в текущую задачу")));
                        continue;
                    }
                    if (!isRequestOrEvent && e.TryGetProperty("error", out var error))
                    {
                        if (replyId == 5) { yield return new("rate_limits", UiText.T("нет данных")); continue; }
                        string message = ErrorMessage(error); message = redactor?.Invoke(message) ?? message;
                        if (replyId == 2 && SessionId is not null && message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase) && resumeRetries < 3)
                        {
                            resumeRetries++;
                            await Task.Delay(TimeSpan.FromMilliseconds(300 * resumeRetries), ct);
                            await Resume();
                            continue;
                        }
                        throw new IOException("Codex: " + FriendlyError(message));
                    }
                    if (replyId is { } id && !isRequestOrEvent)
                    {
                        var result = ProviderJson.Child(e, "result");
                        if (id == 1)
                        {
                            await Send(new { method = "initialized", @params = new { } });
                            if (options.Authentication is null)
                            {
                                await Send(new { id = 4, method = "model/list", @params = new { limit = 100, includeHidden = false } });
                                await Send(new { id = 5, method = "account/rateLimits/read", @params = new { } });
                            }
                            await Send(new { id = 6, method = "config/read", @params = new { includeLayers = false, cwd = options.WorkingDirectory } });
                        }
                        else if (id == 5) yield return new("rate_limits", "", RateLimits: CodexRateLimits.Parse(result));
                        else if (id == 6)
                        {
                            options.Authentication?.VerifyCodexConfiguration(result);
                            var config = ProviderJson.Child(ProviderJson.Child(result, "config"), "computer_use");
                            if (!ComputerUseConfiguration.Matches(config, options.ComputerUseTarget))
                                throw new IOException(UiText.T("Codex не подтвердил настройки Computer Use; доступ не применяется. Проверьте версию CLI и ограничения организации."));
                            deniedAumids = ComputerUseConfiguration.DeniedAumids(config);
                            if (options.MaxSubagents > 0) _ = CadSubagentPolicy.Arguments(options, deniedAumids: deniedAumids);
                            computerPolicyReady = true;
                            yield return new("computer_use_status", options.ComputerUseTarget is null ? UiText.T("Computer Use: отключён для этого чата") : UiText.T("Computer Use: правило доступа передано Codex для ") + options.ComputerUseTarget.DisplayName);
                            if (options.Authentication is { } apiAuthentication)
                            {
                                loginRequested = true;
                                await Send(apiAuthentication.CodexLoginRequest(7));
                            }
                            await BeginWhenReady();
                        }
                        else if (id == 7 && options.Authentication is { } apiAuthentication)
                        {
                            if (!computerPolicyReady || !loginRequested || authenticationReady) throw new IOException("Codex returned an unexpected API authentication response; no turn was started");
                            apiAuthentication.VerifyCodexLogin(result);
                            authenticationReady = true;
                            await Send(new { id = 4, method = "model/list", @params = new { limit = 100, includeHidden = false } });
                        }
                        else if (id == 4)
                        {
                            if (!authenticationReady) throw new IOException("Codex returned models before confirming API authentication; no turn was started");
                            if (ProviderJson.Child(result, "data") is not { ValueKind: JsonValueKind.Array } data)
                                throw new IOException(UiText.T("Codex вернул каталог моделей в неизвестном формате"));
                            models.AddRange(data.EnumerateArray().Select(m => m.Clone()));
                            if (ProviderJson.Text(result, "nextCursor") is { Length: > 0 } cursor)
                            {
                                await Send(new { id = 4, method = "model/list", @params = new { limit = 100, includeHidden = false, cursor } });
                                continue;
                            }
                            var selection = CodexCatalog.Select(CodexCatalog.Parse(models), options.Model, options.ReasoningEffort);
                            model = selection.Model.Id;
                            effort = selection.Effort;
                            yield return new("model", model!);
                            yield return new("effort", effort!);
                            modelReady = true;
                            await BeginWhenReady();
                        }
                        else if (id == 2)
                        {
                            if (!computerPolicyReady || !modelReady || !authenticationReady || !threadStarting)
                                throw new IOException("Codex returned a thread before the configuration, model and authentication checks completed; no turn was started");
                            SessionId = ProviderJson.Text(ProviderJson.Child(result, "thread"), "id") ?? throw new IOException("Codex did not return a thread id");
                            CadSubagentPolicy.BindPrimary(options,SessionId);
                            yield return new("session", SessionId);
                            var input = new List<object> { new { type = "text", text = ChatAttachments.AddToPrompt(prompt, attachments) } };
                            foreach (var file in attachments.Where(f => f.Kind == AttachmentKind.Image)) input.Add(new { type = "localImage", path = file.Path });
                            await Send(new { id = 3, method = "turn/start", @params = new { threadId = SessionId, model, effort, input } });
                        }
                        else if (id == 3 && ProviderJson.Text(ProviderJson.Child(result, "turn"), "id") is { } startedTurn)
                        { Activate(startedTurn);yield return new("input_ready",UiText.T("Дополнения доступны")); }
                        continue;
                    }
                    if (!isRequestOrEvent) continue;
                    string? name = method.ValueKind == JsonValueKind.String ? method.GetString() : null;
                    var parameters = ProviderJson.Child(e, "params");
                    if (name == "account/rateLimits/updated" && options.Authentication is null) yield return new("rate_limits", "", RateLimits: CodexRateLimits.Parse(parameters));
                    string? eventThread = ProviderJson.Text(parameters, "threadId");
                    bool rootEvent = eventThread is null || eventThread == SessionId;
                    if (name == "thread/tokenUsage/updated" && usageTracker.Observe(parameters, SessionId, activeTurnId) is { } usage)
                        yield return new("usage", "", usage);
                    if (e.TryGetProperty("id", out var serverRequest))
                    {
                        // Approvals are disabled and the panel has no UI for interactive requests. Decline the
                        // request and let Codex continue: the model sees the refusal instead of losing the turn.
                        await Send(new { id = serverRequest.Clone(), error = new { code = -32000, message = "CAD MCP declined " + name + ": interactive requests are disabled in this chat" } });
                        yield return new("problem", UiText.T("Этап: интерактивное действие Codex\nКод: INTERACTIVE_REQUEST_DISABLED\nЗапрос: ") + name + UiText.T("\nВ этом чате интерактивные запросы отключены; Codex получил отказ. Результат CAD-операций требует отдельной проверки."));
                        continue;
                    }
                    if (name == "turn/started" && rootEvent && ProviderJson.Text(ProviderJson.Child(parameters, "turn"), "id") is { } activeTurn)
                    { Activate(activeTurn);yield return new("input_ready",UiText.T("Дополнения доступны")); }
                    if (name == "item/agentMessage/delta" && rootEvent) answer.Delta(parameters);
                    // Codex exposes a summary of reasoning, never the private reasoning text.
                    if (name == "item/reasoning/summaryTextDelta" && rootEvent)
                    {
                        string summary = ProviderJson.Text(parameters, "delta") ?? "";
                        string safe = summaryRedactor?.Push(summary) ?? summary;
                        if (safe.Length > 0) yield return new("reasoning_summary", safe);
                    }
                    var item = ProviderJson.Child(parameters, "item");
                    if (rootEvent && name is "item/started" or "item/completed") answer.Item(item, name == "item/completed");
                    string? itemType = ProviderJson.Text(item, "type");
                    if (rootEvent && name == "item/completed" && itemType == "agentMessage" && ProviderJson.Text(item, "phase") == "commentary" && ProviderJson.Text(item, "text") is { Length: > 0 } commentary)
                        yield return new("progress", commentary.Length > 1200 ? commentary[..1200] + "…" : commentary);
                    if (name == "item/started" && rootEvent)
                    {
                        string? activity = itemType switch { "commandExecution" => UiText.T("Выполняю команду в рабочей папке"), "fileChange" => UiText.T("Обновляю файлы в рабочей папке"), "webSearch" => UiText.T("Ищу материалы в интернете"), "imageView" => UiText.T("Изучаю приложенное изображение"), _ => null };
                        if (activity is not null) yield return new("progress", activity);
                        if (itemType == "mcpToolCall") yield return new("step", UiText.T("Выполняю ") + (ProviderJson.Text(item, "tool") ?? "CAD tool"), Tool: ProviderJson.Text(item, "tool"), Phase: "running");
                        if (itemType == "collabAgentToolCall") yield return new("progress", UiText.T("Помощники проверяют выбранные данные"));
                    }
                    if (name == "item/completed" && itemType == "mcpToolCall")
                    {
                        var problem = ToolDiagnostics.Describe(ProviderJson.Text(item, "tool") ?? "MCP", ProviderJson.Child(item, "result"),
                            ProviderJson.Text(item, "status") == "failed", ProviderJson.Child(item, "arguments"), ProviderJson.Child(item, "error"));
                        if (rootEvent) yield return new("step", (problem is not null ? UiText.T("Ошибка: ") : UiText.T("Завершено: ")) + (ProviderJson.Text(item, "tool") ?? "CAD tool"), Tool: ProviderJson.Text(item, "tool"), Phase: problem is not null ? "failed" : "completed");
                        if (problem is not null) yield return new("problem", (rootEvent ? "" : UiText.T("Проблема у помощника\n")) + problem);
                    }
                    if (name == "item/completed" && rootEvent && itemType == "collabAgentToolCall")
                        yield return new("progress", UiText.T("Проверяю результаты помощников"));
                    if (name == "error")
                    {
                        if (ProviderJson.Child(parameters, "willRetry").ValueKind == JsonValueKind.True) yield return new("status", UiText.T("Codex восстанавливает соединение"));
                        else { string message = ErrorMessage(parameters); throw new IOException("Codex: " + FriendlyError(redactor?.Invoke(message) ?? message)); }
                    }
                    if (name == "turn/completed" && rootEvent)
                    {
                        live.Close();
                        var turn = ProviderJson.Child(parameters, "turn");
                        if (ProviderJson.Text(turn, "status") != "completed") throw new IOException("Codex turn did not complete: " + turn);
                        if (summaryRedactor?.Flush() is { Length: > 0 } remainingSummary) yield return new("reasoning_summary", remainingSummary);
                        string finalAnswer = answer.Finish(turn);
                        yield return new("text", redactor?.Invoke(finalAnswer) ?? finalAnswer);
                        yield return new("completed", "completed"); yield break;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("Codex exited before turn completion. " + await stderr + lines.Skipped);
        }
        finally
        {
            monitorStop.Cancel();
            await accessMonitor;
            live.Close(); await ProviderProcess.FinishAsync(p, stderr);
        }
    }
    public static string FriendlyError(string message)
    {
        if (message.Contains("Selected model is at capacity", StringComparison.OrdinalIgnoreCase))
            return UiText.T("Выбранная модель сейчас перегружена. Выберите другую модель в панели или повторите позже.");
        if (message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase))
            return UiText.T("Этот диалог Codex занят другим процессом. Закройте второе окно этого диалога или начните новый диалог.");
        return message;
    }
    public static string ErrorMessage(JsonElement value)
    {
        for (int i = 0; i < 5; i++)
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("error", out var error)) { value = error; continue; }
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var message)) { value = message; continue; }
            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString() ?? "";
                try { using var parsed = JsonDocument.Parse(text); value = parsed.RootElement.Clone(); continue; }
                catch (JsonException) { return text; }
            }
            break;
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "Codex error" : value.ToString();
    }
}
