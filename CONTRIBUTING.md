# Contributing to TokenScope

[← README](README.md) · [简体中文](README.zh-CN.md) · [Changelog](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

TokenScope is a Windows dashboard for local usage and quota data from OpenAI, Anthropic, Google and DeepSeek. For bugs, include the client, provider, time range and a synthetic example. Report vulnerabilities through the [security policy](SECURITY.md).

## Before opening a change

Use an issue or discussion for changes that introduce any of the following:

- A new provider or data source.
- A remote service, account system, telemetry backend, or LAN listener.
- A new dependency, plugin model, permission model, storage schema, or deployment mode.
- Changes to the exact-accounting contract or migration behavior.

Small bug fixes, documentation improvements, synthetic fixtures, accessibility improvements, and focused UI corrections can proceed directly.

## Project structure

```text
TokenScope.sln              Solution: Core, App, Cli, and executable specification projects
src/
  TokenScope.Core/          Collectors, accounting ledger, quota history, runway forecasting, OTLP receiver, storage
  TokenScope.App/           Windows tray host, native WPF Quick Look and floating bars, loopback dashboard and wwwroot assets
  TokenScope.Cli/           Read-only status and doctor commands on the zero-write diagnostic path
tests/
  TokenScope.Ui.Specs/      Node.js specs for web assets, bilingual UI, desktop contracts, and API smoke checks
  TokenScope.*Specs/        Executable C# harnesses: Specs, UsageSpecs, History.Specs, OtelSpecs, AnalyticsSpecs,
                            ReliabilitySpecs, App.Specs, ReviewSpecs
scripts/verify.ps1          Verification entry point (`focused`, `public-beta`, `full` profiles)
packaging/                  Portable assembly, installer, and source-snapshot contract checks
deployment/                 Launcher, autostart, and session-guard scripts
docs/                       Accuracy and data sources, architecture, collectors, signing and releases
```

## Development setup

Requirements:

- Windows 10 version 2004 or later, x64.
- The .NET 8 SDK selected by `global.json`.
- PowerShell 7 and Node.js 22 for the verification scripts.

Build the solution:

```powershell
dotnet restore TokenScope.sln --locked-mode --configfile NuGet.Config
dotnet build TokenScope.sln -c Release --no-restore
```

For a focused check, run `./scripts/verify.ps1 -Profile focused`. To reproduce the main Windows CI checks, run `./scripts/verify.ps1 -Profile public-beta`.

Run the application:

```powershell
dotnet run --project src/TokenScope.App/TokenScope.App.csproj
```

The specification projects are executable test harnesses rather than conventional test-adapter projects. Run the narrowest relevant harness after building, for example:

```powershell
dotnet run --project tests/TokenScope.Specs/TokenScope.Specs.csproj -c Release --no-build
dotnet run --project tests/TokenScope.UsageSpecs/TokenScope.UsageSpecs.csproj -c Release --no-build
```

### Verification quick reference

| Check | Command |
| --- | --- |
| Restore locked dependencies | `dotnet restore TokenScope.sln --locked-mode --configfile NuGet.Config` |
| Build Release | `dotnet build TokenScope.sln -c Release --no-restore` |
| Bilingual UI assets | `node --test tests/TokenScope.Ui.Specs/i18n-bilingual.spec.mjs` |
| Static UI and dashboard assets | `node tests/TokenScope.Ui.Specs/ui-static.spec.mjs` |
| Focused repository verification | `./scripts/verify.ps1 -Profile focused` |
| Main Windows CI checks | `./scripts/verify.ps1 -Profile public-beta` |

Accounting, history, OpenTelemetry, analytics, and reliability changes require their corresponding harnesses. Public release candidates require the repository's release verification path, packaging checks, and synthetic-data visual review.

Read-only CLI changes must preserve the `status`, `doctor`, `doctor --full`, and
`--data-dir` contract. Keep exit codes stable: `0` healthy, `1` degraded, `2`
unavailable or incompatible, and `64` invalid usage. A live non-empty WAL must
never be opened by the diagnostic path: metadata status is limited to the main
file header, and doctor modes fail closed until the database is quiescent.

## Engineering rules

- Preserve the separation between `local exact`, `estimated`, and `legacy_unknown`.
- Never write estimated values into the exact ledger.
- Use stable identifiers for accounting. Task titles and project labels can change.
- Deduplicate cumulative snapshots and forked histories using canonical source identity, not visible names.
- Fail conservatively on unknown schema fields or unavailable sources.
- Keep the full dashboard loopback-only and keep `4319` as a configurable OpenTelemetry default.
- Do not patch clients, inject code, extract cookies or store provider credentials.
- Keep message capture off by default. Document any derived titles or account information in [Privacy](PRIVACY.md).

## Tests and fixtures

- Add or update the narrowest test that demonstrates the behavior.
- Use generated or fully synthetic session data. Never commit a real `.codex` directory, JSONL transcript, database, screenshot, path, or task title.
- Keep fixtures small and document which accounting or parser condition they represent.
- For parser changes, include a schema-drift or unknown-field case.
- For UI changes, verify the browser dashboard plus affected native surfaces: tray, compact window, or overlay.
- Run a full regression only when a shared core contract, migration, release package, security boundary, or cross-module interface changes.
- Resource measurements must name the scenario and whether enforcement is
  enabled. Treat total-tree working set and private memory as independent
  evidence; use 120 MiB (`hidden`), 250 MiB (`compact`), and 650 MiB
  (`dashboard`) unless a review explicitly defines both custom limits.

## Release-candidate discipline

- Portable assembly starts only from a clean Git working tree and index. The
  build snapshot is reconstructed from the recorded revision's tracked blobs;
  local edits and untracked files are not release inputs.
- Regenerate third-party notices offline from the snapshotted tracked lock files
  and verified local package archives. Do not hand-edit generated notice text or
  substitute network discovery for the recorded dependency graph.
- A portable candidate must contain `TokenScope.Cli.exe` as well as the desktop
  application, license, notices, source manifest, SBOM, and provenance evidence.
- Source verification is not package, installation, signing, or publication
  evidence. Signing credentials, timestamping, and hosted release attestation
  remain external release controls and must not be inferred from a local build.

## Pull request checklist

- [ ] The change has a single clear user outcome.
- [ ] No real user data, credentials, access tokens, or identifying paths are included.
- [ ] Accuracy labels and provenance remain truthful.
- [ ] Relevant executable specification projects pass.
- [ ] User-facing behavior and documentation agree.
- [ ] Privacy, security, and release implications are described.
- [ ] New dependencies have verified licenses and are added to third-party notices.

## Compatibility

TokenScope is in public beta. Public interfaces and storage details may change, but migrations must preserve auditability and must not silently convert unknown history into exact data.

By contributing, you agree that your contribution is licensed under the repository's [Apache License 2.0](LICENSE) and that you will follow the [Code of Conduct](CODE_OF_CONDUCT.md).
