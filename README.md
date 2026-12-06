# PodNet.Sdk

Shared MSBuild conventions for developing PodNet NuGet packages. This repository also retains the legacy [`PodNet.NuGet.Core`](https://www.nuget.org/packages/PodNet.NuGet.Core/) package; its package ID is unchanged.

Intended to be only used internally with `PodNet` packages. Source is available for reference only.

## PodNet.Sdk preview

`PodNet.Sdk` is a separate, additive MSBuild SDK package. It is not in the legacy solution or its tag-driven release path, and building it uses `Microsoft.NET.Sdk`, not itself. Existing `PodNet.NuGet.Core` consumers and packages are unchanged. The SDK is not yet published; do not add it as a `PackageReference` or combine its conventions with the legacy package during migration.

### Bootstrap and consume

1. Build the candidate with `dotnet pack sdk/PodNet.Sdk/PodNet.Sdk.csproj -c Release -o <local-feed>`. Configure the consumer's `NuGet.Config` with that local feed and nuget.org **before** opening or evaluating its projects. Map `PodNet.Sdk` to the local feed if other feeds may contain the same version. A new package version or a fresh `NUGET_PACKAGES` cache is necessary when testing changes to a locally built package with the same version.
2. Pin `"PodNet.Sdk": "0.1.0-preview.2"` under `msbuild-sdks` in the consumer's root `global.json`. Also select a .NET SDK supporting C# 15/net11.0; pin `MSTest.Sdk` separately when used.
3. In the repository-root `Directory.Build.props`, import `<Import Project="Sdk.props" Sdk="PodNet.Sdk" />` exactly once, before other shared settings. Set `<PodNetCopyrightYear>2026</PodNetCopyrightYear>` there and maintain it annually. In the root `Directory.Build.targets`, import `<Import Project="Sdk.targets" Sdk="PodNet.Sdk" />` exactly once. Do not replace `Microsoft.NET.Sdk` or `MSTest.Sdk` as the project SDK.
4. Opt each distributable project in with `<IsPackable>true</IsPackable>`; set its `Description` and `PackageTags`. Projects without that opt-in, including tests, are not packable. Put the package `README.md` at the root containing `Directory.Build.props`, or set `PodNetRepositoryRoot` explicitly if that file is not the repository root.

The early props default C# 15.0, nullable and implicit usings, artifacts output, portable PDBs, and non-packability. The late targets add packable-project defaults for MIT, symbols/source, documentation, author/company, `podnet-dev` repository URLs, and shared icon/sponsors/readme. Set explicit metadata and `RepositoryUrl` for repositories whose name differs from the project. `PodNetIncludeDefaultIcon`, `PodNetIncludeDefaultSponsorsFile`, and `PodNetIncludeDefaultReadmePath` can be set to `false` before the targets import when supplying custom assets. Explicit `Copyright` wins; otherwise it is derived solely from `PodNetCopyrightYear`, never from the clock.

Release packing validates that the consumer-owned `PodNetCopyrightYear` equals the current UTC year before generating a nuspec/package, even when `Copyright` is overridden. This check does not run for ordinary build or test. Packable projects must also provide `Description` and `PackageTags`.

### Reproducible builds

The SDK adds an exact, private `DotNet.ReproducibleBuilds` reference to consuming projects, including non-packable projects. Restore it from nuget.org (or an approved mirror). After restore, the package detects CI (including `CI=true`, `GITHUB_ACTIONS=true`, and `TF_BUILD=true`) and enables `ContinuousIntegrationBuild` there. Local builds retain local source paths by default. Set `ContinuousIntegrationBuild` explicitly in the project or via `-p:ContinuousIntegrationBuild=false` to override detection; the package's early props can override a value in `Directory.Build.props`. Portable PDBs remain the default for `.snupkg` packaging.

- With native Central Package Management (CPM), the SDK supplies its pin only if the consumer has no `PackageVersion` for `DotNet.ReproducibleBuilds`. A `PackageVersion` in `Directory.Packages.props` takes precedence, even when `VersionOverride` is disabled.
- An explicit `PackageReference` declared before the SDK targets import replaces the SDK reference. Set `PrivateAssets="all"` on it and supply its `Version` (non-CPM) or a matching `PackageVersion` in `Directory.Packages.props` (CPM).
- Set `PodNetUseReproducibleBuilds` to `false` before the targets import to disable only the SDK-provided reference.

The SDK's default version is maintained in `Sdk.targets` and tracked by `renovate.json`.

### Gate

From the repository root, use the .NET SDK selected by `global.json` and ensure nuget.org is reachable. Run `dotnet run --file tests/Gate2.cs -- --output-feed <existing-directory>`. The gate checks SDK resolution in an isolated feed and cache, restores with and without CPM, local and CI build settings, MSTest.Sdk 4.5.3 with MTP, package contents, invalid-year failures, and the legacy package. Omit `--output-feed` if you don't need the validated `.nupkg`; when supplied, the directory must exist and the gate will not overwrite the package.

CI runs the SDK gate, [template acceptance and drift checks](templates/README.md#validate-this-repository) on the resulting candidates, and the release self-test. None of these checks publishes packages.

### Release staging

The single `cd-nuget.yml` workflow stages and verifies releases. A `vMAJOR.MINOR.PATCH[-prerelease]` tag matching the generated SDK pin ships both packages; a newer tag ships only `PodNet.Templates` against the exact published SDK. A tag older than the pin is rejected. The version must advance beyond earlier releases, including existing `PodNet.Templates` versions on NuGet.org. `PodNet.NuGet.Core` is never staged.

Publishing is off unless the repository variable `PODNET_ENABLE_PUBLISH` is `true`. Before enabling it, confirm the NuGet policy covers both IDs and `cd-nuget.yml`. The workflow publishes the SDK first, verifies fresh NuGet.org resolution, then publishes Templates and creates one GitHub release. To recover a partial publish, rerun the same workflow while its original artifact is retained. It verifies existing public packages against that archive rather than repacking or overwriting packages. If the initial archive is missing, stop and investigate.

## Sponsorship

If you're using our work or like what you see, consider supporting us. Every bit counts. 🙏 [See here for more info.](src/PodNet.NuGet.Core/build/SPONSORS.md)