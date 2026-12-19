# Contributing to Hierarchy Harness

Thank you for your interest in contributing!

## Development Environment

- **OS**: Windows 10/11 x64
- **.NET**: .NET 10 SDK (see `global.json`)
- **Frontend**: Node.js LTS (20+) and npm
- **Runtime**: Microsoft Edge WebView2 Evergreen Runtime, Git for Windows

## Local Workflow

```powershell
# Run all .NET tests (live CLI/API smoke tests are skipped by default)
dotnet test HierarchyHarness.slnx

# Typecheck, test, and build the React UI
Push-Location src\Harness.Web
npm.cmd ci
npm.cmd test
npm.cmd run build
Pop-Location

# Verify Release build (warnings are treated as errors)
dotnet build src\Harness.App\Harness.App.csproj -c Release
```

## Coding Standards

- Follow `.editorconfig` and `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`).
- Keep security boundaries in `Harness.Core` strictly enforced: never trust identity fields from model output, never weaken permission defaults, and add regression tests for any security-sensitive change.
- Never commit secrets, personal paths, local machine logs, or live CLI transcripts.
- Keep `src/Harness.Web` clean of unused dependencies and make sure `npm.cmd run build` passes cleanly without TypeScript errors.

## Pull Request Checklist

- [ ] `dotnet test HierarchyHarness.slnx` passes with zero warnings/errors
- [ ] `npm.cmd test` and `npm.cmd run build` pass in `src/Harness.Web`
- [ ] `dotnet build src/Harness.App/Harness.App.csproj -c Release` succeeds
- [ ] New behavior is covered by unit or integration tests
- [ ] Documentation (`README.md`, `README.ru.md`, `docs/user-guide.md`) updated if user-facing behavior changed
