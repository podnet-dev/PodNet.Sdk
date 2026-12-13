using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

sealed class Options
{
    readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    public Options(string[] args, params string[] names)
    {
        for (int i = 0; i < args.Length; i += 2)
        {
            var key = args[i];
            if (!names.Contains(key) || i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(key, args[i + 1]))
                throw new InvalidOperationException($"Invalid or repeated option: {key}");
        }
    }

    public string? this[string key] => values.GetValueOrDefault(key);
    public string Require(string key) => this[key] ?? throw new InvalidOperationException($"Missing required option: {key}");
}

static class Files
{
    static readonly HashSet<string> Excluded = new([".git", ".nuget", ".vs", "artifacts", "bin", "obj", "TestResults", "node_modules"], StringComparer.OrdinalIgnoreCase);
    public static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    public static bool Inside(string root, string path) => Relative(root, path) is var rel && rel != ".." && !rel.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(rel);
    public static string Folder(string path) => Directory.CreateDirectory(path).FullName;
    public static IEnumerable<string> Find(string root, string extension, bool recurse = true) =>
        Directory.EnumerateFiles(root, "*", recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(p => Path.GetExtension(p).Equals(extension, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal);

    public static void CopyTree(string from, string to)
    {
        if (File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Linked input unsupported: {from}");
        Folder(to);
        foreach (var item in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            if (Excluded.Contains(item.Name)) continue;
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Linked input unsupported: {item.FullName}");
            var dest = Path.Combine(to, item.Name);
            if (item is DirectoryInfo) CopyTree(item.FullName, dest);
            else File.Copy(item.FullName, dest);
        }
    }

    public static JsonObject ParseObject(string text) => JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
    public static JsonObject ReadObject(string path) => ParseObject(File.ReadAllText(path));
}

sealed class Workspace : IDisposable
{
    readonly Dictionary<string, string> environment;
    readonly string? sdkVersion;
    public string Root { get; }
    public string Hive => Path.Combine(Root, "hive");

    public Workspace(string prefix, string? sdkVersion = null, string? assessedRepo = null)
    {
        this.sdkVersion = sdkVersion;
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (assessedRepo != null && Files.Inside(assessedRepo, temp))
            throw new InvalidOperationException("Temporary storage must be outside assessed repository");
        Root = Directory.CreateTempSubdirectory(prefix).FullName;
        environment = new()
        {
            ["DOTNET_CLI_HOME"] = Path.Combine(Root, "home"),
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["NUGET_PACKAGES"] = Path.Combine(Root, "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(Root, "http"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(Root, "plugins"),
            ["NUGET_SCRATCH"] = Path.Combine(Root, "scratch"),
            ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true", ["MSBUILDDISABLENODEREUSE"] = "1"
        };
    }

    public void ConfigureFeed(string? feed)
    {
        var sources = new XElement("packageSources", new XElement("clear"));
        var config = new XElement("configuration", sources);
        if (feed != null)
        {
            feed = Path.GetFullPath(feed);
            if (!Directory.Exists(feed)) throw new InvalidOperationException("Expected local SDK feed directory");
            sources.Add(new XElement("add", new XAttribute("key", "candidate"), new XAttribute("value", feed)));
            static XElement Source(string key, string pattern) => new("packageSource", new XAttribute("key", key), new XElement("package", new XAttribute("pattern", pattern)));
            config.Add(new XElement("packageSourceMapping", new XElement("clear"), Source("candidate", "PodNet.Sdk"), Source("nuget.org", "*")));
        }
        sources.Add(new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json")));
        config.Save(Path.Combine(Root, "NuGet.Config"));
    }

    public (int ExitCode, string Output, string Error) Run(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var (key, value) in environment) info.Environment[key] = value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch dotnet");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).WaitAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
            throw new InvalidOperationException($"dotnet {args[0]} timed out");
        }
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    public string Dotnet(string cwd, params string[] args)
    {
        var (code, output, error) = Run(cwd, args);
        if (code != 0) throw new InvalidOperationException($"dotnet {args[0]} failed ({code}): {(error + output).Trim()}");
        return output;
    }

    public (string Path, string Hash) SnapshotPackage(string path)
    {
        path = Path.GetFullPath(path);
        if (!Path.GetExtension(path).Equals(".nupkg", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Expected a local template nupkg");
        var copy = Path.Combine(Files.Folder(Path.Combine(Root, "input")), Path.GetFileName(path));
        File.Copy(path, copy);
        using var stream = File.OpenRead(copy);
        return (copy, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }

    public static JsonObject ReadManifest(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        List<JsonObject> matches = [];
        const string manifestPath = ".template.config/template.json";
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.Equals(manifestPath, StringComparison.OrdinalIgnoreCase) &&
                !entry.FullName.EndsWith("/" + manifestPath, StringComparison.OrdinalIgnoreCase)) continue;
            using var reader = new StreamReader(entry.Open());
            var manifest = Files.ParseObject(reader.ReadToEnd());
            IEnumerable<JsonNode?> names = manifest["shortName"] is JsonArray array ? array : new[] { manifest["shortName"] };
            if (names.Any(n => string.Equals(n?.GetValue<string>(), "pod-nuget-repo", StringComparison.OrdinalIgnoreCase))) matches.Add(manifest);
        }
        if (matches.Count != 1) throw new InvalidOperationException("Expected exactly one pod-nuget-repo manifest in the supplied package");
        var result = matches[0];
        foreach (var (key, message) in new[] { ("postActions", "Template post-actions are unsupported"), ("additionalConfigFiles", "Split template configuration is unsupported") })
            if (result[key] is not null and not JsonArray { Count: 0 }) throw new InvalidOperationException(message);
        var symbols = result["symbols"]?.AsObject() ?? new JsonObject();
        foreach (var (key, _) in symbols)
            if (Required(symbols, key) && key is not ("description" or "packageTags" or "targetFramework" or "sdkVersion"))
                throw new InvalidOperationException($"Unsupported required template input: {key}");
        return symbols;
    }

    public static bool Required(JsonObject symbols, string key) => symbols[key]?["isRequired"]?.GetValue<bool>() == true;

    public void Install(string package) => Dotnet(Root, "new", "install", package, "--debug:custom-hive", Hive);

    public string Generate(string name, string? framework, string? description, string? tags)
    {
        var output = Files.Folder(Path.Combine(Root, Guid.NewGuid().ToString("N")));
        List<string> args = ["new", "pod-nuget-repo", "--debug:custom-hive", Hive, "--no-update-check", "-n", name, "-o", output];
        foreach (var (key, value) in new[] { ("targetFramework", framework), ("sdkVersion", sdkVersion), ("description", description), ("packageTags", tags) })
            if (!string.IsNullOrEmpty(value)) args.AddRange(["--" + key, value]);
        Dotnet(Root, [.. args]);
        var globals = Directory.GetFiles(output, "global.json", SearchOption.AllDirectories);
        if (globals.Length != 1) throw new InvalidOperationException("Expected one generated global.json");
        return Path.GetDirectoryName(globals[0])!;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (Exception ex) { throw new IOException($"Temporary cleanup failed: {Root}", ex); }
    }
}