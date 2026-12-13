using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>One call to an agent. Every stage builds one of these; nothing else is shared between agents.</summary>
public sealed record AgentRequest
{
    /// <summary>"analysis", "implementation", "fix", "review" or "report".</summary>
    public required string Name { get; init; }
    public required string Prompt { get; init; }
    public required string WorkingDirectory { get; init; }
    public required string JsonSchema { get; init; }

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

    /// <summary>Where the raw stream of the agent is kept.</summary>
    public required string LogPath { get; init; }
}

public sealed record AgentResult(bool Ok, JsonElement? Structured, string Text, double CostUsd, string? Error);

public interface IAgentRunner
{
    /// <param name="onActivity">Called with one line whenever the agent does something worth showing.</param>
    Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct);
}

/// <summary>Runs an agent as a headless Claude Code process (<c>claude -p</c>) and reads its event stream.</summary>
public sealed class ClaudeCodeRunner(CidConfig config) : IAgentRunner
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
            timeout.CancelAfter(TimeSpan.FromMinutes(config.AgentTimeoutMinutes));
            await using var kill = timeout.Token.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            });

            // The prompt goes in on stdin: no length limit and no quoting to get wrong.
            await process.StandardInput.WriteAsync(request.Prompt);
            process.StandardInput.Close();

            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Directory.CreateDirectory(Path.GetDirectoryName(request.LogPath)!);
            await using var log = new StreamWriter(request.LogPath, append: true, new UTF8Encoding(false));

            JsonElement? structured = null;
            var text = "";
            var cost = 0.0;
            var failed = false;
            var sawResult = false;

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
                            }
                        }

                        break;

                    case "result":
                        sawResult = true;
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
            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                return new AgentResult(false, null, text, cost, $"no result after {config.AgentTimeoutMinutes} minutes");

            if (process.ExitCode != 0 || failed || !sawResult)
            {
                var error = (await stderr).Trim();
                if (error.Length == 0) error = text.Length > 0 ? text : $"Claude Code ended with exit code {process.ExitCode}";
                return new AgentResult(false, structured, text, cost, Shorten(error, 600));
            }

            return new AgentResult(true, structured, text, cost, null);
        }
    }

    private static IEnumerable<string> Arguments(AgentRequest request)
    {
        yield return "-p";
        yield return "--output-format";
        yield return "stream-json";
        yield return "--verbose";

        // Nobody is there to answer a permission prompt: what is not allowed below is refused.
        yield return "--permission-prompts";
        yield return "none";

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
                return string.IsNullOrEmpty(first) ? null : Shorten(first, 110);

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
