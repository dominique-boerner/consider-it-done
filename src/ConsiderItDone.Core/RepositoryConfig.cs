using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Core;

/// <summary>
/// What a repository sets for the runs in it: the <c>.cid.json</c> in its root, which wins over the
/// user's own file. A surface changes single values in it and leaves the rest of the file alone.
/// </summary>
public static class RepositoryConfig
{
    public static string PathOf(string repository) => Path.Combine(repository, ".cid.json");

    /// <summary>The file as it is; empty where there is none.</summary>
    /// <exception cref="PipelineException">The file is there and is no JSON object.</exception>
    public static JsonObject Read(string repository)
    {
        var path = PathOf(repository);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException e)
        {
            throw new PipelineException($"{path} is not valid JSON: {e.Message}");
        }
    }

    /// <summary>The value of a key that holds text, or null where the file does not set it.</summary>
    public static string? Text(JsonObject file, string key) =>
        file[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// Sets the keys given and removes those given as null; every other key stays. A file that
    /// holds nothing afterwards is removed, so that a setting put back leaves no trace behind.
    /// </summary>
    public static void Set(string repository, params (string Key, JsonNode? Value)[] values)
    {
        var file = Read(repository);
        foreach (var (key, value) in values)
        {
            if (value is null) file.Remove(key);
            else file[key] = value.DeepClone();
        }

        var path = PathOf(repository);
        if (file.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        File.WriteAllText(path, file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }
}

/// <summary>The commands that run one test, for the kinds of repository cid knows by sight.</summary>
public sealed record MutationPreset(string Name, string Build, string Test)
{
    private static string Gradle => OperatingSystem.IsWindows() ? "gradlew.bat" : "./gradlew";

    public static IReadOnlyList<MutationPreset> All { get; } =
    [
        new(".NET",
            "dotnet build {module} -v q -nologo",
            "dotnet test {module} --no-build --nologo --filter FullyQualifiedName~{test} -- RunConfiguration.TreatNoTestsAsError=true"),
        new("Gradle", $"{Gradle} -p {{module}} testClasses -q", $"{Gradle} -p {{module}} test --tests {{test}}"),
        new("Node", "", "node --test {file}"),
    ];

    /// <summary>The preset that fits what lies in the root of the repository, or null.</summary>
    public static MutationPreset? For(string repository)
    {
        bool Has(params string[] patterns) =>
            Directory.Exists(repository) && patterns.Any(pattern => Directory.EnumerateFiles(repository, pattern).Any());

        if (Has("*.sln", "*.slnx", "*.csproj", "*.fsproj", "Directory.Build.props")) return All[0];
        if (Has("build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts")) return All[1];
        return Has("package.json") ? All[2] : null;
    }
}
