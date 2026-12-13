# PodNet.ProjectTemplate [![NuGet](https://img.shields.io/nuget/v/PodNet.ProjectTemplate)](https://www.nuget.org/packages/PodNet.ProjectTemplate/)
$PodNetPackageDescription$

## Development

Install the exact .NET SDK specified in `global.json` and make the pinned `PodNet.Sdk` available from a configured NuGet source. Add library code under `src` and tests under `tests`. Set `PodNetTestTargetFramework` in `Directory.Build.props` to a runnable framework compatible with the library's targets.

Run `dotnet build`, `dotnet test` after adding tests, and `dotnet pack -c Release` from the repository root. Keep `PodNetCopyrightYear` in `Directory.Build.props` set to the current UTC year for packing, and review the package metadata before publishing. When the pinned drift tool is available, run `dotnet tool restore` to install it locally.

## Publishing

The tag workflow uses the composite action in a job owned by this repository. Configure NuGet Trusted Publishing for the repository and workflow, set `NUGET_USER`, and ensure the pinned SDK and action are available before tagging. The workflow skips package integration tests; add them and the `integration` stage when the repository tests its packaged output.

## Contributing

Issues and pull requests are welcome.