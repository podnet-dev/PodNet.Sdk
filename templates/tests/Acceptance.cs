#:property TargetFramework=net11.0

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

const string usage = "Usage: dotnet run --file templates/tests/Acceptance.cs -- [--package <template.nupkg>] [--sdk-version <exact-version>] [--sdk-feed <directory>] [--output-feed <directory>]";
const string toolId = "DotNet.ReproducibleBuilds";
const string toolVersion = "2.0.5";
const string defaultSdkVersion = "0.1.0-preview.2";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--") ||
        args[i] is not ("--package" or "--sdk-version" or "--sdk-feed" or "--output-feed") || !options.TryAdd(args[i], args[i + 1]))
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
}

var sdkVersion = options.GetValueOrDefault("--sdk-version", defaultSdkVersion);
if (!Regex.IsMatch(sdkVersion, @"\A(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z"))
{
    Console.Error.WriteLine("--sdk-version must be an exact normalized NuGet version (for example, 1.2.3-preview.1).");
    return 2;
}

var temp = Directory.CreateTempSubdirectory("podnet-template-gate-").FullName;
var packages = Path.Combine(temp, "packages");
var environment = new Dictionary<string, string>
{
    ["DOTNET_CLI_HOME"] = Path.Combine(temp, "home"), ["NUGET_PACKAGES"] = packages,
    ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(temp, "http-cache"), ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
    ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1",
};

