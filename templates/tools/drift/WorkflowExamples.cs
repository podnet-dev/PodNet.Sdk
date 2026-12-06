static class WorkflowExamples
{
    public static void Run()
    {
        using var workspace = new Workspace("podnet-yaml-", null);
        var folder = Files.Folder(Path.Combine(workspace.Root, ".github", "workflows"));
        var workflow = Path.Combine(folder, "publish.yml");
        List<Workflow.Call> Extract(string yaml)
        {
            File.WriteAllText(workflow, yaml);
            return Workflow.Extract(workspace.Root);
        }
        void Reject(string yaml, string message)
        {
            try { Extract(yaml); }
            catch (InvalidDataException ex) when (ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
            throw new InvalidOperationException("Expected YAML rejection: " + message);
        }
        static string Signature(Workflow.Call call) => System.Text.Json.JsonSerializer.Serialize(new
        {
            call.Ref, Permissions = call.Permissions.OrderBy(kv => kv.Key, StringComparer.Ordinal), call.Trigger, call.Username, call.Stages
        });
        static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        const string block = """
            on: {push: {tags: ['v[0-9]+.[0-9]+.[0-9]+*']}}
            jobs:
              publish:
                permissions: {contents: write, id-token: write}
                steps:
                  - uses: podnet-dev/pod-nugetizer@v2
                    env: {NUGET_USER: '${{ secrets.NUGET_USER }}'}
            """;
        const string flow = """
            'on':
              push:
                tags: 'v[0-9]+.[0-9]+.[0-9]+*'
            permissions: {id-token: write, contents: write}
            jobs: {renamed: {steps: [{uses: actions/checkout@v5}, {with: {nuget-user: '${{secrets.NUGET_USER}}'}, uses: podnet-dev/pod-nugetizer@v2}]}}
            """;
        var call = Extract(flow).Single();
        Assert(call.Username == "secrets.NUGET_USER" && Signature(call) == Signature(Extract(block).Single()), "Flow/block or username equivalence failed");
        Assert(Extract(flow.Replace("secrets.", "vars.")).Single().Username == "vars.NUGET_USER", "Username source change not detected");
        Assert(Extract(flow.Replace("'${{secrets.NUGET_USER}}'", "no")).Single().Username == "literal:no", "Plain scalar was coerced");
        Assert(Extract(block.Replace("{contents: write, id-token: write}", "write-all")).Single().Permissions["*"] == "write", "Permission shorthand not recognized");
        Console.WriteLine("PASS YAML flow/block, permissions, and username equivalence");

        Reject("jobs: {}\njobs: {}\n", "duplicate");
        Reject("jobs: {}\nextra: {<<: {x: y}}\n", "merge keys");
        Reject("jobs: {}\n---\njobs: {}\n", "more than one");
        Console.WriteLine("PASS YAML duplicate, merge, and multiple-document rejection");

        const string jobs = """
            jobs:
              ci: {if: condition, strategy: {matrix: {}}, steps: [{uses: podnet-dev/pod-nugetizer@ci, with: {stages: test}}]}
              cd: {steps: [{uses: podnet-dev/pod-nugetizer@v2, with: {stages: 'publish,pack pack'}}]}
            """;
        Workflow.Call For(string on) => Extract("on: " + on + "\n" + jobs).Single();
        var baseline = For("{push: {tags: ['v*']}}");
        Assert(baseline.Stages == "pack publish", "Publishing stages or nonpublishing job not normalized");
        foreach (var on in new[] { "push", "[push, workflow_dispatch]", "{release: {types: published}}", "{push: {branches: main}}" })
            Assert(For(on).Trigger != baseline.Trigger, "Trigger change not detected: " + on);
        Assert(For("{push: {branches: [main, dev, main]}}").Trigger == For("{push: {branches: [dev, main]}}").Trigger, "Literal alternatives not normalized");
        Assert(For("{workflow_dispatch:, pull_request: {}}").Trigger == For("[pull_request, workflow_dispatch]").Trigger, "Bare events not normalized");
        Reject("on: {push: {tags: ['v*', '!v2']}}\n" + jobs, "unsupported publishing filter");
        Reject("on: {push: {tags: ['v*', 'v2']}}\n" + jobs, "overlapping publishing globs");
        Reject("on: {push: {paths: [docs]}}\n" + jobs, "unsupported publishing event filters");
        foreach (var stages in new[] { "publish", "test ${{ inputs.extra }}", "TEST" })
            Reject("on: push\n" + jobs.Replace("publish,pack pack", stages), "invalid Nugetizer stages");
        Reject("on: push\n" + jobs.Replace("cd: {steps:", "cd: {needs: ci, steps:"), "indirect action execution");
        Console.WriteLine("PASS YAML publishing scope, stage flags, and trigger filters");
    }
}