using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PodNet.IntegrationTests.IntegrationSuite;

namespace PodNet.IntegrationTests;

[TestClass]
[TestCategory("SdkIntegration")]
public sealed class SdkIntegrationTests
{
    private static string Work { get; set; } = null!;
    private static readonly Lazy<string> ConsumerFixture = new(() => CopyConsumer(Path.Combine(Work, "consumer")));
    private static readonly Lazy<string[]> LocalRestore = new(() => CheckRestore(Library, "non-cpm", DefaultToolVersion, false));
    private static readonly Lazy<string[]> OverrideRestore = new(() => CheckRestore(Overrides, "non-cpm-explicit", "2.0.2", false));
    private static string Consumer => ConsumerFixture.Value;
    private static string Library => Path.Combine(Consumer, "src/Fixture/Fixture.csproj");
    private static string Tests => Path.Combine(Consumer, "tests/Fixture.Tests/Fixture.Tests.csproj");
    private static string Overrides => Path.Combine(Consumer, "src/Overrides/Overrides.csproj");
    private static string Central => Path.Combine(Consumer, "src/Central/Central.csproj");
    private static string DefaultToolVersion => XDocument.Load(Path.Combine(Repo, "src/PodNet.Sdk/Sdk/Sdk.targets"))
        .Descendants("_PodNetReproducibleBuildsVersion").Single().Value;

    [ClassInitialize]
    public static void Initialize(TestContext context) => Work = CreateDirectory("sdk-tests");

    private static string CopyConsumer(string consumer)
    {
        CopyDirectory(Path.Combine(Repo, "tests/consumer"), consumer);
        var pin = Path.Combine(consumer, "global.json");
        var json = JsonNode.Parse(File.ReadAllText(pin))!;
        json["msbuild-sdks"]!["PodNet.Sdk"] = SdkVersion;
        File.WriteAllText(pin, json.ToJsonString());
        WriteNuGetConfig(Path.Combine(consumer, "NuGet.Config"), Path.GetDirectoryName(Candidate)!);
        return consumer;
    }

