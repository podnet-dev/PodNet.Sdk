# PodNet.Templates.Drift

Run the `podnet-templates-drift` .NET tool as a **separate process**. It writes one JSON object to stdout. `schemaVersion: 1` includes the SHA-256 of the exact package installed, inferred inputs and their basis, and `{fact, expected, actual}` differences. Exit **0** means clean within the checks below, **1** means drift, **2** means unable to decide. On 2, `reason` explains why; any accumulated deltas are partial, not a completed assessment. SDK launcher, build, or dependency-restore failures before the detector starts are not part of this contract.

## CI tests

Run from the `PodNet.Sdk` root with its `global.json`-selected .NET SDK and Microsoft.Testing.Platform runner. Both drift projects use `$(PodNetToolTargetFramework)` from the root `Directory.Build.props`. If that property is missing in a checkout, append `-p:PodNetToolTargetFramework=net11.0` to the test and tool pack commands. No tool pack or install is required to run tests. The release solution still only produces the SDK and template packages.

The [integration test guide](../tests/PodNet.IntegrationTests/README.md#pull-request-ci) shows how to stage candidates and run drift tests against the exact same packages without repacking.

`PODNET_DRIFT_TEMPLATE_PACKAGE` must name one modernized template `.nupkg`; if unset, the `TemplatePackage` cases are inconclusive. `PODNET_DRIFT_SDK_FEED` optionally points to a local SDK package feed; set it in CI to exercise the candidate SDK. `PODNET_DRIFT_SDK_VERSION` and `PODNET_DRIFT_TARGET_FRAMEWORK` optionally override the generated fixture's SDK package version and library framework; both default to the template's values. To run only tests that do not need candidate packages, add `--filter 'TestCategory!=TemplatePackage'`.

Cache the normal NuGet global packages directory for the tool/test project restore (`dotnet nuget locals global-packages --list`). These are ordinary projects; no file-based app cache, Native AOT toolchain, or AOT cache is needed. The detector and integration fixtures use fresh scratch NuGet/CLI caches and template hives to avoid reusing another candidate's packages. Keep nuget.org reachable for SDK dependencies; do not cache those per-run workspaces.

## Optional local pack and install

From the same root, use a fresh directory outside the assessed repository for `$stage`. This installs to a local tool directory without modifying a tool manifest or publishing a package.

```powershell
dotnet pack ./src/PodNet.Templates.Drift/PodNet.Templates.Drift.csproj -c Release -o "$stage/tool-feed"
dotnet tool install --tool-path "$stage/tools" --source "$stage/tool-feed" PodNet.Templates.Drift --version 0.1.0
$command = if ($IsWindows) {
	"$stage/tools/podnet-templates-drift.exe"
} else {
	"$stage/tools/podnet-templates-drift"
}
& $command --repo-path $repo --template-package $package --sdk-feed $feed
$exitCode = $LASTEXITCODE
```

Use the .NET 11 runtime for the tool and the .NET SDK allowed by the **baseline** `global.json` for evaluation. Run outside the assessed repository. `$package` is one local `.nupkg`, **not** a directory, package ID or glob. Older manifests requiring `langVersion`, legacy `.sln`, or reusable publishing workflows are unsupported. `--sdk-feed` is an optional local NuGet source for `PodNet.Sdk`; nuget.org remains available for other SDKs. `--sdk-version` is an optional **caller-chosen baseline input**, not the assessed repository's pin. Omit it for package defaults. `--primary-project` takes a path relative to the assessed repository or an absolute project path inside it.

## Comparison boundary

* `Workspace.cs` copies inputs excluding `.git`, `.nuget`, `.vs`, `node_modules`, `artifacts`, `bin`, `obj`, `TestResults`. Links encountered in the copy are rejected. It installs a hashed snapshot of the local package in a fresh template hive, checks for a unique `pod-nuget-repo` manifest, and rejects post-actions and split manifests. The CLI runs from scratch storage, not the source repository.
* A marker generation discovers the `.csproj` files and how template text wraps description/tags. Primary selection uses a unique `src` project or unique Release-packable `src` candidate. Name comes from evaluated package ID (project name fallback), removing one leading `PodNet.`. Real generation uses `-n`, `-o`, `--targetFramework`, description/tags when nonempty, and optional `--sdkVersion`. No language version is guessed. Input inference uses the outer Release evaluation; configuration-dependent package names/metadata are outside the contract.
* `Program.cs` compares generated global.json leaf values **before** applying the generated SDK/test policy to the temporary evaluation copy. Thus a wrong or unavailable actual pin (including `global.msbuild-sdks.PodNet.Sdk`) is reported independently and does not prevent comparison or create secondary SDK-default differences. This diagnoses policy differences, not whether the original pin builds. JSON array policies, nested global.json, repo-specific NuGet.Config, and ambiguous solutions are unsupported.
* Seed and omission checks use the template's default framework. For comparison, one baseline is generated per distinct evaluated library framework in Debug and Release; the test may have its own fixed framework. No build, test or restore target runs. SDK resolution itself may download packages.
* Solution membership follows the managed projects, not folder names. If the generated test path is absent, a moved project must be a Debug-runnable, non-integration `.csproj` and uniquely match by filename or evaluated reference to the primary library. Multiple matches or runnable projects with no matching evidence give `unable`; no runnable candidates gives missing-project drift. The selected test's generated library reference is checked per configuration/framework. This identifies roles, not whether CI discovers or executes them.
* Managed build facts are listed in `Facts.Managed`. Output paths are relative to each tree. Package IDs are case insensitive. Referenced requirements compare effective `VersionOverride`, inline `Version`, then active central `PackageVersion`; moving an unchanged requirement to central package management is not drift. Unreferenced baseline central requirements are also checked. Versions are declaration strings, not resolved versions: `1.0` and `[1.0]` differ. For references that are private in the baseline, `package/private-assets/<id>` checks evaluated `PrivateAssets=all`, ignoring case and surrounding whitespace. `package/legacy/PodNet.NuGet.Core` flags an evaluated legacy reference in a compared library or test context even if it is absent from the baseline. A central version entry alone is not a reference. There is no transitive resolution, full range equivalence, general package asset comparison or arbitrary XML comparison. Unknown duplicate item identities fail closed.
* Build comparisons cover evaluated values, including year, package metadata, symbol settings and effective output directories, not the presence of a particular import. An omitted declaration with the same effective default is not drift. Packed file contents, CI-only settings outside the evaluation environment and actual build outputs are not verified.
* `Workflow.cs` compares the publishing call's owner/ref, baseline permission entries, username source and stage flags. Nugetizer executes a fixed pipeline: token order and repeats do not reorder execution. A valid nonpublishing validation call is ignored even in a conditional or matrix job. Dynamic/invalid stages, multiple publishing calls, publishing conditions/dependencies/matrices, duplicate or merge keys, multi-document YAML and complex usernames are unsupported.
	Omitted `stages` are compared as the full pipeline, including the integration discovery stage; the tool does not determine whether the action would discover integration tests.
* The publishing workflow's `on` is compared separately: push tag filters (including `v[0-9]+.[0-9]+.[0-9]+*`), branch filters, release activity types, and bare `workflow_dispatch`/`pull_request` events. Quoting, block/flow style, repeated patterns and reordering literal alternatives do not change the result. Multiple distinct alternatives involving globs, negative patterns, path filters and complex expressions give `unable`; there is no general glob-equivalence solver. Other action inputs, step side effects and effective repository permissions are outside scope.

**Trust boundary:** only run on trusted repositories, template packages, feeds, toolchains, and environments. This is temporary-copy isolation, **not a sandbox**: MSBuild imports/property functions, template generators, and SDK resolvers are executable and may reference locations outside the copy. Use a clean temporary directory outside assessed trees and free of inherited MSBuild/global.json customizations. No promise of offline operation; use a disposable machine for stronger isolation. Handwritten imports relying on excluded outputs or sibling repos are unsupported. The tool does not install missing .NET SDKs.

`PodNet.Templates.Drift.Tests` mutates only temporary fixtures. The package tests run the built detector in a separate process and check that the assessed tree is unchanged. Consume the detector's exit code and JSON together; retain the package hash and input paths with the report.
