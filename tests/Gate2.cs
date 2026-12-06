#:property TargetFramework=net11.0

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

const string usage = "Usage: dotnet run --file tests/Gate2.cs -- [--version <version>] [--output-feed <existing-directory>]";
const string tool = "DotNet.ReproducibleBuilds";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

string? version = null, outputFeed = null;
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith("--"))
    {
        if (args[i] == "--version" && version is null) { version = args[i + 1]; continue; }
        if (args[i] == "--output-feed" && outputFeed is null) { outputFeed = Path.GetFullPath(args[i + 1]); continue; }
    }
    Console.Error.WriteLine(usage);
    return 2;
}
// The version is both an MSBuild property value and part of the normalized package filename.
if (version is not null && !Regex.IsMatch(version, @"\A(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z"))
{
    Console.Error.WriteLine("--version must be a normalized NuGet version (for example, 1.2.3-preview.1).");
    return 2;
}

var testsDirectory = SourceDirectory();
var repo = Path.GetFullPath(Path.Combine(testsDirectory, ".."));
var work = Directory.CreateTempSubdirectory("podnet-sdk-gate2-").FullName;
var feed = Path.Combine(work, "feed");
var consumer = Path.Combine(work, "consumer");
var packages = Path.Combine(work, "packages");
var environment = new Dictionary<string, string?>
{
    ["ContinuousIntegrationBuild"] = null, ["CI"] = null, ["TF_BUILD"] = null,
    ["GITHUB_ACTIONS"] = null, ["APPVEYOR"] = null, ["TRAVIS"] = null,
    ["CIRCLECI"] = null, ["CODEBUILD_BUILD_ID"] = null, ["BUILD_ID"] = null,
    ["TEAMCITY_VERSION"] = null, ["JB_SPACE_API_URL"] = null,
    ["NUGET_PACKAGES"] = packages, ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(work, "http-cache"),
    ["DOTNET_CLI_HOME"] = Path.Combine(work, "dotnet-home"), ["DOTNET_TEST_RUNNER"] = "Microsoft.Testing.Platform",
    ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
    ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false", ["DOTNET_NOLOGO"] = "true",
};

