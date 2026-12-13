using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

static class Workflow
{
    public sealed record Call(string Ref, IReadOnlyDictionary<string, string> Permissions, string Trigger, string? Username, string Stages);
    static readonly string[] Pipeline = "checkout setup test pack integration archive publish release".Split(' ');
    static Exception Unsupported(string message) => new InvalidDataException(message);

    static Dictionary<string, YamlNode> Mapping(YamlNode? node)
    {
        if (node is not YamlMappingNode map) throw Unsupported("expected YAML mapping");
        var result = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        foreach (var (key, value) in map.Children)
        {
            var name = Scalar(key);
            if (name == "<<" || !result.TryAdd(name, value))
                throw Unsupported("duplicate keys or merge keys unsupported");
        }
        return result;
    }

    static string Scalar(YamlNode node) => node is YamlScalarNode value ? value.Value ?? "" : throw Unsupported("expected YAML scalar");
    static Dictionary<string, YamlNode> OptionalMap(Dictionary<string, YamlNode> scope, string key) =>
        scope.TryGetValue(key, out var value) ? Mapping(value) : new(StringComparer.Ordinal);

    static void Validate(YamlNode node, HashSet<YamlNode> active, HashSet<YamlNode> visited)
    {
        if (visited.Contains(node)) return;
        if (!active.Add(node)) throw Unsupported("cyclic YAML alias unsupported");
        if (node is YamlMappingNode)
            foreach (var value in Mapping(node).Values) Validate(value, active, visited);
        else if (node is YamlSequenceNode sequence)
            foreach (var value in sequence) Validate(value, active, visited);
        active.Remove(node);
        visited.Add(node);
    }

    static string? Username(YamlNode? node, Dictionary<string, YamlNode> env)
    {
        if (node == null) return null;
        var value = Scalar(node);
        var match = Regex.Match(value, @"\A\$\{\{\s*(vars|secrets|env)\.([\w]+)\s*\}\}\z");
        if (match.Success)
        {
            var scope = match.Groups[1].Value;
            var name = match.Groups[2].Value;
            return scope == "env" && env.TryGetValue(name, out var resolved) ? Username(resolved, []) : scope + "." + name;
        }
        if (value.Contains("${{", StringComparison.Ordinal)) throw Unsupported("unsupported NuGet username expression");
        return "literal:" + value;
    }

    static string[] StageFlags(string value)
    {
        var flags = Regex.Split(value, @"[,\s]+").Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (flags.Count == 0 || flags.Except(Pipeline).Any() ||
            (flags.Overlaps(["integration", "archive", "publish"]) && !flags.Contains("pack")) ||
            (flags.Contains("release") && !flags.Contains("publish"))) throw Unsupported("unsupported or invalid Nugetizer stages");
        return Pipeline.Where(flags.Contains).ToArray();
    }

    static string Trigger(YamlNode? node)
    {
        var events = node switch
        {
            YamlSequenceNode sequence => sequence.Children.Select(Scalar).Distinct().ToDictionary(s => s, _ => (YamlNode)new YamlScalarNode("")),
            YamlScalarNode scalar => new Dictionary<string, YamlNode> { [Scalar(scalar)] = new YamlScalarNode("") },
            _ => Mapping(node)
        };
        List<string> parts = [];
        foreach (var (name, options) in events.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (name is not ("push" or "release" or "workflow_dispatch" or "pull_request"))
                throw Unsupported("unsupported publishing event: " + name);
            if ((options is YamlScalarNode && Scalar(options) == "") || options is YamlMappingNode { Children.Count: 0 })
            {
                parts.Add(name);
                continue;
            }
            var filters = Mapping(options);
            string[] allowed = name switch { "push" => ["tags", "branches"], "release" => ["types"], _ => [] };
            if (filters.Keys.Except(allowed).Any()) throw Unsupported("unsupported publishing event filters: " + name);
            foreach (var (key, entries) in filters.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                IEnumerable<YamlNode> nodes = entries is YamlSequenceNode list ? list.Children : [entries];
                var patterns = nodes.Select(Scalar).Distinct().Order(StringComparer.Ordinal).ToArray();
                var pattern = key == "types" ? @"\A[a-z_]+\z" : @"\A(?:[A-Za-z0-9_./*\-]|\[0-9\]\+)+\z";
                if (patterns.Length == 0 || patterns.Any(s => !Regex.IsMatch(s, pattern))) throw Unsupported("unsupported publishing filter: " + key);
                if (patterns.Length > 1 && patterns.Any(s => s.Contains('*') || s.Contains('['))) throw Unsupported("overlapping publishing globs unsupported");
                parts.Add(name + "." + key + ":" + string.Join(',', patterns));
            }
        }
        if (parts.Count == 0) throw Unsupported("missing publishing trigger");
        return string.Join(';', parts);
    }

