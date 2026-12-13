using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

[TestClass]
[TestCategory("TemplatePackage")]
public sealed class DetectorTests
{
    Workspace? workspace;
    string root = null!, package = null!, hash = null!, primary = null!, framework = null!;
    string? feed, sdkVersion;

    [TestInitialize]
    public void GenerateFixture()
    {
        var candidate = Environment.GetEnvironmentVariable("PODNET_DRIFT_TEMPLATE_PACKAGE");
        feed = Environment.GetEnvironmentVariable("PODNET_DRIFT_SDK_FEED");
        if (feed != null) feed = Path.GetFullPath(feed);
        if (string.IsNullOrEmpty(candidate) && feed != null)
            candidate = Directory.GetFiles(feed, "PodNet.Templates.*.nupkg").Single();
        if (string.IsNullOrEmpty(candidate)) Assert.Inconclusive("Set PODNET_DRIFT_TEMPLATE_PACKAGE to run package integration tests.");
        sdkVersion = Environment.GetEnvironmentVariable("PODNET_DRIFT_SDK_VERSION");
        workspace = new Workspace("podnet-probe-", sdkVersion);
        (package, hash) = workspace.SnapshotPackage(candidate);
        Workspace.ReadRequiredInputs(package);
        workspace.ConfigureFeed(feed);
        workspace.Install(package);
        Generate(Environment.GetEnvironmentVariable("PODNET_DRIFT_TARGET_FRAMEWORK"));
        framework = Facts.Frameworks(new Facts(workspace, []).Evaluate(root, primary, "Release"))[0];
    }

    void Generate(string? frameworks)
    {
        root = workspace!.Generate("DriftProbe", frameworks, "Probe & description", "extra");
        primary = Files.Find(root, ".csproj").Single(p => Facts.InRole(root, p, "src"));
    }

    [TestCleanup]
    public void CleanFixture() => workspace?.Dispose();

    JsonArray Check(int exitCode, string[]? expectedFacts = null, string? reason = null)
    {
        List<string> args = ["--repo-path", root, "--template-package", package];
        if (sdkVersion != null) args.AddRange(["--sdk-version", sdkVersion]);
        if (feed != null) args.AddRange(["--sdk-feed", feed]);
        var before = Snapshot();
        var report = DetectorProcess.Check(workspace!, exitCode, [.. args]);
        CollectionAssert.AreEqual(before, Snapshot(), "Detector changed the assessed tree.");
        Assert.AreEqual(hash, (string?)report["templateSha256"]);
        var deltas = report["deltas"]!.AsArray();
        if (expectedFacts != null)
            CollectionAssert.AreEquivalent(expectedFacts, deltas.Select(d => (string?)d!["fact"]).ToArray(), report.ToJsonString());
        if (reason != null) StringAssert.Contains((string?)report["reason"], reason, report.ToJsonString());
        return deltas;
    }

