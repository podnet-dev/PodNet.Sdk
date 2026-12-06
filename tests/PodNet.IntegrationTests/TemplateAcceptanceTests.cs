using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PodNet.IntegrationTests.IntegrationSuite;

namespace PodNet.IntegrationTests;

[TestClass]
[TestCategory("TemplateAcceptance")]
public sealed class TemplateAcceptanceTests
{
    private const string ToolVersion = "2.0.5";
    private const string Description = "Research & development <safe> \"quoted\"";
    private const string Tags = "alpha & beta <tools>";

    [TestMethod]
    public void TemplateArchiveContainsMetadataAndHiddenWorkflowWithoutDebris()
    {
        using var archive = ZipFile.OpenRead(TemplatePackage);
        var names = archive.Entries.Select(e => e.FullName).ToArray();
        Assert.IsFalse(names.Any(n => Matches(n, @"UNRELATED-LEFTOVER|(?:^|/)(?:bin|obj|artifacts|\.nuget|\.vs|\.vscode|\.idea)(?:/|$)")), "Build/editor debris in package.");
        Assert.AreEqual(1, names.Count(n => Matches(n, @"\.template\.config/template\.json$")), "Template metadata missing or ambiguous.");
        Assert.AreEqual(1, names.Count(n => Matches(n, @"/\.github/workflows/cd-nuget\.yml$")), "Hidden workflow missing or ambiguous.");
    }

    [TestMethod]
    [DataRow("net11.0", "Gate.Modern")]
    [DataRow("netstandard2.0", "Gate.Standard")]
    public void GeneratedRepositoryBuildsRunsTestsAndPacks(string framework, string name)
    {
        var candidate = TemplateUsesCandidate;
        var output = CreateDirectory(name);
        Run(output, candidate, "new", "pod-nuget-repo", "--debug:custom-hive", TemplateHive, "--name", name, "--output", output,
            "--description", Description, "--packageTags", Tags, "--targetFramework", framework);
        var (root, solution, library, test) = CheckScaffold(output, framework);

        WriteNuGetConfig(Path.Combine(root, "NuGet.Config"), candidate ? Path.GetDirectoryName(Candidate) : null);
        var testFile = Path.Combine(Path.GetDirectoryName(test)!, "AcceptanceTests.cs");
        const string failingTest = """
            using Microsoft.VisualStudio.TestTools.UnitTesting;
            [TestClass]
            public class AcceptanceTests
            {
                [TestMethod] public void Gate() => Assert.IsTrue(false, "deliberate acceptance failure");
            }
            """;
        File.WriteAllText(testFile, failingTest);
        Run(root, candidate, "build", solution);
        CheckResolvedSdk(candidate);
        CheckRestore(root, library, framework);
        CheckRestore(root, test, "net11.0");
        var (code, stdout, stderr) = Dotnet(root, candidate, ["test", "--project", test]);
        Assert.AreNotEqual(0, code, "Expected the generated test to fail.");
        Assert.Contains("deliberate acceptance failure", stdout + stderr, StringComparison.OrdinalIgnoreCase, $"Expected assertion failure was not observed.\n{stdout}\n{stderr}");
        File.WriteAllText(testFile, failingTest.Replace("Assert.IsTrue(false", "Assert.IsTrue(true", StringComparison.Ordinal));
        Run(root, candidate, "test", "--project", test);

        var feed = CreateDirectory($"{name}-pack");
        Run(root, candidate, "pack", library, "-c", "Release", "-o", feed, "-p:Version=1.2.3");
        CheckGeneratedPackages(feed, framework, name);
    }

