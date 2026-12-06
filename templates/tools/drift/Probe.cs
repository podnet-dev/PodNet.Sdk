#!/usr/bin/env dotnet
#:property PublishAot=false
#:property PublishTrimmed=false
#:package YamlDotNet@16.3.0
#:include Workspace.cs
#:include Facts.cs
#:include Workflow.cs
#:include WorkflowExamples.cs

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;

try
{
    WorkflowExamples.Run();
    if (args is not ["--yaml-only"]) RunProbes(args);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static string SourceFolder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

static void RunProbes(string[] args)
{
    var options = new Options(args, "--template-package", "--sdk-feed", "--sdk-version", "--target-framework");
    var feed = options["--sdk-feed"] is string path ? Path.GetFullPath(path) : null;
    var sdkVersion = options["--sdk-version"];
    using var workspace = new Workspace("podnet-probe-", sdkVersion);
    var (package, hash) = workspace.SnapshotPackage(options.Require("--template-package"));
    Workspace.ReadManifest(package);
    var detectorBin = Path.Combine(workspace.Root, "detector");
    workspace.Dotnet(workspace.Root, "build", Path.Combine(SourceFolder(), "Detect.cs"), "--output", detectorBin, "--nologo");
    workspace.ConfigureFeed(feed);
    workspace.Install(package);
    var root = workspace.Generate("DriftProbe", options["--target-framework"], "Probe & description", "extra");

    JsonObject Check(string label, int exitCode, string[]? expectedFacts = null, string? reason = null, Action<JsonObject>? verify = null)
    {
        List<string> arguments = [Path.Combine(detectorBin, "Detect.dll"), "--repo-path", root, "--template-package", package];
        if (sdkVersion != null) arguments.AddRange(["--sdk-version", sdkVersion]);
        if (feed != null) arguments.AddRange(["--sdk-feed", feed]);
        var (code, output, error) = workspace.Run(workspace.Root, [.. arguments]);
        JsonObject report;
        try { report = Files.ParseObject(output); }
        catch (Exception ex) { throw new InvalidOperationException($"{label}: invalid detector JSON (exit {code}): {error}{output}", ex); }
        var deltas = report["deltas"]!.AsArray();
        if (code != exitCode || report["schemaVersion"]?.GetValue<int>() != 1 || report["templateSha256"]?.GetValue<string>() != hash ||
            report["status"]?.GetValue<string>() != new[] { "clean", "drift", "unable" }[exitCode] ||
            (exitCode == 0 && deltas.Count != 0) || (exitCode != 2 && report["reason"] != null) ||
            (reason != null && report["reason"]?.GetValue<string>().Contains(reason, StringComparison.Ordinal) != true) ||
            (expectedFacts != null && !deltas.Select(d => d!["fact"]!.GetValue<string>()).Order().SequenceEqual(expectedFacts.Order())))
            throw new InvalidOperationException($"{label}: exit {code}: {error}{output}");
        verify?.Invoke(report);
        Console.WriteLine("PASS " + label);
        return report;
    }

    static Action<JsonObject> Values(string? expected, string actual) => report =>
    {
        var delta = report["deltas"]!.AsArray().Single()!;
        if (delta["expected"]?.GetValue<string>() != expected || delta["actual"]?.GetValue<string>() != actual)
            throw new InvalidOperationException(report.ToJsonString());
    };
    static IEnumerable<JsonNode> Deltas(JsonObject report) => report["deltas"]!.AsArray().Select(d => d!);

    Check("generated repository", 0);
    var primary = Files.Find(root, ".csproj").Single(p => Facts.InRole(root, p, "src"));
    var originalProject = File.ReadAllText(primary);
    var xml = XDocument.Parse(originalProject);
    var framework = xml.Descendants("TargetFramework").Single().Value;
    var prefix = $"library/Release/{framework}/package";
    var group = new XElement("ItemGroup", new XAttribute("Condition", "'$(Configuration)' == 'Release'"));
    var reference = new XElement("PackageReference", new XAttribute("Include", "DotNet.ReproducibleBuilds"), new XAttribute("Version", "[99.0.0]"), new XAttribute("PrivateAssets", "all"));
    xml.Root!.Add(group);
    group.Add(reference);
    xml.Save(primary);
    Check("conditional managed tool version", 1, [$"{prefix}/ref/DotNet.ReproducibleBuilds"], verify: Values("[2.0.5]", "[99.0.0]"));
    reference.SetAttributeValue("Version", "[2.0.5]");
    reference.SetAttributeValue("PrivateAssets", "runtime;build");
    xml.Save(primary);
    Check("conditional managed tool privacy", 1, [$"{prefix}/private-assets/DotNet.ReproducibleBuilds"], verify: Values("all", "runtime;build"));
    reference.SetAttributeValue("PrivateAssets", null);
    xml.Save(primary);
    Check("missing managed tool privacy", 1, [$"{prefix}/private-assets/DotNet.ReproducibleBuilds"], verify: Values("all", ""));
    var legacy = new XElement("PackageReference", new XAttribute("Include", "podnet.nuget.core"), new XAttribute("Version", "[99.0.0]"));
    group.Add(legacy);
    reference.SetAttributeValue("PrivateAssets", "all");
    xml.Save(primary);
    Check("conditional legacy reference outside baseline", 1, [$"{prefix}/legacy/PodNet.NuGet.Core"], verify: Values(null, "present"));
    legacy.Remove();
    group.SetAttributeValue("Condition", null);
    reference.SetAttributeValue("Include", "dotnet.reproduciblebuilds");
    reference.SetAttributeValue("Version", null);
    reference.SetAttributeValue("PrivateAssets", " ALL ");
    xml.Save(primary);
    var central = Path.Combine(Path.GetDirectoryName(primary)!, "Directory.Packages.props");
    File.WriteAllText(central, """
        <Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
        <ItemGroup><PackageVersion Include="DotNet.ReproducibleBuilds" Version="[2.0.5]" /></ItemGroup></Project>
        """);
    Check("equivalent CPM, case-insensitive package ID and private assets", 0);
    File.Delete(central);
    File.WriteAllText(primary, originalProject);

    var globalPath = Path.Combine(root, "global.json");
    var originalGlobal = File.ReadAllText(globalPath);
    var global = Files.ParseObject(originalGlobal);
    var originalPin = global["msbuild-sdks"]!["PodNet.Sdk"]!.GetValue<string>();
    global["msbuild-sdks"]!["PodNet.Sdk"] = "99.0.0";
    File.WriteAllText(globalPath, global.ToJsonString());
    Check("unavailable PodNet.Sdk pin, no cascade", 1, ["global.msbuild-sdks.PodNet.Sdk"], verify: Values(originalPin, "99.0.0"));
    File.WriteAllText(globalPath, originalGlobal);

    xml = XDocument.Parse(originalProject);
    xml.Root!.AddFirst(new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", "Probe.Unmanaged"))));
    xml.Save(primary);
    var extra = Path.Combine(Files.Folder(Path.Combine(root, "src", "Extra")), "Extra.csproj");
    File.WriteAllText(extra, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup></Project>");
    var solution = Files.Find(root, ".slnx", false).Single();
    var sx = XDocument.Load(solution);
    sx.Root!.Add(new XElement("Project", new XAttribute("Path", "src/Extra/Extra.csproj")));
    sx.Save(solution);
    Check("XML rearrangement, unrelated reference and solution member", 0);

    var test = Files.Find(root, ".csproj").Single(p => Facts.InRole(root, p, "tests"));
    var before = Files.Relative(root, test);
    var moved = Path.Combine(root, "tests", "Moved");
    Directory.Move(Path.GetDirectoryName(test)!, moved);
    test = Path.Combine(moved, Path.GetFileName(test));
    sx.Descendants("Project").Single(p => (string?)p.Attribute("Path") == before).SetAttributeValue("Path", Files.Relative(root, test));
    sx.Save(solution);
    Check("moved runnable test, updated solution", 0);
    var other = Path.Combine(moved, "Other.csproj");
    File.Copy(test, other);
    Check("two corresponding runnable tests", 2, reason: "Ambiguous runnable test");
    File.Delete(other);

    var workflows = Path.Combine(root, ".github", "workflows");
    var workflow = Files.Find(workflows, ".yml", false).Concat(Files.Find(workflows, ".yaml", false))
        .Single(p => File.ReadAllText(p).Contains("v[0-9]+.[0-9]+.[0-9]+*", StringComparison.Ordinal));
    var originalWorkflow = File.ReadAllText(workflow);
    File.WriteAllText(workflow, originalWorkflow.Replace("v[0-9]+.[0-9]+.[0-9]+*", "v*"));
    Check("broadened publishing tags", 1, ["workflow/trigger"]);
    File.WriteAllText(workflow, originalWorkflow);

    var targets = Path.Combine(root, "Directory.Build.targets");
    var originalTargets = File.ReadAllText(targets);
    File.Delete(targets);
    Check("omitted managed packaging targets", 1, verify: r =>
    {
        if (!Deltas(r).Any(d => (string?)d["fact"] == $"library/Release/{framework}/IncludeSymbols" && (string?)d["expected"] == "true" && (string?)d["actual"] != "true"))
            throw new InvalidOperationException(r.ToJsonString());
    });
    File.WriteAllText(targets, originalTargets);

    var propsPath = Path.Combine(root, "Directory.Build.props");
    var originalProps = File.ReadAllText(propsPath);
    var props = XDocument.Parse(originalProps);
    var year = props.Descendants("PodNetCopyrightYear").Single();
    if (year.Value != DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)) throw new InvalidOperationException("Generated year is not current");
    year.Remove();
    props.Save(propsPath);
    var testXml = XDocument.Load(test);
    var outputPath = new XElement("OutputPath", "changed-output/");
    testXml.Descendants("PropertyGroup").First().Add(outputPath);
    testXml.Save(test);
    Check("omitted year and moved test output", 1, verify: r =>
    {
        foreach (var config in new[] { "Debug", "Release" })
        {
            var y = Deltas(r).SingleOrDefault(d => (string?)d["fact"] == $"library/{config}/{framework}/PodNetCopyrightYear");
            var o = Deltas(r).SingleOrDefault(d => d["fact"]!.GetValue<string>() is var f && f.StartsWith($"test/{config}/", StringComparison.Ordinal) && f.EndsWith("/OutputPath", StringComparison.Ordinal));
            if ((string?)y?["expected"] != year.Value || (string?)y?["actual"] != "" ||
                ((string?)o?["expected"])?.StartsWith("artifacts/bin/", StringComparison.Ordinal) != true ||
                ((string?)o?["actual"])?.StartsWith("tests/Moved/changed-output", StringComparison.Ordinal) != true)
                throw new InvalidOperationException(r.ToJsonString());
        }
    });
    File.WriteAllText(propsPath, originalProps);
    outputPath.Remove();
    testXml.Save(test);

    global = Files.ParseObject(originalGlobal);
    var sdkPin = global["sdk"]!["version"]!.GetValue<string>();
    global["sdk"]!["version"] = "99.0.100";
    File.WriteAllText(globalPath, global.ToJsonString());
    Check("uninstalled actual SDK pin, no cascade", 1, ["global.sdk.version"], verify: Values(sdkPin, "99.0.100"));
    File.WriteAllText(extra, File.ReadAllText(extra).Replace("false", "true"));
    Check("ambiguous primary", 2, reason: "Ambiguous or missing primary project");

    List<Delta> deltas = [];
    var facts = new Facts(workspace, deltas, ["IsPackable"]);
    const string fixture = """
        <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
        <ItemGroup><PackageReference Include="Managed" Version="[1.0]"/></ItemGroup>CHANGE</Project>
        """;
    var left = Files.Folder(Path.Combine(workspace.Root, "left"));
    var right = Files.Folder(Path.Combine(workspace.Root, "right"));
    var lp = Path.Combine(left, "P.csproj");
    var rp = Path.Combine(right, "P.csproj");
    File.WriteAllText(lp, fixture.Replace("CHANGE", ""));
    File.WriteAllText(rp, fixture.Replace("CHANGE", """
        <ItemGroup Condition="'$(TargetFramework)|$(Configuration)' == 'net9.0|Release'"><PackageReference Update="Managed" VersionOverride="[2.0]"/></ItemGroup>
        """));
    foreach (var config in new[] { "Debug", "Release" })
        foreach (var tfm in new[] { "net8.0", "net9.0" }) facts.CompareContext("library", config, tfm, lp, rp, left, right);
    if (deltas.Count != 1 || deltas[0] != new Delta("library/Release/net9.0/package/ref/Managed", "[1.0]", "[2.0]"))
        throw new InvalidOperationException("Unexpected conditional version deltas: " + System.Text.Json.JsonSerializer.Serialize(deltas));
    Console.WriteLine("PASS one conditional managed version delta");
}