try
{
    var sdkFeed = options.TryGetValue("--sdk-feed", out var sdkFeedArg) ? Path.GetFullPath(sdkFeedArg) : null;
    string? candidate = null;
    if (sdkFeed is not null)
    {
        candidate = Path.Combine(sdkFeed, $"PodNet.Sdk.{sdkVersion}.nupkg");
        Require(File.Exists(candidate), $"SDK candidate not found: {candidate}");
    }

    var package = options.TryGetValue("--package", out var packageArg) ? Path.GetFullPath(packageArg) : PackFromSource();
    Require(File.Exists(package), $"Template package missing: {package}");
    using (var archive = ZipFile.OpenRead(package))
    {
        var names = archive.Entries.Select(e => e.FullName).ToArray();
        Require(!names.Any(n => Matches(n, "UNRELATED-LEFTOVER")), "Build/editor debris in package");
        Require(names.Count(n => Matches(n, @"\.template\.config/template\.json$")) == 1, "Template metadata missing");
        Require(names.Count(n => Matches(n, @"/\.github/workflows/cd-nuget\.yml$")) == 1, "Hidden workflow missing");
    }

    var hive = Path.Combine(temp, "hive");
    Run(temp, "new", "install", package, "--debug:custom-hive", hive);
    const string description = "Research & development <safe> \"quoted\"";
    const string tags = "alpha & beta <tools>";
    foreach (var (framework, name) in new[] { ("net11.0", "Gate.Modern"), ("netstandard2.0", "Gate.Standard") })
    {
        var output = Path.Combine(temp, name);
        Run(temp, "new", "pod-nuget-repo", "--debug:custom-hive", hive, "--name", name, "--output", output,
            "--description", description, "--packageTags", tags, "--targetFramework", framework);
        // The template source contains a repository directory; don't assume the CLI's output layout.
        var solutions = Directory.GetFiles(output, "*.slnx", SearchOption.AllDirectories);
        Require(solutions.Length == 1, "Expected one generated solution");
        var solution = solutions[0];
        var root = Path.GetDirectoryName(solution)!;
        using var global = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var pin = global.RootElement.GetProperty("msbuild-sdks").GetProperty("PodNet.Sdk").GetString();
        Require(pin == sdkVersion, $"Generated SDK pin mismatch: expected '{sdkVersion}', found '{pin}'.");

        var libraries = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories);
        var tests = Directory.GetFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories);
        Require(libraries.Length == 1 && tests.Length == 1, "Expected one library and one source test project");
        var library = libraries[0];
        var test = tests[0];
        var testDir = Path.GetDirectoryName(test)!;
        var libraryText = File.ReadAllText(library);
        var project = XDocument.Parse(libraryText);
        var testXml = XDocument.Load(test);
        foreach (var entry in XDocument.Load(solution).Descendants("Project"))
        {
            var path = entry.Attribute("Path")!.Value;
            Require(File.Exists(ProjectPath(root, path)), $"Broken solution path: {path}");
        }
        var reference = testXml.Descendants("ProjectReference").Single().Attribute("Include")!.Value;
        Require(ProjectPath(testDir, reference).Equals(library, PathComparison()), "Broken project reference");
        Require(Property(project, "Description") == description, "Description XML roundtrip failed");
        Require(Property(project, "PackageTags") == tags, "Tags XML roundtrip failed");
        Require(Property(project, "TargetFramework") == framework, "Library framework mismatch");
        Require(Property(testXml, "TargetFramework") == "net11.0", "Test framework mismatch");
        Require(libraryText.Contains("&amp;") && libraryText.Contains("&lt;"), "XML values were not encoded");
        Require(File.ReadAllText(Path.Combine(root, "README.md")).Contains(description), "README raw description missing");
        var year = DateTime.UtcNow.Year;
        Require(File.ReadAllText(Path.Combine(root, "Directory.Build.props")).Contains($"<PodNetCopyrightYear>{year}</PodNetCopyrightYear>"), "Copyright year missing");
        Require(File.ReadAllText(Path.Combine(root, "LICENSE")).Contains($"Copyright (c) {year}"), "License year missing");
        var allFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Require(!allFiles.Any(f => Matches(Path.GetFileName(f), @"UNRELATED-LEFTOVER|\.tmpl$|\.sln$")), "Unexpected generated file");
        Require(!allFiles.Any(f => Matches(Path.GetRelativePath(root, f), @"ProjectTemplate|\$CopyrightYear\$")), "Unreplaced path");
        foreach (var file in allFiles.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".slnx" or ".csproj" or ".json" or ".props" or ".targets" or ".md" or ".yml"))
            Require(!Matches(File.ReadAllText(file), @"3ED2BD42-60E2-4576-90EF-B70F1FADCEC1|AB59FA90-615E-4BEC-8986-B8087EE570CF|\$PodNetPackage(?:Description|Tags)(?:Xml)?\$"), $"Unreplaced template token in {file}");

        var sources = new XElement("packageSources", new XElement("clear"), Source("nuget.org", "https://api.nuget.org/v3/index.json"));
        var mapping = new XElement("packageSourceMapping", new XElement("clear"), Mapping("nuget.org", "*"));
        if (sdkFeed is not null)
        {
            sources.Add(Source("candidate", sdkFeed));
            mapping.Add(Mapping("candidate", "PodNet.Sdk"));
        }
        new XElement("configuration", sources, mapping, new XElement("fallbackPackageFolders", new XElement("clear")))
            .Save(Path.Combine(root, "NuGet.Config"));

        var testFile = Path.Combine(testDir, "AcceptanceTests.cs");
        const string failingTest = """
            using Microsoft.VisualStudio.TestTools.UnitTesting;
            [TestClass]
            public class AcceptanceTests
            {
                [TestMethod] public void Gate() => Assert.IsTrue(false, "deliberate acceptance failure");
            }
            """;
        File.WriteAllText(testFile, failingTest);
        Run(root, "build", solution);
        var cacheVersion = sdkVersion.ToLowerInvariant();
        var resolvedSdk = Path.Combine(packages, "podnet.sdk", cacheVersion, $"podnet.sdk.{cacheVersion}.nupkg");
        Require(File.Exists(resolvedSdk), $"Exact SDK {sdkVersion} was not restored into the isolated cache.");
        if (candidate is not null)
            Require(Hash(resolvedSdk) == Hash(candidate), "Resolved SDK differs from the provided candidate.");
        CheckRestore(root, library, framework);
        CheckRestore(root, test, "net11.0");
        var (code, stdout, stderr) = Dotnet(root, true, ["test", "--project", test]);
        Console.Write(stdout);
        Console.Error.Write(stderr);
        Require(code != 0 && (stdout + stderr).Contains("deliberate acceptance failure", StringComparison.OrdinalIgnoreCase), "Expected assertion failure was not observed");
        File.WriteAllText(testFile, failingTest.Replace("Assert.IsTrue(false", "Assert.IsTrue(true"));
        Run(root, "test", "--project", test);

        var generatedFeed = Path.Combine(temp, $"{name}-pack");
        Run(root, "pack", library, "-c", "Release", "-o", generatedFeed, "-p:Version=1.2.3");
        var generated = Directory.GetFiles(generatedFeed, "*.nupkg").Where(f => !f.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase)).ToArray();
        var symbols = Directory.GetFiles(generatedFeed, "*.snupkg");
        Require(generated.Length == 1 && Path.GetFileName(generated[0]) == $"PodNet.{name}.1.2.3.nupkg", "Unexpected generated package ID");
        Require(symbols.Length == 1 && Path.GetFileName(symbols[0]) == $"PodNet.{name}.1.2.3.snupkg", "Missing or unexpected symbol package");
        using (var archive = ZipFile.OpenRead(symbols[0]))
            Require(archive.GetEntry($"lib/{framework}/PodNet.{name}.pdb") is not null, "Generated symbol package is missing the library PDB");
        using (var archive = ZipFile.OpenRead(generated[0]))
        using (var nuspec = archive.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open())
        {
            var metadata = XDocument.Load(nuspec).Descendants().Single(e => e.Name.LocalName == "metadata");
            Require((string?)metadata.Element(metadata.Name.Namespace + "id") == $"PodNet.{name}", "Package ID mismatch");
            Require((string?)metadata.Element(metadata.Name.Namespace + "description") == description, "Package description mismatch");
            Require((string?)metadata.Element(metadata.Name.Namespace + "tags") == tags, "Package tags mismatch");
            Require(!metadata.Descendants().Where(e => e.Name.LocalName == "dependency").Any(e =>
                string.Equals((string?)e.Attribute("id"), toolId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals((string?)e.Attribute("id"), "PodNet.Sdk", StringComparison.OrdinalIgnoreCase)), "Build tool or SDK leaked into package dependencies");
        }
        Console.WriteLine($"PASS pack {framework}: {Path.GetFileName(generated[0])}, {Path.GetFileName(symbols[0])} with PDB; no {toolId} or PodNet.Sdk dependency");
    }

    if (options.TryGetValue("--output-feed", out var outputFeed))
    {
        var directory = Directory.CreateDirectory(outputFeed).FullName;
        var destination = Path.Combine(directory, Path.GetFileName(package));
        if (!destination.Equals(package, PathComparison())) File.Copy(package, destination, overwrite: true);
        Console.WriteLine($"Validated template: {destination}");
    }
    Console.WriteLine("Template acceptance passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    Directory.Delete(temp, recursive: true);
}

