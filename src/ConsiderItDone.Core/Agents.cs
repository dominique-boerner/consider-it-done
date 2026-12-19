using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Core;

/// <summary>One call to an agent. Every stage builds one of these; nothing else is shared between agents.</summary>
public sealed record AgentRequest
{
    /// <summary>"analysis", "implementation", "fix", "review" or "report".</summary>
    public required string Name { get; init; }
    public required string Prompt { get; init; }
    public required string WorkingDirectory { get; init; }
    public required string JsonSchema { get; init; }

    /// <summary>
    /// The property of the structured output that holds the result of this call, where the schema
    /// is one for every call of a session; null where the output is the result itself.
    /// </summary>
    public string? ResultProperty { get; init; }

    /// <summary>The session to start or, with <see cref="Resume"/>, to continue.</summary>
    public required string SessionId { get; init; }
    public bool Resume { get; init; }

    /// <summary>The built-in tools the agent has at all; null leaves Claude Code's default.</summary>
    public string[]? Tools { get; init; }
    public string[] AllowedTools { get; init; } = [];
    public string[] DeniedTools { get; init; } = [];
    public string? PermissionMode { get; init; }
    public string[] ExtraDirectories { get; init; } = [];
    public string? Model { get; init; }

    /// <summary>
    /// Who is asked before the agent does what it needs leave for. Null where nobody is: what is
    /// not allowed is refused then.
    /// </summary>
    public Func<ToolCall, CancellationToken, Task<PermissionAnswer>>? Permission { get; init; }

    /// <summary>Called with what the agent says in words, whole, as it says it.</summary>
    public Action<string>? Said { get; init; }

    /// <summary>
    /// What the user writes while the agent works. It is handed over as it comes, and the agent
    /// reads it before its next step. Null for an agent that takes no messages; what is left when
    /// the call ends stays in the mailbox.
    /// </summary>
    public Mailbox? Inbox { get; init; }

    /// <summary>Where the raw stream of the agent is kept.</summary>
    public required string LogPath { get; init; }
}

public sealed record AgentResult(bool Ok, JsonElement? Structured, string Text, double CostUsd, string? Error)
{
    /// <summary>The limit of the plan the call failed over: it is no fault of the run, which waits for it to start anew. Null otherwise.</summary>
    public UsageLimit? Limit { get; init; }
}

public interface IAgentRunner
{
    /// <param name="onActivity">Called with one line whenever the agent does something worth showing.</param>
    Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct);
}