try
{
    if (outputFeed is not null) Require(Directory.Exists(outputFeed), "Output feed must already exist.");
    Directory.CreateDirectory(feed);
    CopyFixture(Path.Combine(testsDirectory, "consumer"), consumer);
    var globalPath = Path.Combine(consumer, "global.json");
    var global = ReadJson(globalPath);
    var sdkPins = global.GetProperty("msbuild-sdks");
    var sdkVersion = version ?? sdkPins.GetProperty("PodNet.Sdk").GetString()!;
    if (version is not null)
    {
        var json = JsonNode.Parse(global.GetRawText())!;
        json["msbuild-sdks"]!["PodNet.Sdk"] = sdkVersion;
        File.WriteAllText(globalPath, json.ToJsonString());
    }
    const string nuget = "https://api.nuget.org/v3/index.json";
    var config = Path.Combine(work, "NuGet.Config");
    new XElement("configuration",
        new XElement("packageSources", new XElement("clear"),
            new XElement("add", new XAttribute("key", "candidate"), new XAttribute("value", feed)),
            new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", nuget))),
        new XElement("packageSourceMapping",
            new XElement("packageSource", new XAttribute("key", "candidate"), new XElement("package", new XAttribute("pattern", "PodNet.Sdk"))),
            new XElement("packageSource", new XAttribute("key", "nuget.org"), new XElement("package", new XAttribute("pattern", "*")))),
        new XElement("fallbackPackageFolders", new XElement("clear"))).Save(config);

    var packArtifacts = $"-p:ArtifactsPath={Path.Combine(work, "repo-artifacts")}";
    string[] packArgs = ["-c", "Release", "--configfile", config, packArtifacts];
    Run(work, ["pack", Path.Combine(repo, "sdk/PodNet.Sdk/PodNet.Sdk.csproj"), ..PackOptions(feed, version)]);
    var candidate = Path.Combine(feed, $"PodNet.Sdk.{sdkVersion}.nupkg");
    Require(File.Exists(candidate), $"Candidate missing: {candidate}");
    CheckArchive(candidate, ["Sdk/Sdk.props", "Sdk/Sdk.targets", "Sdk/icon.png", "Sdk/SPONSORS.md"], (zip, metadata) =>
    {
        Require(!zip.Entries.Any(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)), "SDK package unexpectedly has library assets.");
        Require(metadata.Descendants().Any(e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == "MSBuildSdk"), "MSBuildSdk package type missing.");
        Require(!Dependencies(metadata).Any(), "SDK package must not have dependencies.");
    });

    var library = Path.Combine(consumer, "src/Fixture/Fixture.csproj");
    var tests = Path.Combine(consumer, "tests/Fixture.Tests/Fixture.Tests.csproj");
    var overrideProject = Path.Combine(consumer, "src/Overrides/Overrides.csproj");
    Require(!Directory.Exists(Path.Combine(consumer, "artifacts")), "Consumer was already restored.");
    CheckProperties(Properties(library), ("LangVersion", "15.0"), ("Nullable", "enable"), ("ImplicitUsings", "enable"),
        ("UseArtifactsOutput", "true"), ("IsPackable", "true"), ("PackageLicenseExpression", "MIT"),
        ("IncludeSymbols", "true"), ("GenerateDocumentationFile", "true"), ("RepositoryUrl", "https://github.com/podnet-dev/Fixture"),
        ("Authors", "podNET Hungary, Gábor Szabó"), ("Company", "podNET Hungary"), ("Copyright", "Copyright (c) 2026 podNET Hungary"));
    CheckProperties(Properties(tests), ("IsPackable", "false"));
    CheckProperties(Properties(library, "-p:LangVersion=14.0", "-p:Copyright=Explicit Copyright", "-p:RepositoryUrl=https://example.org/repo", "-p:IncludeSymbols=false"),
        ("LangVersion", "14.0"), ("Copyright", "Explicit Copyright"), ("RepositoryUrl", "https://example.org/repo"), ("IncludeSymbols", "false"));
    CheckProperties(Properties(overrideProject), ("LangVersion", "14.0"), ("Authors", "Custom author"), ("Company", "Custom company"),
        ("Copyright", "Custom copyright"), ("RepositoryUrl", "https://example.org/custom"), ("IncludeSymbols", "false"), ("GenerateDocumentationFile", "false"));
    Require(Properties(library, "-p:CI=true").GetProperty("ContinuousIntegrationBuild").GetString() != "true", "CI detection should come from the restored package.");
    var cacheVersion = sdkVersion.ToLowerInvariant();
    var resolvedSdk = Path.Combine(packages, "podnet.sdk", cacheVersion, $"podnet.sdk.{cacheVersion}.nupkg");
    Require(File.Exists(resolvedSdk), "SDK was not resolved into isolated cache before restore.");
    Require(Hash(resolvedSdk) == Hash(candidate), "Resolved SDK differs from the built candidate.");
    Console.WriteLine("PASS: pre-restore defaults, pack opt-in, metadata overrides, and isolated SDK resolution.");

    var central = Path.Combine(consumer, "src/Central/Central.csproj");
    var defaultVersion = XDocument.Load(Path.Combine(repo, "sdk/PodNet.Sdk/Sdk/Sdk.targets"))
        .Descendants("_PodNetReproducibleBuildsVersion").Single().Value;
    var localArgs = CheckRestore(library, "non-cpm", defaultVersion, false);
    CheckRestore(central, "cpm", defaultVersion, true);
    CheckRestore(central, "cpm-override", "2.0.2", true, "-p:FixtureUseCentralOverride=true");
    CheckRestore(central, "cpm-explicit", "2.0.2", true, "-p:FixtureUseCentralOverride=true", "-p:FixtureUseExplicitReference=true");
    var overrideArgs = CheckRestore(overrideProject, "non-cpm-explicit", "2.0.2", false);
    CheckRestore(library, "opt-out", null, false, "-p:PodNetUseReproducibleBuilds=false");
    Console.WriteLine("PASS: fresh CPM/non-CPM restores, private exact pins, central version, explicit references, and opt-out.");

    var local = Properties(library, localArgs);
    CheckProperties(local, ("Deterministic", "true"), ("DebugType", "portable"));
    Require(local.GetProperty("ContinuousIntegrationBuild").GetString() != "true" && local.GetProperty("DeterministicSourcePaths").GetString() != "true", "Unexpected local reproducibility settings.");
    foreach (var flag in new[] { "CI", "GITHUB_ACTIONS", "TF_BUILD" })
        CheckProperties(Properties(library, [..localArgs, $"-p:{flag}=true"]), ("Deterministic", "true"), ("ContinuousIntegrationBuild", "true"),
            ("DeterministicSourcePaths", "true"), ("DebugType", "portable"));
    CheckProperties(Properties(library, [..localArgs, "-p:CI=true", "-p:ContinuousIntegrationBuild=false"]), ("ContinuousIntegrationBuild", "false"));
    CheckProperties(Properties(overrideProject, [..overrideArgs, "-p:CI=true"]), ("ContinuousIntegrationBuild", "false"));
    Console.WriteLine("PASS: restored CI detection, local and CI portable PDB defaults, and explicit CI overrides.");

    Run(consumer, "test", "--project", tests, "-c", "Release", "-p:PodNetCopyrightYear=2000");
    Console.WriteLine("PASS: Release build and MTP tests run with stale copyright year.");
    var badOutput = Path.Combine(work, "bad-pack");
    foreach (var invalid in new[] { "2000", "" })
    {
        Console.WriteLine($"> expected failure: Release pack year '{invalid}'");
        var (code, stdout, stderr) = Dotnet(consumer, true, ["pack", library, "-c", "Release", "-o", badOutput, $"-p:PodNetCopyrightYear={invalid}"]);
        var diagnostic = stdout + stderr;
        Require(code != 0 && diagnostic.Contains("PodNetCopyrightYear", StringComparison.OrdinalIgnoreCase), $"Expected copyright diagnostic: {diagnostic}");
        Require(!Directory.Exists(badOutput) || !Directory.EnumerateFiles(badOutput, "*.nupkg").Any(), "A package was created despite invalid copyright year.");
    }
    Console.WriteLine("PASS: missing and stale year rejected before package creation.");
    var outDir = Path.Combine(work, "consumer-pack");
    Run(consumer, "pack", library, "-c", "Release", "-o", outDir, $"-p:PodNetCopyrightYear={DateTime.UtcNow.Year}", "-p:Copyright=Explicit Copyright");
    CheckArchive(Path.Combine(outDir, "Fixture.1.0.0.nupkg"), ["README.md", "icon.png", "SPONSORS.md", "lib/netstandard2.0/Fixture.dll", "lib/netstandard2.0/Fixture.xml"], (_, metadata) =>
    {
        Require(metadata.Descendants().Any(e => e.Name.LocalName == "copyright" && e.Value == "Explicit Copyright"), "Explicit copyright missing from package.");
        var ids = Dependencies(metadata).ToArray();
        Require(ids is ["System.Memory"], $"Unexpected public dependencies: {string.Join(", ", ids)}");
    });
    Require(Directory.GetFiles(outDir, "*.snupkg").Length == 1, "Symbol package missing or ambiguous.");
    CheckArchive(Path.Combine(outDir, "Fixture.1.0.0.snupkg"), ["lib/netstandard2.0/Fixture.pdb"]);
    Console.WriteLine("PASS: package assets, explicit copyright, portable symbols, and unchanged public dependency list.");

    var legacyOut = Path.Combine(work, "legacy-pack");
    Run(work, ["pack", Path.Combine(repo, "src/PodNet.NuGet.Core/PodNet.NuGet.Core.csproj"), ..PackOptions(legacyOut, "0.0.1-gate2")]);
    CheckArchive(Path.Combine(legacyOut, "PodNet.NuGet.Core.0.0.1-gate2.nupkg"),
        ["build/PodNet.NuGet.Core.props", "build/PodNet.NuGet.Core.targets", "build/icon.png", "build/SPONSORS.md", "lib/netstandard2.0/_._"]);
    Console.WriteLine("PASS: legacy package still packs with its expected assets.");
    if (outputFeed is not null)
    {
        var destination = Path.Combine(outputFeed, Path.GetFileName(candidate));
        File.Copy(candidate, destination, overwrite: false);
        Require(Hash(candidate) == Hash(destination), "Staged candidate hash mismatch.");
        Console.WriteLine($"Validated candidate: {destination}");
    }
    Console.WriteLine("Gate 2 passed.");
    return 0;

    string[] PackOptions(string output, string? packageVersion) => packageVersion is null
        ? [..packArgs, "-o", output]
        : [..packArgs, "-o", output, $"-p:Version={packageVersion}"];
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    Directory.Delete(work, recursive: true);
}

