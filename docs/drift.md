# PodNet.Templates.Drift

Run the installed .NET 11 tool as a separate process, from outside the repository being assessed:

```powershell
podnet-templates-drift --repo-path $repo --template-package $package
```

**Baseline.** `$package` is one trusted local `pod-nuget-repo` `.nupkg`, not an ID or glob. The detector compares the original `global.json` with the generated policy, then uses that policy for MSBuild evaluation in a temporary copy. It compares managed build and solution facts in Debug and Release for each evaluated library framework, plus publishing workflow policy. It does not build or verify package contents. Use `--sdk-feed` for a local `PodNet.Sdk` feed, `--sdk-version` to override the template's .NET SDK version, or `--primary-project` to select a `.csproj` inside the repository when inference is ambiguous.

**Exit and output.** Stdout is one JSON object (`schemaVersion: 1`) with the template package's SHA-256 when available, inferred inputs, and differences. Exit `0` means clean within the checks, `1` means drift, and `2` means unable to decide (including invalid arguments). On `2`, read `reason` and treat any differences as partial. Run `--help` on its own to print usage to stdout and exit `0` without assessing a repository. Failures before the detector starts are outside this contract.

**Trust.** Temporary copies, caches, and template hives are not a sandbox. Only assess trusted repositories, packages, feeds, and toolchains: MSBuild evaluation and template generation can execute code outside the copy, and SDK resolution may use the network. The detector does not install missing .NET SDKs.
