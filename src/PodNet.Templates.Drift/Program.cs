using System.CommandLine;
using System.CommandLine.Help;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var repoPath = ValueOption("--repo-path", "Repository to assess.", required: true);
var templatePackage = ValueOption("--template-package", "Local template .nupkg to use as the baseline.", required: true);
var sdkFeed = ValueOption("--sdk-feed", "Local feed directory for PodNet.Sdk.");
var primaryProject = ValueOption("--primary-project", "Primary .csproj path, relative to or inside the repository.");
var sdkVersion = ValueOption("--sdk-version", "Override the baseline template's .NET SDK version.");
var command = new RootCommand("Compare a repository against a generated PodNet template.");
command.Options.Remove(command.Options.OfType<VersionOption>().Single());
command.Directives.Clear();
command.Options.Add(repoPath);
command.Options.Add(templatePackage);
command.Options.Add(sdkFeed);
command.Options.Add(primaryProject);
command.Options.Add(sdkVersion);

var parsed = command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
if (parsed.Errors.Count != 0)
    return Report(new DriftResult { Reason = string.Join(" ", parsed.Errors.Select(error => error.Message)) });
// The built-in help action suppresses parse errors, so allow it only on its own.
if (parsed.Action is HelpAction)
    return args.Length == 1 ? parsed.Invoke() : Report(new DriftResult { Reason = "Use --help on its own." });

var result = new DriftResult();
try
{
    Detect(result, parsed.GetRequiredValue(repoPath), parsed.GetRequiredValue(templatePackage),
        parsed.GetValue(sdkFeed), parsed.GetValue(primaryProject), parsed.GetValue(sdkVersion));
}
catch (Exception ex) { result.Reason = ex.Message; }
return Report(result);

static Option<string> ValueOption(string name, string description, bool required = false)
{
    var option = new Option<string>(name) { Description = description, Required = required, Arity = ArgumentArity.ExactlyOne };
    option.Validators.Add(value =>
    {
        if (value.IdentifierTokenCount > 1)
            value.AddError($"Option '{name}' may only be specified once.");
        if (value.Tokens.Any(token => string.IsNullOrWhiteSpace(token.Value) || token.Value.StartsWith("--", StringComparison.Ordinal)))
            value.AddError($"Option '{name}' requires a non-blank value that does not start with '--'.");
    });
    return option;
}

static int Report(DriftResult result)
{
    Console.WriteLine(JsonSerializer.Serialize(result, DriftResult.Json));
    return result.Status switch { "clean" => 0, "drift" => 1, _ => 2 };
}

