using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

sealed record Delta(string Fact, object? Expected, object? Actual);

sealed record PrimaryInference(string Value, string Confidence);
sealed record InputInference(string Name, string Description, string PackageTags, string Confidence);

sealed class DriftInference
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrimaryInference? Primary { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InputInference? Inputs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? Frameworks { get; set; }
}

sealed class DriftResult
{
    public int SchemaVersion => 1;
    public string Status => Reason != null ? "unable" : Deltas.Count == 0 ? "clean" : "drift";
    public string? TemplateSha256 { get; set; }
    public DriftInference Inference { get; } = new();
    public List<Delta> Deltas { get; } = [];
    public string? Reason { get; set; }
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

sealed class Facts(Workspace workspace, List<Delta> deltas, string[]? managed = null)
{
    public static readonly string[] Managed = ("LangVersion Nullable ImplicitUsings UseArtifactsOutput ArtifactsPath OutputPath IntermediateOutputPath " +
        "IsPackable IsTestProject IsTestingPlatformApplication OutputType EnableMSTestRunner TestingPlatformDotnetTestSupport PodNetCopyrightYear " +
        "PackageOutputPath GenerateDocumentationFile IncludeSymbols IncludeSource EmbedAllSources SymbolPackageFormat PackageReadmeFile PackageIcon " +
        "PackageLicenseExpression PackageRequireLicenseAcceptance Copyright Authors Company RepositoryType RepositoryUrl PackageProjectUrl " +
        "PodNetIncludeDefaultReadmePath PodNetIncludeDefaultIcon PodNetIncludeDefaultSponsorsFile NugetizerIntegrationTest").Split(' ');
    static readonly string[] ExtraProperties = "TargetFramework TargetFrameworks Description PackageTags PackageId MSBuildProjectName ManagePackageVersionsCentrally".Split(' ');
    static readonly HashSet<string> Paths = ["ArtifactsPath", "OutputPath", "IntermediateOutputPath", "PackageOutputPath"];
    readonly string[] managed = managed ?? Managed;
    readonly Dictionary<(string Project, string Configuration, string? Framework), Evaluation> evaluations = [];

    public sealed class Evaluation
    {
        public required Dictionary<string, string> Properties { get; init; }
        public required EvaluatedItems Items { get; init; }
        public string this[string key] => Properties[key];
        public bool IsTrue(string key) => string.Equals(this[key], "true", StringComparison.OrdinalIgnoreCase);
        public bool Runnable => (IsTrue("IsTestProject") || IsTrue("IsTestingPlatformApplication")) && !IsTrue("NugetizerIntegrationTest");
        public bool References(string path) => Items.ProjectReference.Any(r => string.Equals(r.FullPath, path, Files.PathComparison));
    }

    public sealed class EvaluatedItems
    {
        public required PackageItem[] PackageReference { get; init; }
        public required PackageItem[] PackageVersion { get; init; }
        public required ProjectItem[] ProjectReference { get; init; }
    }

    public sealed record PackageItem
    {
        public required string Identity { get; init; }
        public string? Version { get; init; }
        public string? VersionOverride { get; init; }
        public string? PrivateAssets { get; init; }
    }

    public sealed record ProjectItem(string? FullPath);

    public void Compare(string fact, object? expected, object? actual)
    {
        if (!Equals(expected, actual)) deltas.Add(new(fact, expected, actual));
    }

    public void CompareGlobal(JsonObject expected, JsonNode? actual, string prefix = "global")
    {
        foreach (var (key, value) in expected.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var path = $"{prefix}.{key}";
            var other = (actual as JsonObject)?[key];
            if (value is JsonObject obj) CompareGlobal(obj, other, path);
            else if (value is JsonArray) throw new InvalidOperationException($"Unsupported global.json array: {path}");
            else if (!JsonNode.DeepEquals(value, other)) deltas.Add(new(path, value, other));
        }
    }