    private static (string Root, string Solution, string Library, string Test) CheckScaffold(string output, string framework)
    {
        // The generated solution locates the repository root; don't assume the CLI's directory layout.
        var solutions = Directory.GetFiles(output, "*.slnx", SearchOption.AllDirectories);
        Assert.HasCount(1, solutions, "Expected one generated solution.");
        var solution = solutions[0];
        var root = Path.GetDirectoryName(solution)!;
        var pin = ReadJson(Path.Combine(root, "global.json")).GetProperty("msbuild-sdks").GetProperty("PodNet.Sdk").GetString();
        Assert.AreEqual(SdkVersion, pin, "Generated SDK pin mismatch.");

        var libraries = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories);
        var tests = Directory.GetFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories);
        Assert.HasCount(1, libraries, "Expected one library project.");
        Assert.HasCount(1, tests, "Expected one source test project.");
        var library = libraries[0];
        var test = tests[0];
        var libraryText = File.ReadAllText(library);
        var project = XDocument.Parse(libraryText);
        var testXml = XDocument.Load(test);
        foreach (var entry in XDocument.Load(solution).Descendants("Project"))
        {
            var path = entry.Attribute("Path")!.Value;
            Assert.IsTrue(File.Exists(ProjectPath(root, path)), $"Broken solution path: {path}");
        }
        var reference = testXml.Descendants("ProjectReference").Single().Attribute("Include")!.Value;
        Assert.AreEqual(library, ProjectPath(Path.GetDirectoryName(test)!, reference), ignoreCase: OperatingSystem.IsWindows(), "Broken project reference.");
        Assert.AreEqual(Description, Property(project, "Description"), "Description XML roundtrip failed.");
        Assert.AreEqual(Tags, Property(project, "PackageTags"), "Tags XML roundtrip failed.");
        Assert.AreEqual(framework, Property(project, "TargetFramework"), "Library framework mismatch.");
        Assert.AreEqual("net11.0", Property(testXml, "TargetFramework"), "Test framework mismatch.");
        Assert.Contains("&amp;", libraryText, "XML ampersand was not encoded.");
        Assert.Contains("&lt;", libraryText, "XML opening angle bracket was not encoded.");
        Assert.Contains(Description, File.ReadAllText(Path.Combine(root, "README.md")), "README raw description missing.");
        var year = DateTime.UtcNow.Year;
        Assert.Contains($"<PodNetCopyrightYear>{year}</PodNetCopyrightYear>", File.ReadAllText(Path.Combine(root, "Directory.Build.props")), "Copyright year missing.");
        Assert.Contains($"Copyright (c) {year}", File.ReadAllText(Path.Combine(root, "LICENSE")), "License year missing.");
        var allFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.IsFalse(allFiles.Any(f => Matches(Path.GetFileName(f), @"UNRELATED-LEFTOVER|\.tmpl$|\.sln$")), "Unexpected generated file.");
        Assert.IsFalse(allFiles.Any(f => Matches(Path.GetRelativePath(root, f), @"ProjectTemplate|\$CopyrightYear\$")), "Unreplaced path.");
        foreach (var file in allFiles.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".slnx" or ".csproj" or ".json" or ".props" or ".targets" or ".md" or ".yml"))
            Assert.IsFalse(Matches(File.ReadAllText(file), @"3ED2BD42-60E2-4576-90EF-B70F1FADCEC1|AB59FA90-615E-4BEC-8986-B8087EE570CF|\$PodNetPackage(?:Description|Tags)(?:Xml)?\$"), $"Unreplaced template token in {file}.");
        return (root, solution, library, test);
    }

    private static void CheckRestore(string root, string project, string framework)
    {
        var graphs = Directory.EnumerateFiles(Path.Combine(root, "artifacts/obj"), "project.assets.json", SearchOption.AllDirectories)
            .Select(ReadJson)
            .Where(graph => string.Equals(graph.GetProperty("project").GetProperty("restore").GetProperty("projectPath").GetString(), project, PathComparison)).ToArray();
        Assert.HasCount(1, graphs, $"Missing or ambiguous restore graph for {project}.");
        var graph = graphs[0];
        var dependencies = graph.GetProperty("project").GetProperty("frameworks").GetProperty(framework).GetProperty("dependencies");
        var dependency = dependencies.EnumerateObject().SingleOrDefault(p => p.Name.Equals(ToolId, StringComparison.OrdinalIgnoreCase)).Value;
        Assert.AreNotEqual(JsonValueKind.Undefined, dependency.ValueKind, $"{project} has no {ToolId} requirement for {framework}.");
        Assert.AreEqual($"[{ToolVersion}, {ToolVersion}]", dependency.GetProperty("version").GetString(), $"{project} did not require an exact {ToolId} version.");
        Assert.AreEqual("All", dependency.GetProperty("suppressParent").GetString(), $"{project} did not keep {ToolId} private.");
        var resolved = graph.GetProperty("targets").GetProperty(framework).EnumerateObject()
            .Where(p => p.Name.StartsWith($"{ToolId}/", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).ToArray();
        Assert.HasCount(1, resolved, $"Expected exactly one resolution for {ToolId} in {project}.");
        Assert.AreEqual($"{ToolId}/{ToolVersion}", resolved[0], ignoreCase: true, $"Unexpected tool version for {project} ({framework}).");
    }

    private static void CheckGeneratedPackages(string feed, string framework, string name)
    {
        var generated = Directory.GetFiles(feed, "*.nupkg").Where(f => !f.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase)).ToArray();
        var symbols = Directory.GetFiles(feed, "*.snupkg");
        var id = $"PodNet.{name}";
        Assert.HasCount(1, generated, "Expected one generated package.");
        Assert.HasCount(1, symbols, "Expected one generated symbol package.");
        Assert.AreEqual($"{id}.1.2.3.nupkg", Path.GetFileName(generated[0]), "Unexpected generated package ID.");
        Assert.AreEqual($"{id}.1.2.3.snupkg", Path.GetFileName(symbols[0]), "Unexpected symbol package ID.");
        CheckArchive(symbols[0], [$"lib/{framework}/{id}.pdb"]);
        CheckArchive(generated[0], [], (_, nuspec) =>
        {
            var metadata = nuspec.Descendants().Single(e => e.Name.LocalName == "metadata");
            Assert.AreEqual(id, (string?)metadata.Element(metadata.Name.Namespace + "id"), "Package ID mismatch.");
            Assert.AreEqual(Description, (string?)metadata.Element(metadata.Name.Namespace + "description"), "Package description mismatch.");
            Assert.AreEqual(Tags, (string?)metadata.Element(metadata.Name.Namespace + "tags"), "Package tags mismatch.");
            Assert.IsFalse(metadata.Descendants().Where(e => e.Name.LocalName == "dependency").Any(e =>
                string.Equals((string?)e.Attribute("id"), ToolId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals((string?)e.Attribute("id"), "PodNet.Sdk", StringComparison.OrdinalIgnoreCase)), "Build tool or SDK leaked into package dependencies.");
        });
    }

    private static string Property(XDocument xml, string name) => xml.Root!.Elements("PropertyGroup").Elements(name).Single().Value;
    private static string ProjectPath(string root, string path) => Path.GetFullPath(Path.Combine(root, path.Replace('\\', Path.DirectorySeparatorChar)));
    private static bool Matches(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}