    string[] Snapshot() => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path =>
    {
        if (Directory.Exists(path)) return Files.Relative(root, path) + "/";
        using var stream = File.OpenRead(path);
        return Files.Relative(root, path) + ":" + Convert.ToHexString(SHA256.HashData(stream));
    }).ToArray();

    static void Values(JsonArray deltas, string? expectedValue, string expectedActualValue)
    {
        var delta = deltas.Single()!;
        Assert.AreEqual(expectedValue, (string?)delta["expected"], delta.ToJsonString());
        Assert.AreEqual(expectedActualValue, (string?)delta["actual"], delta.ToJsonString());
    }

    string PackageFact(string fact) => $"library/Release/{framework}/package/{fact}";

    [TestMethod]
    public void GeneratedRepositoryIsClean() => Check(0);

    [TestMethod]
    public void ExplicitReleaseNotesAreNotDrift()
    {
        var project = XDocument.Load(primary);
        project.Root!.Add(new XElement("PropertyGroup", new XElement("PackageReleaseNotes", "Project-specific notes")));
        project.Save(primary);
        Check(0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GeneratedMultiTargetRepository(bool changeOneFramework)
    {
        const string secondFramework = "netstandard2.0";
        Generate($"net11.0;{secondFramework}");
        if (changeOneFramework)
        {
            var project = XDocument.Load(primary);
            project.Root!.Add(new XElement("PropertyGroup",
                new XAttribute("Condition", $"'$(Configuration)|$(TargetFramework)' == 'Release|{secondFramework}'"),
                new XElement("Nullable", "disable")));
            project.Save(primary);
            Values(Check(1, [$"library/Release/{secondFramework}/Nullable"]), "enable", "disable");
        }
        else
            Check(0);
    }

    [TestMethod]
    [DataRow("ref/DotNet.ReproducibleBuilds", "[2.0.5]", "[99.0.0]", "all")]
    [DataRow("private-assets/DotNet.ReproducibleBuilds", "all", "runtime;build", "runtime;build")]
    [DataRow("private-assets/DotNet.ReproducibleBuilds", "all", "", null)]
    [DataRow("legacy/PodNet.NuGet.Core", null, "present", "all")]
    public void ConditionalPackageDrift(string fact, string? expected, string actual, string? privacy)
    {
        var project = XDocument.Load(primary);
        var group = new XElement("ItemGroup", new XAttribute("Condition", "'$(Configuration)' == 'Release'"));
        project.Root!.Add(group);
        if (fact.StartsWith("legacy/", StringComparison.Ordinal))
            group.Add(new XElement("PackageReference", new XAttribute("Include", "podnet.nuget.core"), new XAttribute("Version", "[99.0.0]")));
        else
        {
            var reference = new XElement("PackageReference", new XAttribute("Include", "DotNet.ReproducibleBuilds"),
                new XAttribute("Version", fact.StartsWith("ref/", StringComparison.Ordinal) ? actual : "[2.0.5]"));
            reference.SetAttributeValue("PrivateAssets", privacy);
            group.Add(reference);
        }
        project.Save(primary);
        Values(Check(1, [PackageFact(fact)]), expected, actual);
    }

    [TestMethod]
    public void EquivalentCentralPackageManagementIsClean()
    {
        var project = XDocument.Load(primary);
        project.Root!.Add(new XElement("ItemGroup", new XElement("PackageReference",
            new XAttribute("Include", "dotnet.reproduciblebuilds"), new XAttribute("PrivateAssets", " ALL "))));
        project.Save(primary);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(primary)!, "Directory.Packages.props"), """
            <Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
            <ItemGroup><PackageVersion Include="DotNet.ReproducibleBuilds" Version="[2.0.5]" /></ItemGroup></Project>
            """);
        Check(0);
    }

    [TestMethod]
    [DataRow("msbuild-sdks", "PodNet.Sdk", "99.0.0")]
    [DataRow("sdk", "version", "99.0.100")]
    public void UnavailablePinDoesNotCascade(string section, string key, string replacement)
    {
        var path = Path.Combine(root, "global.json");
        var global = Files.ReadObject(path);
        var original = (string?)global[section]![key];
        global[section]![key] = replacement;
        File.WriteAllText(path, global.ToJsonString());
        Values(Check(1, [$"global.{section}.{key}"]), original, replacement);
    }

    string AddExtraLibrary(bool packable)
    {
        var extra = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "src", "Extra")).FullName, "Extra.csproj");
        File.WriteAllText(extra, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><IsPackable>{(packable ? "true" : "false")}</IsPackable></PropertyGroup></Project>");
        return extra;
    }

    [TestMethod]
    public void UnrelatedReferenceAndSolutionMemberAreClean()
    {
        var project = XDocument.Load(primary);
        project.Root!.AddFirst(new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", "Probe.Unmanaged"))));
        project.Save(primary);
        var extra = AddExtraLibrary(packable: false);
        var solution = Files.Find(root, ".slnx", false).Single();
        var sx = XDocument.Load(solution);
        sx.Root!.Add(new XElement("Project", new XAttribute("Path", Files.Relative(root, extra))));
        sx.Save(solution);
        Check(0);
    }

    [TestMethod]
    public void AmbiguousPrimaryIsUnable()
    {
        AddExtraLibrary(packable: true);
        Check(2, reason: "Ambiguous or missing primary project");
    }

    string TestProject() => Files.Find(root, ".csproj").Single(p => Facts.InRole(root, p, "tests"));

    string MoveTest()
    {
        var test = TestProject();
        var before = Files.Relative(root, test);
        var moved = Path.Combine(root, "tests", "Moved");
        Directory.Move(Path.GetDirectoryName(test)!, moved);
        test = Path.Combine(moved, Path.GetFileName(test));
        var solution = Files.Find(root, ".slnx", false).Single();
        var sx = XDocument.Load(solution);
        sx.Descendants("Project").Single(p => (string?)p.Attribute("Path") == before).SetAttributeValue("Path", Files.Relative(root, test));
        sx.Save(solution);
        return test;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ResolveMovedTest(bool addSecondCandidate)
    {
        var test = MoveTest();
        if (addSecondCandidate) File.Copy(test, Path.Combine(Path.GetDirectoryName(test)!, "Other.csproj"));
        if (addSecondCandidate) Check(2, reason: "Ambiguous runnable test");
        else Check(0);
    }

    [TestMethod]
    public void BroadenedPublishingTagsDrift()
    {
        const string tags = "v[0-9]+.[0-9]+.[0-9]+*";
        var workflows = Path.Combine(root, ".github", "workflows");
        var path = Files.Find(workflows, ".yml", false).Concat(Files.Find(workflows, ".yaml", false))
            .Single(p => File.ReadAllText(p).Contains(tags, StringComparison.Ordinal));
        File.WriteAllText(path, File.ReadAllText(path).Replace(tags, "v*"));
        Check(1, ["workflow/trigger"]);
    }

    [TestMethod]
    public void OmittedPackagingTargetsDrift()
    {
        File.Delete(Path.Combine(root, "Directory.Build.targets"));
        var deltas = Check(1);
        Assert.IsTrue(deltas.Any(d => (string?)d!["fact"] == $"library/Release/{framework}/IncludeSymbols" &&
            (string?)d["expected"] == "true" && (string?)d["actual"] != "true"), deltas.ToJsonString());
    }

    [TestMethod]
    public void OmittedYearAndChangedTestOutputDriftInBothConfigurations()
    {
        var test = MoveTest();
        var propsPath = Path.Combine(root, "Directory.Build.props");
        var props = XDocument.Load(propsPath);
        var year = props.Descendants("PodNetCopyrightYear").Single();
        Assert.AreEqual(DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), year.Value);
        year.Remove();
        props.Save(propsPath);
        var testXml = XDocument.Load(test);
        testXml.Descendants("PropertyGroup").First().Add(new XElement("OutputPath", "changed-output/"));
        testXml.Save(test);
        var deltas = Check(1);
        foreach (var config in new[] { "Debug", "Release" })
        {
            var y = deltas.Single(d => (string?)d!["fact"] == $"library/{config}/{framework}/PodNetCopyrightYear")!;
            var o = deltas.Single(d => d!["fact"]!.GetValue<string>() is var f && f.StartsWith($"test/{config}/", StringComparison.Ordinal) && f.EndsWith("/OutputPath", StringComparison.Ordinal))!;
            Assert.AreEqual(year.Value, (string?)y["expected"]);
            Assert.AreEqual("", (string?)y["actual"]);
            StringAssert.StartsWith((string?)o["expected"], "artifacts/bin/");
            StringAssert.StartsWith((string?)o["actual"], "tests/Moved/changed-output");
        }
    }
}