string PackFromSource()
{
    var repo = Path.GetFullPath(Path.Combine(SourceDirectory(), ".."));
    var source = Directory.CreateDirectory(Path.Combine(temp, "source")).FullName;
    foreach (var name in new[] { "global.json", "Directory.Build.props", "PodNet.Templates.slnx", "README.md" })
        File.Copy(Path.Combine(repo, name), Path.Combine(source, name));
    CopySource(Path.Combine(repo, "src"), Path.Combine(source, "src"));
    var payload = Path.Combine(source, "src/Templates/content/GitHub-NuGet-Repo/PodNet.ProjectTemplate/src/ProjectTemplate");
    foreach (var name in new[] { "bin", "obj", "artifacts", ".vs", ".vscode", ".idea" })
    {
        var debris = Directory.CreateDirectory(Path.Combine(payload, name)).FullName;
        File.WriteAllText(Path.Combine(debris, "UNRELATED-LEFTOVER.txt"), "not part of template");
    }
    var output = Directory.CreateDirectory(Path.Combine(temp, "template-feed")).FullName;
    Run(source, "pack", "PodNet.Templates.slnx", "-c", "Release", "-o", output, "-p:Version=0.1.0-preview.1");
    return Path.Combine(output, "PodNet.Templates.0.1.0-preview.1.nupkg");
}