static void Detect(DriftResult result, string repoPath, string templatePackage, string? sdkFeed, string? primaryProject, string? sdkVersion)
{
    var repo = Path.GetFullPath(repoPath);
    using var workspace = new Workspace("podnet-templates-drift-", sdkVersion, repo);
    var (package, hash) = workspace.SnapshotPackage(templatePackage);
    result.TemplateSha256 = hash;
    var requiredInputs = Workspace.ReadRequiredInputs(package);
    if (requiredInputs.Contains("sdkVersion") && sdkVersion == null)
        throw new InvalidOperationException("Template requires an explicit baseline --sdk-version");
    workspace.ConfigureFeed(sdkFeed);
    var actual = Path.Combine(workspace.Root, "actual");
    Files.CopyTree(repo, actual);
    if (Directory.EnumerateFiles(actual, "*", SearchOption.AllDirectories).Any(p => Path.GetFileName(p).Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase)))
        throw new InvalidOperationException("Repository NuGet.Config requires manual source review (unsupported)");
    workspace.Install(package);

    // Use generated policy for evaluation only, after recording drift against the original.
    var facts = new Facts(workspace, result.Deltas);
    var seed = workspace.Generate("DriftProbe", null, "DriftDescription", "DriftTag");
    var globalPath = Path.Combine(actual, "global.json");
    var policy = Files.ReadObject(Path.Combine(seed, "global.json"));
    var original = File.Exists(globalPath) ? Files.ReadObject(globalPath) : new JsonObject();
    facts.CompareGlobal(policy, original);
    if (Directory.EnumerateFiles(actual, "global.json", SearchOption.AllDirectories).Any(p => !p.Equals(globalPath, Files.PathComparison)))
        throw new InvalidOperationException("Nested global.json unsupported");
    var evaluationGlobal = (JsonObject)original.DeepClone();
    foreach (var key in new[] { "sdk", "msbuild-sdks", "test" })
    {
        if (policy[key] is not JsonObject section) continue;
        var merged = key == "msbuild-sdks" && original[key] is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
        foreach (var (member, value) in section) merged[member] = value?.DeepClone();
        evaluationGlobal[key] = merged;
    }
    File.WriteAllText(globalPath, evaluationGlobal.ToJsonString());

    string primary;
    var confidence = "inferred";
    if (primaryProject != null)
    {
        var path = Path.GetFullPath(primaryProject, repo);
        if (!Files.Inside(repo, path) || !Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("--primary-project must name a csproj inside the repository");
        primary = Path.GetFullPath(Files.Relative(repo, path), actual);
        if (!File.Exists(primary)) throw new FileNotFoundException("Primary project not found in copied repository", primaryProject);
        confidence = "explicit";
    }
    else
    {
        var projects = Files.Find(actual, ".csproj").Where(p => Facts.InRole(actual, p, "src")).ToArray();
        if (projects.Length > 1) projects = projects.Where(p => facts.Evaluate(actual, p, "Release").IsTrue("IsPackable")).ToArray();
        if (projects.Length != 1) throw new InvalidOperationException("Ambiguous or missing primary project; specify --primary-project");
        primary = projects[0];
    }
    result.Inference.Primary = new(Files.Relative(actual, primary), confidence);
    var props = facts.Evaluate(actual, primary, "Release");
    var id = props["PackageId"].Length != 0 ? props["PackageId"] : props["MSBuildProjectName"];
    var name = id.StartsWith("PodNet.", StringComparison.Ordinal) ? id[7..] : id;
    if (!Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")) throw new InvalidOperationException("Unsupported evaluated package name");
    var seedProps = facts.Evaluate(seed, facts.GeneratedRoles(seed).Library, "Release");

    string Infer(string key, string property, string marker)
    {
        var pattern = seedProps[property];
        var value = props[property];
        var pieces = pattern.Split(marker, StringSplitOptions.None);
        if (pieces.Length == 1 && value == pattern) return "";
        if (pieces.Length == 2 && value.StartsWith(pieces[0], StringComparison.Ordinal) && value.EndsWith(pieces[1], StringComparison.Ordinal) &&
            value.Length >= pieces[0].Length + pieces[1].Length)
            return value.Substring(pieces[0].Length, value.Length - pieces[0].Length - pieces[1].Length);
        if (!requiredInputs.Contains(key))
        {
            var defaults = workspace.Generate(name, null, key == "description" ? null : "DriftDescription", key == "packageTags" ? null : "DriftTag");
            if (value == facts.Evaluate(defaults, facts.GeneratedRoles(defaults).Library, "Release")[property]) return "";
        }
        throw new InvalidOperationException($"Unrecognized template default for {key}");
    }

    var description = Infer("description", "Description", "DriftDescription");
    var packageTags = Infer("packageTags", "PackageTags", "DriftTag");
    result.Inference.Inputs = new(name, description, packageTags, "evaluated");
    var members = facts.SolutionMembers(actual);
    var baselines = new Dictionary<string, (string Root, string Library, string Test, HashSet<string> Members)>(StringComparer.OrdinalIgnoreCase);
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var frameworks = new Dictionary<string, string[]>();
    result.Inference.Frameworks = frameworks;
    foreach (var config in new[] { "Debug", "Release" })
    {
        var outer = facts.Evaluate(actual, primary, config);
        var declaredTfms = Facts.Frameworks(outer);
        var tfms = declaredTfms.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        frameworks[config] = tfms;
        var baselineKey = string.Join(';', declaredTfms);
        if (!baselines.TryGetValue(baselineKey, out var baseline))
        {
            var root = workspace.Generate(name, baselineKey, description, packageTags);
            var roles = facts.GeneratedRoles(root);
            baselines[baselineKey] = baseline = (root, roles.Library, roles.Test, facts.SolutionMembers(root));
        }
        var generated = facts.Evaluate(baseline.Root, baseline.Library, config);
        if (!tfms.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Facts.Frameworks(generated)) ||
            (outer["TargetFrameworks"].Length != 0) != (generated["TargetFrameworks"].Length != 0))
            throw new InvalidOperationException("Generated library did not adopt targetFramework");

        foreach (var tfm in tfms)
        {
            var bp = facts.Evaluate(baseline.Root, baseline.Library, config, tfm);
            var rp = facts.Evaluate(actual, primary, config, tfm);
            foreach (var key in new[] { "Description", "PackageTags", "PackageId" })
                if (bp[key] != rp[key]) throw new InvalidOperationException($"Inferred template inputs do not reproduce {key} for {config}/{tfm}");

            foreach (var (role, expected) in new[] { ("library", baseline.Library), ("test", baseline.Test) })
            {
                var rel = Files.Relative(baseline.Root, expected);
                if (!baseline.Members.Contains(rel)) throw new InvalidOperationException($"Missing generated solution member: {rel}");
                var project = role == "library" ? primary : facts.ResolveTest(actual, rel, primary);
                var actualRel = Files.Relative(actual, project);
                var exists = File.Exists(project);
                if (seen.Add("member/" + role))
                {
                    if (!members.Contains(actualRel)) facts.Compare("solution/" + role, actualRel, null);
                    if (!exists) facts.Compare("project/" + role, actualRel, null);
                }
                if (!exists) continue;
                var expectedTfms = role == "library" ? [tfm] : Facts.Frameworks(facts.Evaluate(baseline.Root, expected, config));
                var actualTfms = role == "library" ? tfms : Facts.Frameworks(facts.Evaluate(actual, project, config));
                foreach (var f in expectedTfms)
                {
                    var key = $"{role}/{config}/{f}";
                    if (!seen.Add(key)) continue;
                    if (!actualTfms.Contains(f, StringComparer.OrdinalIgnoreCase)) { facts.Compare(key + "/framework", f, null); continue; }
                    facts.CompareContext(role, config, f, expected, project, baseline.Root, actual);
                    if (role == "test" && facts.Evaluate(baseline.Root, expected, config, f).References(baseline.Library))
                        facts.Compare(key + "/references-library", true, facts.Evaluate(actual, project, config, f).References(primary));
                }
            }
        }
        if (config == "Release") facts.CompareWorkflow(baseline.Root, actual);
    }
}