static class DetectorProcess
{
    public static JsonObject Check(Workspace workspace, int expectedCode, params string[] args)
    {
        var (code, output, error) = Run(workspace, args);
        var diagnostic = $"Detector exit {code}: {error}{output}";
        Assert.AreEqual(expectedCode, code, diagnostic);
        var report = JsonNode.Parse(output)!.AsObject();
        Assert.AreEqual(1, (int?)report["schemaVersion"], diagnostic);
        Assert.AreEqual(new[] { "clean", "drift", "unable" }[expectedCode], (string?)report["status"], diagnostic);
        if (expectedCode == 0) Assert.HasCount(0, report["deltas"]!.AsArray(), diagnostic);
        if (expectedCode != 2) Assert.IsNull(report["reason"], diagnostic);
        else Assert.IsFalse(string.IsNullOrEmpty((string?)report["reason"]), diagnostic);
        return report;
    }

    public static (int ExitCode, string Output, string Error) Run(Workspace workspace, params string[] args) =>
        workspace.Run(workspace.Root, [typeof(Workspace).Assembly.Location, .. args]);
}

[TestClass]
public sealed class DetectorContractTests
{
    [TestMethod]
    public void MissingArgumentsProduceUnableJson()
    {
        using var workspace = new Workspace("podnet-cli-");
        var report = DetectorProcess.Check(workspace, 2);
        StringAssert.Contains((string?)report["reason"], "--repo-path");
        StringAssert.Contains((string?)report["reason"], "--template-package");
        Assert.IsNull(report["templateSha256"]);
        Assert.HasCount(0, report["inference"]!.AsObject());
    }