/// <summary>Runs an agent as a headless Claude Code process (<c>claude -p</c>) and reads its event stream.</summary>
/// <param name="usage">
/// Called with what Claude Code reports of the limits of the user's plan, as the agent works; such
/// as <see cref="RunStore.SaveUsage"/>, which keeps it for Meerkat to show.
/// </param>
public sealed class ClaudeCodeRunner(CidConfig config, Action<PlanUsage>? usage = null) : IAgentRunner
{
    private readonly SessionCosts _costs = new();

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
    {
        var info = new ProcessStartInfo(config.ClaudePath)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in Arguments(request)) info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new PipelineException("Could not start Claude Code.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new PipelineException(
                $"Claude Code ('{config.ClaudePath}') was not found. Install it, or set \"claude_path\" in the config.");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var limit = TimeSpan.FromMinutes(config.AgentTimeoutMinutes);
            var working = Stopwatch.StartNew();
            timeout.CancelAfter(limit);
            await using var kill = timeout.Token.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            });

            // The prompt goes in on stdin: no length limit and no quoting to get wrong.
            var asks = request.Permission is not null;
            var open = Streams(request);
            if (open)
            {
                // As a message, and stdin stays open: the answers to what the agent asks, and what
                // the user writes meanwhile, go in there.
                await process.StandardInput.WriteLineAsync(UserMessage(request.Prompt));
                await process.StandardInput.FlushAsync(CancellationToken.None);
            }
            else
            {
                await process.StandardInput.WriteAsync(request.Prompt);
                process.StandardInput.Close();
            }

            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Directory.CreateDirectory(Path.GetDirectoryName(request.LogPath)!);
            await using var log = new StreamWriter(request.LogPath, append: true, new UTF8Encoding(false));

            // Answers and letters both go in on stdin, which closes with the result; one at a time.
            var stdin = new SemaphoreSlim(1, 1);
            var closed = !open;
            using var ended = new CancellationTokenSource();
            var pump = request.Inbox is { } inbox && open
                ? Task.Run(() => PumpAsync(inbox), CancellationToken.None)
                : Task.CompletedTask;

            async Task PumpAsync(Mailbox mailbox)
            {
                while (true)
                {
                    try
                    {
                        await mailbox.Arrival.WaitAsync(ended.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    await stdin.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (closed) return;
                        var letters = mailbox.TakeAll();
                        for (var i = 0; i < letters.Count; i++)
                        {
                            try
                            {
                                var line = UserMessage(Texts.Interjection(letters[i]));
                                await process.StandardInput.WriteLineAsync(line);
                                await process.StandardInput.FlushAsync(CancellationToken.None);
                            }
                            catch (Exception e) when (e is IOException or ObjectDisposedException)
                            {
                                // The agent is gone: what it did not get is for the next one.
                                mailbox.PutBack(letters.Skip(i));
                                closed = true;
                                return;
                            }
                        }
                    }
                    finally
                    {
                        stdin.Release();
                    }
                }
            }

            JsonElement? structured = null;
            var text = "";
            var cost = 0.0;
            var failed = false;
            var sawResult = false;
            var limits = new LimitWatch();

            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                await log.WriteLineAsync(line);
                if (line.Length == 0 || line[0] != '{') continue;

                JsonElement root;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    root = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                limits.Read(root);
                switch (Text(root, "type"))
                {
                    case "assistant" when root.TryGetProperty("message", out var message)
                                          && message.TryGetProperty("content", out var content)
                                          && content.ValueKind == JsonValueKind.Array:
                        foreach (var block in content.EnumerateArray())
                        {
                            if (Text(block, "type") == "tool_use" && Text(block, "name") == "StructuredOutput")
                            {
                                if (block.TryGetProperty("input", out var input)) structured = input.Clone();
                            }
                            else if (Describe(block, request.WorkingDirectory) is { } activity)
                            {
                                onActivity(activity);
                                if (request.Said is { } said && Text(block, "type") == "text" && Text(block, "text") is { } words && words.Trim().Length > 0)
                                    said(Shorten(words.Trim(), 2000));
                            }
                        }

                        break;

                    case "control_request" when asks
                                                && root.TryGetProperty("request", out var asked)
                                                && Text(asked, "subtype") == "can_use_tool":
                        // The time the user takes to answer is not the agent's.
                        working.Stop();
                        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                        var answer = await request.Permission!(Call(asked, request.WorkingDirectory), ct);
                        var left = limit - working.Elapsed;
                        timeout.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1));
                        working.Start();

                        var reply = Reply(Text(root, "request_id") ?? "", asked, answer);
                        await log.WriteLineAsync(reply);
                        await stdin.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (!closed)
                            {
                                await process.StandardInput.WriteLineAsync(reply);
                                await process.StandardInput.FlushAsync(CancellationToken.None);
                            }
                        }
                        catch (IOException)
                        {
                            // The agent is gone; what it leaves on stdout says why.
                        }
                        finally
                        {
                            stdin.Release();
                        }

                        break;

                    // How much of the limits of the plan is used, with the steps of the agent.
                    case "rate_limit_event":
                        PlanUsage.Report(root, usage, DateTimeOffset.Now);
                        break;

                    case "result":
                        sawResult = true;
                        await stdin.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (!closed)
                            {
                                // With stdin open the agent would wait for the next message. A letter it has
                                // not read yet it still answers before it ends, with a result of its own.
                                closed = true;
                                try { process.StandardInput.Close(); } catch (IOException) { }
                            }
                        }
                        finally
                        {
                            stdin.Release();
                        }

                        text = Text(root, "result") ?? "";
                        failed = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("total_cost_usd", out var total) && total.TryGetDouble(out var usd))
                            cost = _costs.OfCall(request.SessionId, usd);
                        if (root.TryGetProperty("structured_output", out var output) && output.ValueKind == JsonValueKind.Object)
                            structured = output.Clone();
                        break;
                }
            }

            await process.WaitForExitAsync(CancellationToken.None);
            ended.Cancel();
            await pump;
            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                return new AgentResult(false, null, text, cost, $"no result after {config.AgentTimeoutMinutes} minutes");

            if (process.ExitCode != 0 || failed || !sawResult)
            {
                var error = (await stderr).Trim();
                if (error.Length == 0) error = text.Length > 0 ? text : $"Claude Code ended with exit code {process.ExitCode}";
                return new AgentResult(false, structured, text, cost, Shorten(error, 600)) { Limit = limits.Limit(true, text.Length > 0 ? text : error) };
            }

            return new AgentResult(true, structured, text, cost, null);
        }
    }

    private IEnumerable<string> Arguments(AgentRequest request)
    {
        // No stage needs a connector. One that connects after the first request changes the tools
        // the agent is told about, and with them everything the cache held of the session so far.
        if (!config.AgentConnectors) yield return "--strict-mcp-config";

        yield return "-p";
        yield return "--output-format";
        yield return "stream-json";
        yield return "--verbose";

        yield return "--permission-prompts";
        if (request.Permission is null)
        {
            // Nobody is there to answer a permission prompt: what is not allowed below is refused.
            yield return "none";
        }
        else
        {
            // What would be a prompt at a terminal comes out on stdout and is answered on stdin.
            yield return "host";
            yield return "--permission-prompt-tool";
            yield return "stdio";
        }

        if (Streams(request))
        {
            yield return "--input-format";
            yield return "stream-json";
        }

        if (request.PermissionMode is not null)
        {
            yield return "--permission-mode";
            yield return request.PermissionMode;
        }

        if (request.Tools is not null)
        {
            yield return "--tools";
            yield return string.Join(',', request.Tools);
        }

        if (request.AllowedTools.Length > 0)
        {
            yield return "--allowedTools";
            foreach (var tool in request.AllowedTools) yield return tool;
        }

        if (request.DeniedTools.Length > 0)
        {
            yield return "--disallowedTools";
            foreach (var tool in request.DeniedTools) yield return tool;
        }

        if (request.ExtraDirectories.Length > 0)
        {
            yield return "--add-dir";
            foreach (var directory in request.ExtraDirectories) yield return directory;
        }

        if (request.Model is not null)
        {
            yield return "--model";
            yield return request.Model;
        }

        yield return request.Resume ? "--resume" : "--session-id";
        yield return request.SessionId;

        yield return "--json-schema";
        yield return Compact(request.JsonSchema);
    }

    /// <summary>Whether stdin stays open while the agent works: for answers to what it asks, or for what the user writes.</summary>
    private static bool Streams(AgentRequest request) => request.Permission is not null || request.Inbox is not null;

    private static string UserMessage(string content) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = content },
    }.ToJsonString();

    /// <summary>What the agent asks leave for, in words for the user.</summary>
    private static ToolCall Call(JsonElement asked, string workingDirectory)
    {
        var tool = Text(asked, "tool_name") ?? "tool";
        if (!asked.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return new ToolCall(tool, Text(asked, "description") ?? "", "");

        if (Text(input, "file_path") is { } file)
        {
            // A file outside the worktree is named in full: where it lies is what the question is about.
            var relative = Path.GetRelativePath(workingDirectory, file);
            var subject = relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? file : relative.Replace('\\', '/');
            var detail = Text(input, "new_string") is { } after
                ? Lines("- ", Text(input, "old_string") ?? "") + "\n" + Lines("+ ", after)
                : Text(input, "content") ?? "";
            return new ToolCall(tool, subject, Shorten(detail, 2000));
        }

        var command = Text(input, "command");
        var what = Text(input, "description") ?? command ?? Text(input, "pattern") ?? Text(input, "url") ?? Text(asked, "description") ?? "";
        return new ToolCall(tool, Shorten(what.ReplaceLineEndings(" "), 160), Shorten(command ?? input.GetRawText(), 2000));

        static string Lines(string prefix, string text) =>
            string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(line => prefix + line));
    }

    /// <summary>The answer to a question of the agent, as Claude Code reads it on stdin.</summary>
    private static string Reply(string id, JsonElement asked, PermissionAnswer answer)
    {
        JsonObject response;
        if (answer.Allowed)
        {
            response = new JsonObject { ["behavior"] = "allow" };
            if (asked.TryGetProperty("input", out var input)) response["updatedInput"] = JsonNode.Parse(input.GetRawText());
        }
        else
        {
            var reason = answer.Reason.Trim();
            response = new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = "The user was asked and did not allow this."
                              + (reason.Length > 0 ? $" They say: {reason}" : "")
                              + " Do not try to get the same done another way. Go on without it, and say in your result what you could not do.",
            };
        }

        return new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = response },
        }.ToJsonString();
    }

    private static string Compact(string json)
    {
        using var document = JsonDocument.Parse(json);
        return JsonSerializer.Serialize(document.RootElement);
    }

    /// <summary>Turns a block of an assistant message into one line for the user, or null when it is not worth one.</summary>
    private static string? Describe(JsonElement block, string workingDirectory)
    {
        switch (Text(block, "type"))
        {
            case "text":
                var first = (Text(block, "text") ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                // What the agent says is the heading of what it does next: it gets room for a sentence or two.
                return string.IsNullOrEmpty(first) ? null : Shorten(first, 220);

            case "tool_use":
                var name = Text(block, "name") ?? "tool";
                if (!block.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) return name;
                // A command says less than its description: it tends to start with a long "cd".
                var subject = Text(input, "file_path") is { } path ? Relative(path, workingDirectory)
                    : Text(input, "description") ?? Text(input, "command") ?? Text(input, "pattern") ?? "";
                return Shorten($"{name} {subject.ReplaceLineEndings(" ")}".TrimEnd(), 110);

            default:
                return null;
        }
    }

    private static string Relative(string path, string workingDirectory)
    {
        try
        {
            var relative = Path.GetRelativePath(workingDirectory, path);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                ? Path.GetFileName(path)
                : relative.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Shorten(string value, int length) => value.Length <= length ? value : value[..(length - 1)] + "…";
}

/// <summary>
/// What a call cost, from what Claude Code reports. For a session that is taken up again it reports
/// the cost of the whole session so far, so adding up what the calls report counts the earlier ones twice.
/// </summary>
public sealed class SessionCosts
{
    private readonly Dictionary<string, double> _reported = [];

    /// <param name="total">What the call reported as its total cost.</param>
    /// <returns>The part of it that this call added.</returns>
    public double OfCall(string? session, double total)
    {
        if (string.IsNullOrEmpty(session)) return total;
        lock (_reported)
        {
            var before = _reported.GetValueOrDefault(session);
            _reported[session] = total;

            // Less than before is no sum that went on: then the number is that of the call alone.
            return total >= before ? total - before : total;
        }
    }
}
