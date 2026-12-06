# PodNet.Templates [![NuGet](https://img.shields.io/nuget/v/PodNet.Templates)](https://www.nuget.org/packages/PodNet.Templates/)
Custom .NET repository templates for PodNet packages. This is a template package, not a project dependency.

## Usage

Install the actual candidate `.nupkg` with `dotnet new install <path-to-PodNet.Templates.nupkg>`, then run `dotnet new pod-nuget-repo --name Example --description "Example library" --packageTags "example library"`. The generated repository lives in `<output>/PodNet.Example`.

| Option | Required | Default |
|---|---|---|
| `--description` | Yes | — |
| `--packageTags` | Yes | — |
| `--sdkVersion` | No | `11.0.100` |
| `--targetFramework` | No | `net11.0` |

The library framework can be `netstandard2.0`; source tests run on `net11.0`. The generated `global.json` pins `PodNet.Sdk` 0.1.0-preview.2, `MSTest.Sdk` 4.5.3 and Microsoft.Testing.Platform. The shared SDK supplies C# 15 (there is no `--langVersion` option) and a private, exact `DotNet.ReproducibleBuilds` 2.0.5 reference for reproducible builds. Add real tests before relying on the test stage.

The SDK is not yet published. Configure a NuGet source containing the candidate before evaluating generated projects. Do not tag or publish generated repositories until the SDK and composite action release gates are complete. Update the generated copyright year annually. The generated README has build and publishing guidance.

## Validate this repository

For existing repositories, see [semantic drift detection](docs/drift.md). It compares template-owned settings against a freshly instantiated baseline, without modifying the repository.

From the `PodNet.Sdk` repository root, use the SDK selected by `global.json` and run these commands in order. Replace the placeholders with actual paths.

1. `dotnet run --file tests/Gate2.cs -- --output-feed <existing-sdk-feed>`
2. `dotnet run --file templates/tests/Acceptance.cs -- --sdk-feed <existing-sdk-feed> --output-feed <template-feed>`
3. `dotnet run --file templates/tools/drift/Probe.cs -- --template-package <path-to-validated-template.nupkg> --sdk-feed <existing-sdk-feed>`

Acceptance packs from an isolated copy without depending on the unpublished SDK, installs the exact package in a temporary template hive, and builds, tests and packs two generated repositories. It verifies the private, exact tooling reference in the restore graphs and the library PDB in the `.snupkg`. Neither the tooling nor the SDK may appear as a nuspec dependency. Probe requires the exact `.nupkg` written to the template feed, not the directory itself. NuGet.org is required for dependencies.

Pull-request CI validates candidates built from the checkout. The root [release workflow](../README.md#release-staging) owns tag routing and publishing for both packages.