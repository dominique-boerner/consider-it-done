namespace ConsiderItDone.Core;

/// <summary>Where the <c>cid</c> of a terminal comes from.</summary>
public enum TerminalLink
{
    /// <summary>There is nothing in the bin folder: <c>cid</c> is not set up for a terminal.</summary>
    None,

    /// <summary>The bin folder starts the copy that was asked about.</summary>
    Here,

    /// <summary>The bin folder holds a program of its own, or starts another copy, which may be of another version.</summary>
    Elsewhere,
}

/// <summary>
/// <c>cid</c> in a terminal. <c>~/.consider-it-done/bin</c> is the folder on the PATH. It holds
/// either the program itself, as <c>install.ps1</c> puts it there, or starters for a copy that
/// lies elsewhere: the one the Meerkat plugin brings, so that both are one installation.
/// </summary>
public static class Terminal
{
    private const string Program = "consider-it-done";

    public static string BinDirectory(RunStore store) => Path.Combine(store.Home, "bin");

    /// <summary>The program in a folder, under the name it has on this system.</summary>
    public static string ProgramIn(string directory) =>
        Path.Combine(directory, OperatingSystem.IsWindows() ? Program + ".exe" : Program);

    /// <summary>
    /// What starts the cid of a folder: the program itself, or, where the folder holds the build
    /// for every system that a release of the plugin brings, <c>dotnet</c> with its library.
    /// Null if the folder holds no cid.
    /// </summary>
    public static string? CommandIn(string directory)
    {
        var program = ProgramIn(directory);
        if (File.Exists(program)) return $"\"{program}\"";
        var library = Path.Combine(directory, Program + ".dll");
        return File.Exists(library) ? $"dotnet \"{library}\"" : null;
    }

    public static TerminalLink State(RunStore store, string cliDirectory)
    {
        var bin = BinDirectory(store);
        var starter = Starter(bin, "cid");
        // A program of its own there is known by its library: where a program has no ending, it
        // and a starter have the same name.
        if (File.Exists(Path.Combine(bin, Program + ".dll"))) return TerminalLink.Elsewhere;
        if (!File.Exists(starter)) return TerminalLink.None;
        try
        {
            return CommandIn(Path.GetFullPath(cliDirectory)) is { } command && File.ReadAllText(starter).Contains(command, StringComparison.OrdinalIgnoreCase)
                ? TerminalLink.Here
                : TerminalLink.Elsewhere;
        }
        catch (IOException)
        {
            return TerminalLink.Elsewhere;
        }
    }

    /// <summary>Whether a terminal finds what the bin folder holds.</summary>
    public static bool IsOnPath(RunStore store)
    {
        var bin = Path.TrimEndingDirectorySeparator(BinDirectory(store));
        var paths = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (OperatingSystem.IsWindows())
            paths += Path.PathSeparator + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "");
        return paths
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(path => string.Equals(Path.TrimEndingDirectorySeparator(path), bin, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Makes <c>cid</c> and <c>consider-it-done</c> in a terminal start the program in
    /// <paramref name="cliDirectory"/>. What the bin folder held before goes: a program of its own
    /// there would be found first and would stay at its version.
    /// </summary>
    /// <param name="addToPath">On Windows, put the bin folder on the PATH of the user if it is not there.</param>
    public static void Link(RunStore store, string cliDirectory, bool addToPath = true)
    {
        var command = CommandIn(Path.GetFullPath(cliDirectory))
            ?? throw new PipelineException($"There is no cid in {cliDirectory}.");

        var bin = BinDirectory(store);
        if (string.Equals(Path.GetFullPath(cliDirectory).TrimEnd('\\', '/'), Path.GetFullPath(bin).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new PipelineException("This cid is the one in the bin folder itself; there is nothing to point it to.");

        Directory.CreateDirectory(bin);
        try
        {
            foreach (var file in Directory.EnumerateFiles(bin)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PipelineException($"The cid in {bin} is in use. Let its run finish, then try again.");
        }

        foreach (var name in new[] { "cid", Program })
        {
            var starter = Starter(bin, name);
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(starter, $"@{command} %*\r\n");
            }
            else
            {
                File.WriteAllText(starter, $"#!/bin/sh\nexec {command} \"$@\"\n");
                File.SetUnixFileMode(starter, File.GetUnixFileMode(starter) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }

        if (addToPath && OperatingSystem.IsWindows() && !IsOnPath(store))
        {
            var user = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
            Environment.SetEnvironmentVariable("Path", user.TrimEnd(';') + ";" + bin, EnvironmentVariableTarget.User);
        }
    }

    private static string Starter(string bin, string name) => Path.Combine(bin, OperatingSystem.IsWindows() ? name + ".cmd" : name);
}