string[] CheckRestore(string project, string scenario, string? expectedVersion, bool central, params string[] options)
{
    var output = Path.Combine(work, $"restore-{scenario}");
    Require(!Directory.Exists(output), $"Restore output already exists for {scenario}.");
    string[] restoreOptions = [$"-p:ArtifactsPath={output}", ..options];
    Run(consumer, ["restore", project, "--force", "-p:WarningsAsErrors=NU1504%3BNU1506", ..restoreOptions]);
    var assets = ReadJson(Path.Combine(output, "obj", Path.GetFileNameWithoutExtension(project), "project.assets.json"));
    var framework = assets.GetProperty("project").GetProperty("frameworks").GetProperty("netstandard2.0");
    var dependency = framework.TryGetProperty("dependencies", out var deps)
        ? deps.EnumerateObject().SingleOrDefault(p => p.Name.Equals(tool, StringComparison.OrdinalIgnoreCase)).Value
        : default;
    var resolved = assets.GetProperty("libraries").EnumerateObject()
        .Where(p => p.Name.StartsWith($"{tool}/", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).ToArray();
    if (expectedVersion is null)
        Require(dependency.ValueKind == JsonValueKind.Undefined && resolved.Length == 0, $"Dependency was not disabled for {scenario}.");
    else
    {
        Require(dependency.ValueKind != JsonValueKind.Undefined && resolved.Length == 1 && resolved[0].Equals($"{tool}/{expectedVersion}", StringComparison.OrdinalIgnoreCase), $"Unexpected resolved dependency for {scenario}.");
        Require(dependency.GetProperty("version").GetString() == $"[{expectedVersion}, {expectedVersion}]" && dependency.GetProperty("suppressParent").GetString() == "All", $"Expected an exact, private reference for {scenario}.");
        Require((dependency.TryGetProperty("versionCentrallyManaged", out var managed) && managed.GetBoolean()) == central, $"Unexpected CPM metadata for {scenario}.");
    }
    return restoreOptions;
}

JsonElement Properties(string project, params string[] extra)
{
    const string names = "LangVersion,Nullable,ImplicitUsings,UseArtifactsOutput,IsPackable,Authors,Company,Copyright,RepositoryUrl,PackageLicenseExpression,IncludeSymbols,GenerateDocumentationFile,Deterministic,DeterministicSourcePaths,ContinuousIntegrationBuild,DebugType";
    var (code, stdout, stderr) = Dotnet(consumer, true, ["msbuild", project, $"-getProperty:{names}", ..extra, "-v:q"]);
    Require(code == 0, $"Metadata evaluation failed: {project}{Environment.NewLine}{stdout}{stderr}");
    using var result = JsonDocument.Parse(stdout);
    return result.RootElement.GetProperty("Properties").Clone();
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
    foreach (var (key, value) in environment)
        if (value is null) start.Environment.Remove(key);
        else start.Environment[key] = value;
    using var process = Process.Start(start)!;
    var stdout = capture ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
    var stderr = capture ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
    process.WaitForExit();
    return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
}

static void CopyFixture(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
    foreach (var dir in Directory.EnumerateDirectories(source))
        if (Path.GetFileName(dir) is not ("artifacts" or "bin" or "obj")) CopyFixture(dir, Path.Combine(destination, Path.GetFileName(dir)));
}

static void CheckArchive(string path, string[] expected, Action<ZipArchive, XDocument>? verify = null)
{
    Require(File.Exists(path), $"Package missing: {path}");
    using var archive = ZipFile.OpenRead(path);
    foreach (var name in expected) Require(archive.GetEntry(name) is not null, $"{Path.GetFileName(path)} missing {name}");
    if (verify is null) return;
    using var nuspec = archive.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open();
    verify(archive, XDocument.Load(nuspec));
}

static IEnumerable<string?> Dependencies(XDocument document) => document.Descendants()
    .Where(e => e.Name.LocalName == "dependency").Select(e => (string?)e.Attribute("id"));
static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
static JsonElement ReadJson(string path) { using var json = JsonDocument.Parse(File.ReadAllText(path)); return json.RootElement.Clone(); }
static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void CheckProperties(JsonElement properties, params (string Name, string Expected)[] expected)
{
    foreach (var (name, value) in expected)
    {
        var actual = properties.GetProperty(name).GetString();
        Require(actual == value, $"Unexpected {name}: '{actual}', expected '{value}'.");
    }
}