    public HashSet<string> SolutionMembers(string root)
    {
        var solutions = Files.Find(root, ".sln", false).Concat(Files.Find(root, ".slnx", false)).Where(p => !File.GetAttributes(p).HasFlag(FileAttributes.Hidden)).ToArray();
        if (solutions.Length == 0) return [];
        if (solutions.Length != 1) throw new InvalidOperationException("Expected one root solution");
        var solution = solutions[0];
        if (Path.GetExtension(solution).Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            workspace.Dotnet(root, "sln", solution, "migrate");
            Compare("solution/format", ".slnx", ".sln");
            solution = Files.Find(root, ".slnx", false).Single();
        }
        var xml = XDocument.Load(solution);
        if (xml.Root?.Name != "Solution") throw new InvalidOperationException("Invalid slnx root");
        return xml.Descendants("Project").Attributes("Path").Select(a => Files.Relative(root, Path.GetFullPath(a.Value.Replace('\\', '/'), root))).ToHashSet(StringComparer.Ordinal);
    }

    public Evaluation Evaluate(string root, string project, string config, string? framework = null)
    {
        var key = (project, config, framework);
        if (evaluations.TryGetValue(key, out var evaluation)) return evaluation;
        List<string> args = ["msbuild", project, "-nologo", "-verbosity:quiet", "-nodeReuse:false", "-property:Configuration=" + config,
            "-getProperty:" + string.Join(',', managed.Concat(ExtraProperties)), "-getItem:PackageReference,PackageVersion,ProjectReference"];
        if (framework != null) args.Add("-property:TargetFramework=" + framework);
        var output = workspace.Dotnet(root, [.. args]);
        return evaluations[key] = JsonSerializer.Deserialize<Evaluation>(output, EvaluationJson)
            ?? throw new InvalidDataException($"Missing MSBuild evaluation for {project}");
    }

    static readonly JsonSerializerOptions EvaluationJson = new() { RespectNullableAnnotations = true };

    public static string[] Frameworks(Evaluation evaluation)
    {
        var value = evaluation["TargetFrameworks"];
        if (value.Length == 0) value = evaluation["TargetFramework"];
        if (value.Length == 0) throw new InvalidOperationException("Could not infer target framework");
        return value.Split(';', StringSplitOptions.TrimEntries).Select(f => Regex.IsMatch(f, @"\A[A-Za-z0-9][A-Za-z0-9.\-]*\z") ? f :
            throw new InvalidOperationException($"Unsupported target framework: {f}")).ToArray();
    }

    public static bool InRole(string root, string path, string directory) => Files.Relative(root, path).StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);

    public (string Library, string Test) GeneratedRoles(string root)
    {
        var projects = Files.Find(root, ".csproj").ToArray();
        var libraries = projects.Where(p => InRole(root, p, "src")).ToArray();
        var tests = projects.Where(p => InRole(root, p, "tests") && Evaluate(root, p, "Debug").Runnable).ToArray();
        if (libraries.Length != 1 || tests.Length != 1) throw new InvalidOperationException("Expected one generated src library and one identifiable runnable source test");
        return (libraries[0], tests[0]);
    }

