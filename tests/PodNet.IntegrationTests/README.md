# SDK and template integration tests

Run from the repository root with access to nuget.org and the exact .NET SDK pinned by the template's `--sdkVersion` default installed:

```text
dotnet test --project tests/PodNet.IntegrationTests/PodNet.IntegrationTests.csproj
```

Use `--list-tests` for discovery, `--filter 'TestCategory=SdkIntegration'` for the SDK and legacy package checks, or `--filter 'TestCategory=TemplateAcceptance'` for the template archive and generated repositories. Pass filters directly to `dotnet test` (no `--` separator). To combine discovery with a filter, spell out `--list-tests text` before `--filter`.

| Environment variable | Meaning |
| --- | --- |
| `PODNET_SDK_VERSION` | Exact SDK version; defaults to the SDK pin in `tests/consumer/global.json`. The generated repository must pin this exact version. |
| `PODNET_SDK_FEED` | Existing feed containing `PodNet.Sdk.<version>.nupkg`. The suite uses that package instead of packing the SDK from source and compares the resolved package hash. |
| `PODNET_TEMPLATE_PACKAGE` | Exact existing template `.nupkg` to install. Without it the suite packs the template once from a source copy seeded with build/editor debris to test exclusions. With it but without `PODNET_SDK_FEED`, template acceptance resolves the SDK from nuget.org only, in a fresh cache. |
| `PODNET_ARTIFACT_OUTPUT` | Optional output directory for locally packed SDK and template candidates. The suite does not overwrite existing packages. Consume the output only after the suite passes. |

## Pull request CI

The [SDK CI workflow](../../.github/workflows/sdk-ci.yml) runs the release self-test, stages both candidates in a new `PODNET_ARTIFACT_OUTPUT` directory, and runs the drift suite against those same packages. Locally, set `PODNET_ARTIFACT_OUTPUT` to a fresh directory before running the integration tests. On success, set `PODNET_DRIFT_TEMPLATE_PACKAGE` to the staged template `.nupkg` and `PODNET_DRIFT_SDK_FEED` to that directory, then run `dotnet test --project tests/PodNet.Templates.Drift.Tests/PodNet.Templates.Drift.Tests.csproj`.

## Release acceptance

After verifying the original staged artifacts, the [release workflow](../../.github/workflows/cd-nuget.yml) uses `--filter 'TestCategory=TemplateAcceptance'` with the staged `PODNET_TEMPLATE_PACKAGE` and the plan's `PODNET_SDK_VERSION`, including on reruns. It sets `PODNET_SDK_FEED` only for releases shipping the SDK; template-only releases resolve the exact SDK from nuget.org.