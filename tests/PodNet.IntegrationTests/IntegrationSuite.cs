using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace PodNet.IntegrationTests;

[TestClass]
public sealed class IntegrationSuite
{
    internal const string ToolId = "DotNet.ReproducibleBuilds";
    private const string NugetOrg = "https://api.nuget.org/v3/index.json";
    internal static readonly string Repo = Path.GetFullPath(typeof(IntegrationSuite).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "RepositoryRoot").Value!);
    internal static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Work { get; set; } = null!;
    private static string? SdkFeed => PathOption("PODNET_SDK_FEED");
    private static string? PrepackedTemplate => PathOption("PODNET_TEMPLATE_PACKAGE");
    internal static bool TemplateUsesCandidate => SdkFeed is not null || PrepackedTemplate is null;

    internal static string SdkVersion { get; private set; } = null!;
    internal static string Candidate => SdkArtifact.Value;
    internal static string TemplatePackage => TemplateArtifact.Value;
    internal static string TemplateHive => InstalledHive.Value;
    private static readonly Lazy<string> SdkArtifact = new(GetSdkArtifact);
    private static readonly Lazy<string> TemplateArtifact = new(GetTemplateArtifact);
    private static readonly Lazy<string> InstalledHive = new(InstallTemplate);

    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        SdkVersion = Environment.GetEnvironmentVariable("PODNET_SDK_VERSION")
            ?? ReadJson(Path.Combine(Repo, "tests/consumer/global.json")).GetProperty("msbuild-sdks").GetProperty("PodNet.Sdk").GetString()!;
        Assert.IsTrue(Regex.IsMatch(SdkVersion, @"\A(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z"),
            "PODNET_SDK_VERSION must be an exact normalized NuGet version (for example, 1.2.3-preview.1).");
        Work = Directory.CreateTempSubdirectory("podnet-integration-").FullName;
    }

    [AssemblyCleanup]
    public static void Cleanup()
    {
        if (Work is not null) Directory.Delete(Work, recursive: true);
    }

    internal static string CreateDirectory(string name) => Directory.CreateDirectory(Path.Combine(Work, name)).FullName;

    internal static void WriteNuGetConfig(string path, string? candidateFeed)
    {
        var sources = new XElement("packageSources", new XElement("clear"), Source("nuget.org", NugetOrg));
        var mapping = new XElement("packageSourceMapping", new XElement("clear"), Map("nuget.org", "*"));
        if (candidateFeed is not null)
        {
            sources.Add(Source("candidate", candidateFeed));
            mapping.Add(Map("candidate", "PodNet.Sdk"));
        }
        new XElement("configuration", sources, mapping, new XElement("fallbackPackageFolders", new XElement("clear"))).Save(path);

        static XElement Source(string key, string value) => new("add", new XAttribute("key", key), new XAttribute("value", value));
        static XElement Map(string key, string pattern) => new("packageSource", new XAttribute("key", key), new XElement("package", new XAttribute("pattern", pattern)));
    }

    internal static void CheckResolvedSdk(bool candidate, bool freshResolution = false)
    {
        var cache = Cache(candidate, freshResolution);
        var version = SdkVersion.ToLowerInvariant();
        var resolved = Path.Combine(Work, cache, "packages", "podnet.sdk", version, $"podnet.sdk.{version}.nupkg");
        Assert.IsTrue(File.Exists(resolved), $"SDK {SdkVersion} was not resolved into the isolated {cache} cache.");
        if (candidate) Assert.AreEqual(Hash(Candidate), Hash(resolved), "Resolved SDK differs from the candidate package.");
    }

    internal static void Run(string cwd, bool? candidate, params string[] arguments)
        => CheckSuccess(Dotnet(cwd, candidate, arguments), arguments);

    internal static void CheckSuccess((int Code, string Stdout, string Stderr) result, string[] arguments)
        => Assert.AreEqual(0, result.Code, $"dotnet {string.Join(' ', arguments)}\n{result.Stdout}\n{result.Stderr}");

    internal static (int Code, string Stdout, string Stderr) Dotnet(string cwd, bool? candidate, string[] arguments, bool freshResolution = false)
    {
        Console.WriteLine($"> [{cwd}] dotnet {string.Join(' ', arguments)}");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in new[] { "ContinuousIntegrationBuild", "CI", "TF_BUILD", "GITHUB_ACTIONS", "APPVEYOR", "TRAVIS",
            "CIRCLECI", "CODEBUILD_BUILD_ID", "BUILD_ID", "TEAMCITY_VERSION", "JB_SPACE_API_URL" })
            start.Environment.Remove(name);
        if (candidate is bool useCandidate)
        {
            var cache = Path.Combine(Work, Cache(useCandidate, freshResolution));
            start.Environment["NUGET_PACKAGES"] = Path.Combine(cache, "packages");
            start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(cache, "http-cache");
            start.Environment.Remove("NUGET_FALLBACK_PACKAGES");
            start.Environment["DOTNET_CLI_HOME"] = Path.Combine(cache, "dotnet-home");
            start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        }
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_NOLOGO"] = "true";
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    internal static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(source))
            if (Path.GetFileName(dir) is not ("artifacts" or "bin" or "obj" or ".nuget"))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    internal static void CheckArchive(string path, string[] expected, Action<ZipArchive, XDocument>? verify = null)
    {
        Assert.IsTrue(File.Exists(path), $"Package missing: {path}");
        using var archive = ZipFile.OpenRead(path);
        foreach (var name in expected) Assert.IsNotNull(archive.GetEntry(name), $"{Path.GetFileName(path)} missing {name}");
        if (verify is null) return;
        using var nuspec = archive.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open();
        verify(archive, XDocument.Load(nuspec));
    }

    internal static JsonElement ReadJson(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.Clone();
    }

    private static string Cache(bool candidate, bool freshResolution) => !candidate ? "public-cache"
        : freshResolution ? "candidate-resolution-cache" : "candidate-cache";

    private static string GetSdkArtifact()
    {
        var name = $"PodNet.Sdk.{SdkVersion}.nupkg";
        if (SdkFeed is { } feed) return ExistingPackage(Path.Combine(feed, name));
        var output = CreateDirectory("sdk-feed");
        PackRepositoryProject("src/PodNet.Sdk/PodNet.Sdk.csproj", output, SdkVersion);
        return StageGeneratedPackage(ExistingPackage(Path.Combine(output, name)));
    }

    internal static void PackRepositoryProject(string project, string output, string version)
    {
        var config = Path.Combine(output, "NuGet.Config");
        WriteNuGetConfig(config, null);
        Run(Repo, null, "pack", Path.Combine(Repo, project), "-c", "Release", "--configfile", config,
            $"-p:ArtifactsPath={Path.Combine(Work, "repo-artifacts")}", "-o", output, $"-p:Version={version}");
    }

    private static string GetTemplateArtifact()
    {
        if (PrepackedTemplate is { } package) return ExistingPackage(package);

        const string projectDir = "src/PodNet.Templates";
        var source = CreateDirectory("template-source");
        foreach (var name in new[] { "global.json", "Directory.Build.props" })
            File.Copy(Path.Combine(Repo, name), Path.Combine(source, name));
        var template = Path.Combine(source, projectDir);
        CopyDirectory(Path.Combine(Repo, projectDir), template);
        var payload = Path.Combine(template, "content/GitHub-NuGet-Repo/PodNet.ProjectTemplate/src/ProjectTemplate");
        foreach (var name in new[] { "bin", "obj", "artifacts", ".nuget", ".vs", ".vscode", ".idea" })
        {
            var debris = Directory.CreateDirectory(Path.Combine(payload, name)).FullName;
            File.WriteAllText(Path.Combine(debris, "UNRELATED-LEFTOVER.txt"), "not part of template");
        }
        var output = CreateDirectory("template-feed");
        Run(source, null, "pack", $"{projectDir}/PodNet.Templates.csproj", "-c", "Release", "-o", output, $"-p:Version={SdkVersion}");
        return StageGeneratedPackage(ExistingPackage(Path.Combine(output, $"PodNet.Templates.{SdkVersion}.nupkg")));
    }

    private static string InstallTemplate()
    {
        var hive = CreateDirectory("template-hive");
        Run(Work, TemplateUsesCandidate, "new", "install", TemplatePackage, "--debug:custom-hive", hive);
        return hive;
    }

    private static string ExistingPackage(string path)
    {
        Assert.IsTrue(File.Exists(path), $"Package missing: {path}");
        return path;
    }

    private static string StageGeneratedPackage(string path)
    {
        if (PathOption("PODNET_ARTIFACT_OUTPUT") is not { } output) return path;
        var destination = Path.Combine(Directory.CreateDirectory(output).FullName, Path.GetFileName(path));
        File.Copy(path, destination, overwrite: false);
        Assert.AreEqual(Hash(path), Hash(destination), "Staged package hash mismatch.");
        return destination;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? PathOption(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? Path.GetFullPath(value) : null;
}