    public static List<Call> Extract(string root)
    {
        List<Call> calls = [];
        var folder = Path.Combine(root, ".github", "workflows");
        if (!Directory.Exists(folder)) return calls;
        foreach (var path in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".yml" or ".yaml")) continue;
            try
            {
                using var reader = File.OpenText(path);
                var stream = new YamlStream();
                stream.Load(reader);
                var document = stream.Documents.Single().RootNode;
                Validate(document, new(ReferenceEqualityComparer.Instance), new(ReferenceEqualityComparer.Instance));
                calls.AddRange(ExtractCalls(Mapping(document)));
            }
            catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
            {
                throw Unsupported($"Workflow {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        return calls;
    }

    static IEnumerable<Call> ExtractCalls(Dictionary<string, YamlNode> doc)
    {
        foreach (var jobNode in Mapping(doc.GetValueOrDefault("jobs")).Values)
        {
            var job = Mapping(jobNode);
            if (!job.TryGetValue("steps", out var stepNodes)) continue;
            if (stepNodes is not YamlSequenceNode steps) throw Unsupported("expected job steps sequence");
            foreach (var stepNode in steps)
            {
                var step = Mapping(stepNode);
                if (!step.TryGetValue("uses", out var uses)) continue;
                var actionRef = Scalar(uses).Split('@', 2);
                var action = actionRef[0].ToLowerInvariant();
                if (action is not ("podnet-dev/pod-nugetizer" or "podnet-hungary/pod-nugetizer")) continue;
                var inputs = OptionalMap(step, "with");
                var stages = inputs.TryGetValue("stages", out var flags) ? StageFlags(Scalar(flags)) : Pipeline;
                if (!stages.Contains("publish")) continue;
                if (actionRef.Length != 2 || actionRef[1].Length == 0 ||
                    job.ContainsKey("if") || step.ContainsKey("if") ||
                    job.ContainsKey("continue-on-error") || step.ContainsKey("continue-on-error") ||
                    job.ContainsKey("strategy") || job.ContainsKey("needs")) throw Unsupported("conditional or indirect action execution unsupported");
                var env = OptionalMap(doc, "env");
                foreach (var scope in new[] { job, step })
                    foreach (var (key, value) in OptionalMap(scope, "env")) env[key] = value;
                var permissions = job.TryGetValue("permissions", out var jobPermissions) ? jobPermissions : doc.GetValueOrDefault("permissions");
                var levels = permissions switch
                {
                    null => [],
                    YamlScalarNode when Scalar(permissions) is "read-all" or "write-all" => new Dictionary<string, string> { ["*"] = Scalar(permissions).Split('-')[0] },
                    _ => Mapping(permissions).ToDictionary(kv => kv.Key, kv => Scalar(kv.Value))
                };
                if (levels.Values.Any(v => v is not ("read" or "write" or "none"))) throw Unsupported("unknown permission level");
                var user = inputs.GetValueOrDefault("nuget-user");
                if (user == null || Scalar(user).Length == 0) user = env.GetValueOrDefault("NUGET_USER");
                yield return new Call(action + "@" + actionRef[1], levels, Trigger(doc.GetValueOrDefault("on")), Username(user, env), string.Join(' ', stages));
            }
        }
    }
}