    public string ResolveTest(string root, string rel, string primary)
    {
        var expected = Path.Combine(root, rel);
        if (File.Exists(expected)) return expected;
        var runnable = Files.Find(root, ".csproj").Where(p => !p.Equals(primary, Files.PathComparison) && Evaluate(root, p, "Debug").Runnable).ToArray();
        var matches = runnable.Where(p => Path.GetFileName(p).Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase) || Evaluate(root, p, "Debug").References(primary)).ToArray();
        if (matches.Length == 1) return matches[0];
        if (runnable.Length != 0) throw new InvalidOperationException($"Ambiguous runnable test role for {rel} (matching candidates: {matches.Length})");
        return expected;
    }

    static Dictionary<string, PackageItem> IndexPackages(PackageItem[] items)
    {
        Dictionary<string, PackageItem> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            if (!map.TryAdd(item.Identity, item)) throw new InvalidOperationException($"Ambiguous duplicate package: {item.Identity}");
        return map;
    }

    static Dictionary<string, string> PackageFacts(Evaluation evaluation, Dictionary<string, PackageItem> refs)
    {
        var central = IndexPackages(evaluation.Items.PackageVersion);
        Dictionary<string, string> facts = new(StringComparer.OrdinalIgnoreCase);
        static string Normalize(string? value) => (value ?? "").Trim().Replace(" ", "").ToLowerInvariant();
        foreach (var (id, item) in refs)
        {
            var version = string.IsNullOrEmpty(item.VersionOverride) ? item.Version : item.VersionOverride;
            if (string.IsNullOrEmpty(version) && evaluation.IsTrue("ManagePackageVersionsCentrally")) version = central.GetValueOrDefault(id)?.Version;
            facts["ref/" + id] = Normalize(version);
        }
        foreach (var (id, item) in central) facts["central/" + id] = Normalize(item.Version);
        return facts;
    }

    public void CompareContext(string role, string config, string framework, string expectedProject, string actualProject, string baseline, string actual)
    {
        var e = Evaluate(baseline, expectedProject, config, framework);
        var a = Evaluate(actual, actualProject, config, framework);
        var prefix = $"{role}/{config}/{framework}";
        foreach (var key in managed)
        {
            if (!e.Properties.ContainsKey(key) || !a.Properties.ContainsKey(key)) throw new InvalidOperationException($"Missing evaluation for {prefix}/{key}");
            if (key == "PodNetCopyrightYear" && !Regex.IsMatch(e[key], @"\A[1-9][0-9]{3}\z")) throw new InvalidOperationException($"Invalid generated year for {prefix}");
            if (Paths.Contains(key) && key != "ArtifactsPath" && e[key].Length == 0) throw new InvalidOperationException($"Empty generated {prefix}/{key}");
            string Normalize(string value, string root, string project)
            {
                var s = value.Trim();
                if (Paths.Contains(key) && s.Length != 0)
                    return Files.Relative(root, Path.GetFullPath(s.Replace('\\', '/'), Path.GetDirectoryName(project)!)).TrimEnd('/');
                return key is "LangVersion" or "Nullable" or "ImplicitUsings" or "OutputType" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("false", StringComparison.OrdinalIgnoreCase) ? s.ToLowerInvariant() : s;
            }
            Compare($"{prefix}/{key}", Normalize(e[key], baseline, expectedProject), Normalize(a[key], actual, actualProject));
        }
        var er = IndexPackages(e.Items.PackageReference);
        var ar = IndexPackages(a.Items.PackageReference);
        var ef = PackageFacts(e, er);
        var af = PackageFacts(a, ar);
        foreach (var key in ef.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (key.StartsWith("central/", StringComparison.Ordinal) && ef.ContainsKey("ref/" + key[8..])) continue;
            Compare($"{prefix}/package/{key}", ef[key], af.GetValueOrDefault(key));
        }
        static string Privacy(PackageItem item) => item.PrivateAssets?.Trim().ToLowerInvariant() ?? "";
        foreach (var id in er.Keys.Order(StringComparer.OrdinalIgnoreCase))
            if (Privacy(er[id]) == "all" && ar.TryGetValue(id, out var item)) Compare($"{prefix}/package/private-assets/{id}", "all", Privacy(item));
        const string legacy = "PodNet.NuGet.Core";
        if (ar.ContainsKey(legacy)) Compare($"{prefix}/package/legacy/{legacy}", null, "present");
    }

    public void CompareWorkflow(string baseline, string actual)
    {
        var expected = Workflow.Extract(baseline);
        var found = Workflow.Extract(actual);
        if (expected.Count != 1) throw new InvalidOperationException("Expected one direct publishing action in the baseline");
        if (found.Count > 1) throw new InvalidOperationException("Ambiguous publishing action in repository");
        if (found.Count == 0) { Compare("workflow/pod-nugetizer", "present", null); return; }
        var e = expected[0];
        var a = found[0];
        Compare("workflow/ref", e.Ref, a.Ref);
        Compare("workflow/username", e.Username, a.Username);
        Compare("workflow/stages", e.Stages, a.Stages);
        Compare("workflow/trigger", e.Trigger, a.Trigger);
        foreach (var (key, value) in e.Permissions.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            Compare("workflow/permissions/" + key, value, a.Permissions.GetValueOrDefault(key) ?? a.Permissions.GetValueOrDefault("*"));
    }
}