    [TestMethod]
    public void SdkPackageContainsOnlyBuildAssetsAndHasNoDependencies()
    {
        CheckArchive(Candidate, ["Sdk/Sdk.props", "Sdk/Sdk.targets", "Sdk/icon.png", "Sdk/SPONSORS.md"], (zip, metadata) =>
        {
            Assert.IsFalse(zip.Entries.Any(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)), "SDK package unexpectedly has library assets.");
            Assert.IsTrue(metadata.Descendants().Any(e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == "MSBuildSdk"), "MSBuildSdk package type missing.");
            Assert.IsFalse(Dependencies(metadata).Any(), "SDK package must not have dependencies.");
        });
    }

    [TestMethod]
    public void FreshSdkResolutionProvidesDefaultsAndHonorsOverridesBeforeRestore()
    {
        var consumer = CopyConsumer(Path.Combine(Work, "pre-restore-consumer"));
        var library = Path.Combine(consumer, "src/Fixture/Fixture.csproj");
        var tests = Path.Combine(consumer, "tests/Fixture.Tests/Fixture.Tests.csproj");
        var overrides = Path.Combine(consumer, "src/Overrides/Overrides.csproj");
        Assert.IsFalse(Directory.Exists(Path.Combine(consumer, "artifacts")), "Consumer was already restored.");
        CheckProperties(Evaluate(library), ("LangVersion", "15.0"), ("Nullable", "enable"), ("ImplicitUsings", "enable"),
            ("UseArtifactsOutput", "true"), ("IsPackable", "true"), ("PackageLicenseExpression", "MIT"),
            ("IncludeSymbols", "true"), ("GenerateDocumentationFile", "true"), ("RepositoryUrl", "https://github.com/podnet-dev/Fixture"),
            ("Authors", "podNET Hungary, Gábor Szabó"), ("Company", "podNET Hungary"), ("Copyright", "Copyright (c) 2026 podNET Hungary"));
        CheckProperties(Evaluate(tests), ("IsPackable", "false"));
        CheckProperties(Evaluate(library, "-p:LangVersion=14.0", "-p:Copyright=Explicit Copyright", "-p:RepositoryUrl=https://example.org/repo", "-p:IncludeSymbols=false"),
            ("LangVersion", "14.0"), ("Copyright", "Explicit Copyright"), ("RepositoryUrl", "https://example.org/repo"), ("IncludeSymbols", "false"));
        CheckProperties(Evaluate(overrides), ("LangVersion", "14.0"), ("Authors", "Custom author"), ("Company", "Custom company"),
            ("Copyright", "Custom copyright"), ("RepositoryUrl", "https://example.org/custom"), ("IncludeSymbols", "false"), ("GenerateDocumentationFile", "false"));
        Assert.AreNotEqual("true", Evaluate(library, "-p:CI=true").GetProperty("ContinuousIntegrationBuild").GetString(),
            "CI detection should come from the restored package.");
        CheckResolvedSdk(candidate: true, freshResolution: true);

        JsonElement Evaluate(string project, params string[] options) => Properties(consumer, project, options, freshResolution: true);
    }

    [TestMethod]
    [DataRow("non-cpm")]
    [DataRow("cpm")]
    [DataRow("cpm-override")]
    [DataRow("cpm-explicit")]
    [DataRow("non-cpm-explicit")]
    [DataRow("opt-out")]
    public void RestoreHonorsReproducibleBuildsConfiguration(string scenario)
    {
        _ = scenario switch
        {
            "non-cpm" => LocalRestore.Value,
            "cpm" => CheckRestore(Central, scenario, DefaultToolVersion, true),
            "cpm-override" => CheckRestore(Central, scenario, "2.0.2", true, "-p:FixtureUseCentralOverride=true"),
            "cpm-explicit" => CheckRestore(Central, scenario, "2.0.2", true, "-p:FixtureUseCentralOverride=true", "-p:FixtureUseExplicitReference=true"),
            "non-cpm-explicit" => OverrideRestore.Value,
            "opt-out" => CheckRestore(Library, scenario, null, false, "-p:PodNetUseReproducibleBuilds=false"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
    }

    [TestMethod]
    public void RestoredSdkAppliesLocalAndCiReproducibilityWithExplicitOverrides()
    {
        var localArgs = LocalRestore.Value;
        var overrideArgs = OverrideRestore.Value;
        var local = Properties(Consumer, Library, localArgs);
        CheckProperties(local, ("Deterministic", "true"), ("DebugType", "portable"));
        Assert.AreNotEqual("true", local.GetProperty("ContinuousIntegrationBuild").GetString(), "Unexpected local CI setting.");
        Assert.AreNotEqual("true", local.GetProperty("DeterministicSourcePaths").GetString(), "Unexpected local deterministic source paths.");
        foreach (var flag in new[] { "CI", "GITHUB_ACTIONS", "TF_BUILD" })
            CheckProperties(Properties(Consumer, Library, [..localArgs, $"-p:{flag}=true"]), ("Deterministic", "true"), ("ContinuousIntegrationBuild", "true"),
                ("DeterministicSourcePaths", "true"), ("DebugType", "portable"));
        CheckProperties(Properties(Consumer, Library, [..localArgs, "-p:CI=true", "-p:ContinuousIntegrationBuild=false"]), ("ContinuousIntegrationBuild", "false"));
        CheckProperties(Properties(Consumer, Overrides, [..overrideArgs, "-p:CI=true"]), ("ContinuousIntegrationBuild", "false"));
    }

    [TestMethod]
    public void ReleaseBuildAndMtpTestsAllowStaleCopyrightYear()
        => Run(Consumer, true, "test", "--project", Tests, "-c", "Release", "-p:PodNetCopyrightYear=2000");

    [TestMethod]
    [DataRow("2000")]
    [DataRow("")]
    public void ReleasePackRejectsInvalidCopyrightYear(string year)
    {
        var output = Path.Combine(Work, $"bad-pack-{year}");
        var (code, stdout, stderr) = Dotnet(Consumer, true, ["pack", Library, "-c", "Release", "-o", output, $"-p:PodNetCopyrightYear={year}"]);
        var diagnostic = stdout + stderr;
        Assert.AreNotEqual(0, code, $"Pack unexpectedly succeeded: {diagnostic}");
        Assert.Contains("PodNetCopyrightYear", diagnostic, StringComparison.OrdinalIgnoreCase, $"Expected copyright diagnostic: {diagnostic}");
        Assert.IsFalse(Directory.Exists(output) && Directory.EnumerateFiles(output, "*.nupkg").Any(), "A package was created despite invalid copyright year.");
    }

    [TestMethod]
    public void ConsumerPackageContainsAssetsAndSymbolsWithoutBuildDependency()
    {
        var output = Path.Combine(Work, "consumer-pack");
        Run(Consumer, true, "pack", Library, "-c", "Release", "-o", output, $"-p:PodNetCopyrightYear={DateTime.UtcNow.Year}", "-p:Copyright=Explicit Copyright");
        CheckArchive(Path.Combine(output, "Fixture.1.0.0.nupkg"), ["README.md", "icon.png", "SPONSORS.md", "lib/netstandard2.0/Fixture.dll", "lib/netstandard2.0/Fixture.xml"], (_, metadata) =>
        {
            Assert.IsTrue(metadata.Descendants().Any(e => e.Name.LocalName == "copyright" && e.Value == "Explicit Copyright"), "Explicit copyright missing from package.");
            CollectionAssert.AreEqual(new[] { "System.Memory" }, Dependencies(metadata).ToArray(), "Unexpected public dependencies.");
        });
        Assert.HasCount(1, Directory.GetFiles(output, "*.snupkg"), "Symbol package missing or ambiguous.");
        CheckArchive(Path.Combine(output, "Fixture.1.0.0.snupkg"), ["lib/netstandard2.0/Fixture.pdb"]);
    }

    [TestMethod]
    public void LegacyPackageStillPacksExpectedAssets()
    {
        const string version = "0.0.1-gate2";
        var output = CreateDirectory("legacy-pack");
        PackRepositoryProject("src/PodNet.NuGet.Core/PodNet.NuGet.Core.csproj", output, version);
        CheckArchive(Path.Combine(output, $"PodNet.NuGet.Core.{version}.nupkg"),
            ["build/PodNet.NuGet.Core.props", "build/PodNet.NuGet.Core.targets", "build/icon.png", "build/SPONSORS.md", "lib/netstandard2.0/_._"]);
    }

    private static string[] CheckRestore(string project, string scenario, string? expectedVersion, bool central, params string[] options)
    {
        var output = Path.Combine(Work, $"restore-{scenario}");
        Assert.IsFalse(Directory.Exists(output), $"Restore output already exists for {scenario}.");
        string[] restoreOptions = [$"-p:ArtifactsPath={output}", ..options];
        Run(Consumer, true, ["restore", project, "--force", "-p:WarningsAsErrors=NU1504%3BNU1506", ..restoreOptions]);
        var assets = ReadJson(Path.Combine(output, "obj", Path.GetFileNameWithoutExtension(project), "project.assets.json"));
        var framework = assets.GetProperty("project").GetProperty("frameworks").GetProperty("netstandard2.0");
        var dependency = framework.TryGetProperty("dependencies", out var deps)
            ? deps.EnumerateObject().SingleOrDefault(p => p.Name.Equals(ToolId, StringComparison.OrdinalIgnoreCase)).Value
            : default;
        var resolved = assets.GetProperty("libraries").EnumerateObject()
            .Where(p => p.Name.StartsWith($"{ToolId}/", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).ToArray();
        if (expectedVersion is null)
        {
            Assert.AreEqual(JsonValueKind.Undefined, dependency.ValueKind, $"Dependency was not disabled for {scenario}.");
            Assert.IsEmpty(resolved, $"Unexpected resolution for {scenario}.");
        }
        else
        {
            Assert.AreNotEqual(JsonValueKind.Undefined, dependency.ValueKind, $"Dependency missing for {scenario}.");
            Assert.HasCount(1, resolved, $"Unexpected resolved dependency count for {scenario}.");
            Assert.IsTrue(resolved[0].Equals($"{ToolId}/{expectedVersion}", StringComparison.OrdinalIgnoreCase), $"Unexpected resolved dependency for {scenario}: {resolved[0]}.");
            Assert.AreEqual($"[{expectedVersion}, {expectedVersion}]", dependency.GetProperty("version").GetString());
            Assert.AreEqual("All", dependency.GetProperty("suppressParent").GetString(), $"Expected a private reference for {scenario}.");
            Assert.AreEqual(central, dependency.TryGetProperty("versionCentrallyManaged", out var managed) && managed.GetBoolean(), $"Unexpected CPM metadata for {scenario}.");
        }
        return restoreOptions;
    }

    private static JsonElement Properties(string consumer, string project, string[] options, bool freshResolution = false)
    {
        const string names = "LangVersion,Nullable,ImplicitUsings,UseArtifactsOutput,IsPackable,Authors,Company,Copyright,RepositoryUrl,PackageLicenseExpression,IncludeSymbols,GenerateDocumentationFile,Deterministic,DeterministicSourcePaths,ContinuousIntegrationBuild,DebugType";
        string[] arguments = ["msbuild", project, $"-getProperty:{names}", ..options, "-v:q"];
        var result = Dotnet(consumer, true, arguments, freshResolution);
        CheckSuccess(result, arguments);
        using var json = JsonDocument.Parse(result.Stdout);
        return json.RootElement.GetProperty("Properties").Clone();
    }

    private static IEnumerable<string?> Dependencies(XDocument document) => document.Descendants()
        .Where(e => e.Name.LocalName == "dependency").Select(e => (string?)e.Attribute("id"));

    private static void CheckProperties(JsonElement properties, params (string Name, string Expected)[] expected)
    {
        foreach (var (name, value) in expected)
            Assert.AreEqual(value, properties.GetProperty(name).GetString(), $"Unexpected {name}.");
    }
}