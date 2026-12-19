using System.Diagnostics;
using System.Text;

namespace ConsiderItDone.Core;

public sealed record ProcResult(int Code, string Out, string Err);

public static class Proc
{
    /// <param name="input">What the process reads; nothing where none is given.</param>
    public static async Task<ProcResult> RunAsync(string file, IEnumerable<string> args, string cwd, CancellationToken ct, string? input = null)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new PipelineException($"Could not start {file}.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new PipelineException($"'{file}' was not found. Is it installed and on the PATH?");
        }

        using (process)
        {
            if (input is not null) await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }

            return new ProcResult(process.ExitCode, await stdout, await stderr);
        }
    }
}

public sealed class Git(string directory)
{
    public async Task<string> RunAsync(CancellationToken ct, params string[] args)
    {
        var result = await Proc.RunAsync("git", ["-c", "core.quotepath=off", .. args], directory, ct);
        if (result.Code != 0)
        {
            var reason = result.Err.Trim().Length > 0 ? result.Err.Trim() : result.Out.Trim();
            throw new PipelineException($"git {string.Join(' ', args)} failed: {reason}");
        }

        return result.Out;
    }

    /// <summary>The trimmed output of a command that reads what it works on, such as mktree.</summary>
    public async Task<string> LineWithInputAsync(string input, CancellationToken ct, params string[] args)
    {
        var result = await Proc.RunAsync("git", ["-c", "core.quotepath=off", .. args], directory, ct, input);
        if (result.Code != 0) throw new PipelineException($"git {string.Join(' ', args)} failed: {result.Err.Trim()}");
        return result.Out.Trim();
    }

    /// <summary>The trimmed output, or null where git refused: for questions that may have no answer.</summary>
    public async Task<string?> TryLineAsync(CancellationToken ct, params string[] args)
    {
        var result = await Proc.RunAsync("git", ["-c", "core.quotepath=off", .. args], directory, ct);
        return result.Code == 0 ? result.Out.Trim() : null;
    }

    /// <summary>What git said and how it ended, without throwing: for steps that may stop, such as a merge with conflicts.</summary>
    public Task<ProcResult> TryRunAsync(CancellationToken ct, params string[] args) =>
        Proc.RunAsync("git", ["-c", "core.quotepath=off", .. args], directory, ct);

    public async Task<string> LineAsync(CancellationToken ct, params string[] args) => (await RunAsync(ct, args)).Trim();

    private string? _emptyTree;

    /// <summary>
    /// The name of the empty tree, which depends on the hash the repository uses: git is asked once, as the
    /// figures of growth begin from it in every round of the review. Null where git cannot say.
    /// </summary>
    public async Task<string?> EmptyTreeAsync(CancellationToken ct) =>
        _emptyTree ??= await TryLineAsync(ct, "hash-object", "-t", "tree", "--stdin") is { Length: > 0 } name ? name : null;

    public async Task<bool> IsDirtyAsync(CancellationToken ct) => (await LineAsync(ct, "status", "--porcelain")).Length > 0;

    /// <summary>Commits everything in the working tree. Returns false when there was nothing to commit.</summary>
    public async Task<bool> CommitAllAsync(string message, CancellationToken ct)
    {
        if (!await IsDirtyAsync(ct)) return false;
        await RunAsync(ct, "add", "-A");

        // What status calls changed can be the same once it is added, as a file written anew with
        // other line endings is where git converts them.
        if ((await TryRunAsync(ct, "diff", "--cached", "--quiet")).Code == 0) return false;
        await RunAsync(ct, "commit", "-m", message);
        return true;
    }
}
