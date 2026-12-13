using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class WorkflowTests
{
    static List<Workflow.Call> Extract(string yaml)
    {
        using var workspace = new Workspace("podnet-yaml-");
        var folder = Directory.CreateDirectory(Path.Combine(workspace.Root, ".github", "workflows")).FullName;
        File.WriteAllText(Path.Combine(folder, "publish.yml"), yaml);
        return Workflow.Extract(workspace.Root);
    }

    static void Reject(string yaml, string message) =>
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => Extract(yaml)).Message, message, StringComparison.OrdinalIgnoreCase);

    static string Signature(Workflow.Call call) => System.Text.Json.JsonSerializer.Serialize(new
    {
        call.Ref, Permissions = call.Permissions.OrderBy(kv => kv.Key, StringComparer.Ordinal), call.Trigger, call.Username, call.Stages
    });

    [TestMethod]
    public void FlowAndBlockSyntaxPreservePermissionsActionAndUsername()
    {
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
        Assert.AreEqual("secrets.NUGET_USER", call.Username);
        Assert.AreEqual(Signature(Extract(block).Single()), Signature(call));
        const string pinnedRef = "podnet-dev/pod-nugetizer@8f23653fd6a32f5a1996d9a30c483695ab63657e";
        var implicitStages = Extract(block.Replace("podnet-dev/pod-nugetizer@v2", pinnedRef)).Single();
        Assert.AreEqual(pinnedRef, implicitStages.Ref);
        Assert.AreEqual("checkout setup test pack integration archive publish release", implicitStages.Stages);
        Assert.AreEqual("vars.NUGET_USER", Extract(flow.Replace("secrets.", "vars.")).Single().Username);
        Assert.AreEqual("literal:no", Extract(flow.Replace("'${{secrets.NUGET_USER}}'", "no")).Single().Username, "Plain scalar was coerced");
        Assert.AreEqual("write", Extract(block.Replace("{contents: write, id-token: write}", "write-all")).Single().Permissions["*"]);
    }

    [TestMethod]
    [DataRow("jobs: {}\njobs: {}\n", "duplicate")]
    [DataRow("jobs: {}\nextra: {<<: {x: y}}\n", "merge keys")]
    [DataRow("jobs: {}\n---\njobs: {}\n", "more than one")]
    public void UnsupportedYamlIsRejected(string yaml, string message) => Reject(yaml, message);

    const string Jobs = """
                jobs:
                    ci: {if: condition, strategy: {matrix: {}}, steps: [{uses: podnet-dev/pod-nugetizer@ci, with: {stages: test}}]}
                    cd: {steps: [{uses: podnet-dev/pod-nugetizer@v2, with: {stages: 'publish,pack pack'}}]}
                """;

    static Workflow.Call For(string on) => Extract("on: " + on + "\n" + Jobs).Single();

    [TestMethod]
    public void PublishingScopeStagesAndTriggersAreNormalized()
    {
        var baseline = For("{push: {tags: ['v*']}}");
        Assert.AreEqual("pack publish", baseline.Stages);
        foreach (var on in new[] { "push", "[push, workflow_dispatch]", "{release: {types: published}}", "{push: {branches: main}}" })
            Assert.AreNotEqual(baseline.Trigger, For(on).Trigger, "Trigger change not detected: " + on);
        Assert.AreEqual(For("{push: {branches: [dev, main]}}").Trigger, For("{push: {branches: [main, dev, main]}}").Trigger);
        Assert.AreEqual(For("[pull_request, workflow_dispatch]").Trigger, For("{workflow_dispatch:, pull_request: {}}").Trigger);
    }

    [TestMethod]
    [DataRow("{push: {tags: ['v*', '!v2']}}", "unsupported publishing filter")]
    [DataRow("{push: {tags: ['v*', 'v2']}}", "overlapping publishing globs")]
    [DataRow("{push: {paths: [docs]}}", "unsupported publishing event filters")]
    public void UnsupportedPublishingFiltersAreRejected(string on, string message) => Reject("on: " + on + "\n" + Jobs, message);

    [TestMethod]
    [DataRow("publish")]
    [DataRow("test ${{ inputs.extra }}")]
    [DataRow("TEST")]
    public void InvalidPublishingStagesAreRejected(string stages) =>
        Reject("on: push\n" + Jobs.Replace("publish,pack pack", stages), "invalid Nugetizer stages");

    [TestMethod]
    public void IndirectPublishingIsRejected() =>
        Reject("on: push\n" + Jobs.Replace("cd: {steps:", "cd: {needs: ci, steps:"), "indirect action execution");
}