static void CheckRestore(string root, string project, string framework)
{
    var graphs = Directory.EnumerateFiles(Path.Combine(root, "artifacts/obj"), "project.assets.json", SearchOption.AllDirectories)
        .Select(file =>
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            return json.RootElement.Clone();
        }).Where(graph => string.Equals(graph.GetProperty("project").GetProperty("restore").GetProperty("projectPath").GetString(), project, PathComparison())).ToArray();
    Require(graphs.Length == 1, $"Missing or ambiguous restore graph for {project}");
    var graph = graphs[0];
    var dependencies = graph.GetProperty("project").GetProperty("frameworks").GetProperty(framework).GetProperty("dependencies");
    var dependency = dependencies.EnumerateObject().SingleOrDefault(p => p.Name.Equals(toolId, StringComparison.OrdinalIgnoreCase)).Value;
    var range = $"[{toolVersion}, {toolVersion}]";
    Require(dependency.ValueKind != JsonValueKind.Undefined && dependency.GetProperty("version").GetString() == range &&
        dependency.GetProperty("suppressParent").GetString() == "All", $"{project} did not restore an exact, private {toolId} requirement for {framework}");
    var resolved = graph.GetProperty("targets").GetProperty(framework).EnumerateObject()
        .Where(p => p.Name.StartsWith($"{toolId}/", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).ToArray();
    Require(resolved.Length == 1 && resolved[0].Equals($"{toolId}/{toolVersion}", StringComparison.OrdinalIgnoreCase), $"{project} did not resolve {toolId}/{toolVersion} for {framework}");
    Console.WriteLine($"PASS restore {Path.GetFileName(project)} ({framework}): {resolved[0]}, range={range}, suppressParent=All");
}

void Run(string cwd, params string[] arguments)
{
    var (code, _, _) = Dotnet(cwd, false, arguments);
    Require(code == 0, $"dotnet failed ({code}): {string.Join(' ', arguments)}");
}

(int Code, string Stdout, string Stderr) Dotnet(string cwd, bool capture, string[] arguments)
{
    Console.WriteLine($"> dotnet {string.Join(' ', arguments)}");
    var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
        WorkingDirectory = cwd, UseShellExecute = false,
        RedirectStandardOutput = capture, RedirectStandardError = capture,
    };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    foreach (var (key, value) in environment) start.Environment[key] = value;
    using var process = Process.Start(start)!;
    var stdout = capture ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
    var stderr = capture ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
    process.WaitForExit();
    return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
}

static void CopySource(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
    foreach (var dir in Directory.EnumerateDirectories(source))
        if (Path.GetFileName(dir) is not ("artifacts" or "bin" or "obj")) CopySource(dir, Path.Combine(destination, Path.GetFileName(dir)));
}

static XElement Source(string key, string value) => new("add", new XAttribute("key", key), new XAttribute("value", value));
static XElement Mapping(string key, string pattern) => new("packageSource", new XAttribute("key", key), new XElement("package", new XAttribute("pattern", pattern)));
static string? Property(XDocument xml, string name) => xml.Root!.Elements("PropertyGroup").Elements(name).Single().Value;
static string ProjectPath(string root, string path) => Path.GetFullPath(Path.Combine(root, path.Replace('\\', Path.DirectorySeparatorChar)));
static StringComparison PathComparison() => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
static bool Matches(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }