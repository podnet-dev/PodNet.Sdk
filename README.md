# PodNet.Sdk

Build and release conventions for PodNet repositories: the `PodNet.Sdk` MSBuild SDK, the [`PodNet.Templates`](src/PodNet.Templates/README.md) package (`pod-nuget-repo`), and the [`PodNet.Templates.Drift`](docs/drift.md) .NET tool. The legacy `PodNet.NuGet.Core` package is no longer built here.

## Use and test

Generate new repositories with `pod-nuget-repo`. The generated `global.json` pins the SDKs; `.config/dotnet-tools.json` pins the drift tool. Run `dotnet tool restore` when you want to use it.

The weekly Renovate workflow uses a repository-scoped `RENOVATE_TOKEN` secret with permission to open update PRs (and update workflows if enabled). It does not automerge or change the two PodNet pins that determine a release.

For existing repositories, pin `PodNet.Sdk` under `msbuild-sdks` in `global.json`. Import its `Sdk.props` and `Sdk.targets` once each in root `Directory.Build.props` and `Directory.Build.targets`, respectively. Keep each project's own SDK; do not add `PodNet.Sdk` as a package reference. Set `PodNetCopyrightYear` to the current UTC year and opt distributable projects in with `IsPackable=true`, `Description`, and `PackageTags`. For local candidates, configure the feed before project evaluation and use a fresh package cache if reusing a version.

Open `PodNet.Sdk.slnx` for development. [PR CI](.github/workflows/sdk-ci.yml) runs the release self-test, integration suite, and drift tests against the same candidate packages. See the [test guide](tests/PodNet.IntegrationTests/README.md) for local staging and test commands.

## Release

- Tag a commit on `origin/main` as `vMAJOR.MINOR.PATCH[-prerelease]`. The version must advance beyond earlier release tags and public versions of the packages being shipped.
- `PodNet.Templates` always ships at the tag version. Its `global.json` pins `PodNet.Sdk`, and `.config/dotnet-tools.json` pins `PodNet.Templates.Drift`. A pin equal to the tag version ships that package; a lower pin must resolve exactly from NuGet.org; a higher pin is rejected.
- The [release workflow](.github/workflows/cd-nuget.yml) stages and verifies packages, runs template acceptance, and archives the packages plus `manifest.json` as `nuget-release`. It uses NuGet trusted publishing, verifies SDK and tool resolution before publishing Templates, then creates a GitHub release.
- Supply `PackageReleaseNotes` as plain text with bare HTTPS URLs (for example, https://github.com/podnet-dev/PodNet.Sdk/releases). NuGet Gallery links bare URLs but does not render Markdown in release notes. There is no default.

**Partial publish:** Do not rerun the workflow or repack. Download `nuget-release` from the original run, fetch full history and tags, and check out the original tag; its commit must be on `origin/main`. From the repository root, run `dotnet run --file tools/Release.cs -- verify <tag> <archive-directory>`, then `dotnet run --file tools/Release.cs -- publish <tag> <archive-directory>` with authorized `NUGET_API_KEY` and `GH_TOKEN` credentials. `publish` checks already-public packages against the archive before continuing. If the GitHub release already exists, inspect it and its assets instead of recreating it. Stop if the archive is missing or verification fails.

[Sponsorship](src/PodNet.Sdk/Sdk/SPONSORS.md)