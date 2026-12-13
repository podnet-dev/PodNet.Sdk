# PodNet.Templates [![NuGet](https://img.shields.io/nuget/v/PodNet.Templates)](https://www.nuget.org/packages/PodNet.Templates/)
Custom .NET repository templates for PodNet packages. This is a template package, not a project dependency.

## Usage

Install with `dotnet new install PodNet.Templates`, or pass the path to a local `.nupkg` to test a candidate. Then run `dotnet new pod-nuget-repo --name Example --description "Example library" --packageTags "example library"`. The generated repository lives in `<output>/PodNet.Example`.

| Option | Required | Default |
|---|---|---|
| `--description` | Yes | — |
| `--packageTags` | Yes | — |
| `--sdkVersion` | No | See `dotnet new pod-nuget-repo --help` |
| `--targetFramework` | No | `net11.0` |

Use `--targetFramework netstandard2.0` for a single target or quote a list such as `--targetFramework 'net11.0;netstandard2.0'` for multiple targets. Source tests use the separate `PodNetTestTargetFramework` in `Directory.Build.props` and must target a runnable framework compatible with the library.

The generated `global.json` pins the .NET SDK without roll-forward, pins `PodNet.Sdk` and `MSTest.Sdk`, and selects Microsoft.Testing.Platform. The local tool manifest pins `PodNet.Templates.Drift`. For local candidates, configure a NuGet source containing the pinned packages before use. See the generated README for build and publishing guidance.

## Validate this repository

For existing repositories, see [semantic drift detection](../../docs/drift.md). It compares template-owned settings against a freshly instantiated baseline, without modifying the repository.

From the `PodNet.Sdk` repository root, follow the [integration test guide](../../tests/PodNet.IntegrationTests/README.md) to run MSTest acceptance and reuse the staged packages for [drift tests](../../docs/drift.md#ci-tests).

Acceptance installs the exact template package in a temporary hive and builds, tests and packs single- and multi-target generated repositories. It verifies private tooling references and symbols for each target framework. NuGet.org is required for dependencies.

Pull-request CI validates candidates built from the checkout. The root [release workflow](../../README.md#release-staging) owns tag routing and publishing for both packages.