    [TestMethod]
    [DataRow("--template-package", new[] { "--repo-path", "repo" })]
    [DataRow("--unknown", new[] { "--repo-path", "repo", "--template-package", "example.nupkg", "--unknown", "path" })]
    [DataRow("--sdk-version", new[] { "--repo-path=repo", "--template-package=example.nupkg", "--sdk-version" })]
    [DataRow("--sdk-feed", new[] { "--repo-path=repo", "--template-package=example.nupkg", "--sdk-feed", "--primary-project" })]
    [DataRow("--sdk-feed", new[] { "--repo-path=repo", "--template-package=example.nupkg", "--sdk-feed=one", "--sdk-feed=two" })]
    [DataRow("--repo-path", new[] { "--repo-path", " ", "--template-package=example.nupkg" })]
    [DataRow("--repo-path", new[] { "--repo-path", "", "--template-package=example.nupkg" })]
    [DataRow("--sdk-feed", new[] { "--repo-path=repo", "--template-package=example.nupkg", "--sdk-feed", "--unknown" })]
    [DataRow("--version", new[] { "--version" })]
    [DataRow("--help", new[] { "--help", "--unknown" })]
    public void InvalidArgumentsProduceUnableJson(string reason, string[] args)
    {
        using var workspace = new Workspace("podnet-cli-");
        var report = DetectorProcess.Check(workspace, 2, args);
        StringAssert.Contains((string?)report["reason"], reason);
        Assert.IsNull(report["templateSha256"]);
    }

    [TestMethod]
    public void ValidOptionsReachAssessment()
    {
        using var workspace = new Workspace("podnet-cli-");
        var report = DetectorProcess.Check(workspace, 2, "--template-package=missing package.nupkg", "--repo-path", "some repo");
        StringAssert.Contains((string?)report["reason"], "Expected a local template nupkg");
    }

    [TestMethod]
    public void ResponseFilesAreNotExpanded()
    {
        using var workspace = new Workspace("podnet-cli-");
        File.WriteAllText(Path.Combine(workspace.Root, "args.rsp"), "--repo-path=repo --template-package=example.nupkg");
        var report = DetectorProcess.Check(workspace, 2, "@args.rsp");
        StringAssert.Contains((string?)report["reason"], "@args.rsp");
    }

    [TestMethod]
    public void HelpSucceedsWithoutRequiredArguments()
    {
        using var workspace = new Workspace("podnet-cli-");
        var (code, output, error) = DetectorProcess.Run(workspace, "--help");
        Assert.AreEqual(0, code, error + output);
        Assert.AreEqual("", error);
        foreach (var option in new[] { "--repo-path", "--template-package", "--sdk-feed", "--primary-project", "--sdk-version", "--help" })
            StringAssert.Contains(output, option);
    }

    [TestMethod]
    public void VersionOverrideOnlyDriftsForMatchingFrameworkAndConfiguration()
    {
        using var workspace = new Workspace("podnet-facts-");
        List<Delta> deltas = [];
        var facts = new Facts(workspace, deltas, ["IsPackable"]);
        const string fixture = """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
            <ItemGroup><PackageReference Include="Managed" Version="[1.0]"/></ItemGroup>CHANGE</Project>
            """;
        var left = Directory.CreateDirectory(Path.Combine(workspace.Root, "left")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(workspace.Root, "right")).FullName;
        var lp = Path.Combine(left, "P.csproj");
        var rp = Path.Combine(right, "P.csproj");
        File.WriteAllText(lp, fixture.Replace("CHANGE", ""));
        File.WriteAllText(rp, fixture.Replace("CHANGE", """
            <ItemGroup Condition="'$(TargetFramework)|$(Configuration)' == 'net9.0|Release'"><PackageReference Update="Managed" VersionOverride="[2.0]"/></ItemGroup>
            """));
        foreach (var config in new[] { "Debug", "Release" })
            foreach (var tfm in new[] { "net8.0", "net9.0" }) facts.CompareContext("library", config, tfm, lp, rp, left, right);
        Assert.AreEqual(new Delta("library/Release/net9.0/package/ref/Managed", "[1.0]", "[2.0]"), deltas.Single());
    }
}