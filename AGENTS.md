# Repository guidance

- Keep changes small and remove superseded code. Comments should explain constraints the code cannot express, not narrate it.
- Use the exact .NET SDK from `global.json`, C# 15, and `.slnx`. Prefer file-based C# for small tools and MSTest for tests. Keep workflow YAML declarative; ask before adding a PowerShell exception. Format inline PowerShell across readable lines.
- Use process-local environments only. Whenever overriding `DOTNET_CLI_HOME`, set `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false` before running .NET, including in child processes and delegated tests. Never change user or machine PATH.
- Test against the actual packed SDK and template. Keep SDK bootstrap independent of the package under test. Validate both portable symbols and runnable tests when changing pack or framework defaults.
- PRs validate without credentials. Only a release tag on `main` triggers `cd-nuget.yml`. Ship Templates after its pinned SDK and drift tool can both resolve publicly. Do not tag, publish, or change remote settings without explicit authorization.