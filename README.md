# Hierarchy Harness

**English** | [Русский](README.ru.md) | [User Guide (RU)](docs/user-guide.md)

Step-by-step walkthrough with screenshots (a real run of a six-agent team on Codex, Claude, Kimi and GLM): [Быстрый старт (RU)](README.ru.md#быстрый-старт-команда-из-шести-агентов).

A local Windows desktop application for building, running, and auditing **hierarchical AI agent teams** (manager → subordinates) with strict context isolation, fine-grained file/Git permissions, an approval queue, point-in-time file backups, an MCP tool broker, an AppContainer command sandbox, and local scheduling.

> **Status:** `0.4.0` (preview). Runs locally on Windows 10/11 x64 using SQLite; no web server is required. The desktop UI is currently in Russian.

---

## Key Capabilities

- **Visual Team Designer**: Build org charts on an interactive canvas (`@xyflow/react`), reparent agents by drag-and-drop, configure per-agent providers, models, personal instructions, permissions, and network/proxy routes.
- **Hierarchical Delegation & Context Isolation**:
  - You interact with the root agent; managers create plans (`SetPlan`), delegate sub-tickets down the tree, review reports, request changes, or reassign work.
  - Each agent has an isolated private context; reassignment transfers only official reports and approved artifacts.
  - Harness-verified facts (capabilities, limits, sub-ticket journal summaries, personal instructions) are injected directly by the core runtime.
- **Zero-Trust Tool Broker & Approvals**:
  - All permissions default to **Deny**.
  - **In-place file operations** (`fs_stat`, `fs_list`, `fs_read`, `fs_search`, `fs_write` with `append`, `fs_patch`, `fs_mkdir`, `fs_move`, `fs_delete`) with optimistic SHA-256/size version checks to prevent overwriting external IDE edits.
  - **Approval queue** (`Ask` rules): pending operations release the model slot immediately; once approved, the core executes the stored arguments after re-checking permissions, assignment, and file version.
  - **Targeted backups & reconciliation**: affected files are hashed and backed up before mutation; interrupted operations are marked `OutcomeUnknown` and reconciled instead of blindly retried.
  - **Safe Git tools**: `status`, `diff`, `log`, `stage` (with secret guards), `commit` (scoped to staged paths). Destructive/remote commands (`reset`, `clean`, `push`, `rebase`, `--force`) are intentionally absent.
  - **Windows AppContainer sandbox**: runs verified `dotnet build` / `dotnet test` profiles with no network (including loopback), no user-profile access, job-object termination, and optional read-only NuGet cache access.
- **Multi-Provider Support**:
  - **Claude Code CLI** (subscription login via `claude auth login`; built-in CLI tools disabled via `--tools ""`, harness tools exposed through a per-run MCP stdio bridge `Harness.ToolBroker.exe` over an ACL-protected named pipe).
  - **OpenAI-compatible HTTP API** (vLLM, LiteLLM, Ollama, llama.cpp, LM Studio, or cloud gateways) with SSE streaming, structured output, and OpenAI function calling.
  - **Codex CLI** (subscription login via `codex login`; currently requires explicit "unisolated" opt-in because Codex CLI 0.155 does not allow disabling all built-in tools).
  - **ScriptedProvider** (built-in deterministic test/demo provider).
- **Schedules & Resource Watchers**: Cron/interval recurring assignments and LLM-free HTTP/TCP resource probes while the app is open.
- **Per-Agent Networking & Secrets**: Individual HTTP proxy routes per agent/profile/app, proxy credentials and API keys encrypted via Windows DPAPI, automatic secret masking in logs and diagnostics exports.

---

## Architecture

| Project | Role |
| --- | --- |
| `src/Harness.App` | WPF desktop host (`net10.0-windows`), WebView2 container, typed host-to-UI bridge (`BridgeDispatcher`). |
| `src/Harness.Web` | React 19 + TypeScript + Vite SPA bundled into `Harness.App/wwwroot`. |
| `src/Harness.Core` | Domain model, ticket workflow, command processor, runtime scheduler, Tool Broker, permission evaluator, file/Git/AppContainer executors, workspaces, schedules. |
| `src/Harness.ToolBroker` | Standalone MCP stdio bridge (`ModelContextProtocol.Core`) communicating with `Harness.Core` over a local user-ACL named pipe with one-time nonce binding. |
| `src/Harness.Providers` | Adapters for Claude Code CLI, Codex CLI, OpenAI-compatible HTTP API, and deterministic test runs. |
| `src/Harness.Storage` | Local SQLite persistence (`Microsoft.Data.Sqlite`), versioned SQL migrations, automatic pre-migration backups, DPAPI `SecretStore`. |
| `tests/Harness.Core.Tests` | Unit tests for core rules, secret masking, and summaries. |
| `tests/Harness.IntegrationTests` | 200+ integration tests (workflow, isolation, approvals, Tool Broker, MCP bridge, Git, AppContainer, schedules, network routes, and opt-in real provider smoke tests). |

---

## Prerequisites

- **OS**: Windows 10/11 x64
- **Runtime (end users)**: [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), Git for Windows (for Git workspaces)
- **Development**:
  - [.NET 10 SDK](https://dotnet.microsoft.com/) (see `global.json`)
  - [Node.js](https://nodejs.org/) (LTS / 20+) and npm

---

## Build & Test

```powershell
# 1. Run .NET unit and integration tests
dotnet test HierarchyHarness.slnx

# 2. Build and test the frontend (outputs into src/Harness.App/wwwroot)
Push-Location src\Harness.Web
npm.cmd ci
npm.cmd test
npm.cmd run build
Pop-Location

# 3. Build the Windows desktop app (Release)
dotnet build src\Harness.App\Harness.App.csproj -c Release
```

### Opt-in Live Provider Smoke Tests

Live provider tests are skipped by default so CI and local test runs never spend quota or require external credentials. To run them explicitly:

```powershell
# Claude Code CLI (requires prior `claude auth login`)
$env:HH_REAL_CLAUDE = '1'
# Optional HTTP proxy if required in your network:
# $env:HH_PROXY = 'http://127.0.0.1:2080'
dotnet test tests\Harness.IntegrationTests --filter FullyQualifiedName~RealClaude
Remove-Item Env:HH_REAL_CLAUDE, Env:HH_PROXY -ErrorAction SilentlyContinue
```

Other opt-in flags: `HH_REAL_CODEX=1` (with optional `HH_CODEX_MODEL`) and `HH_REAL_API=1` (with `HH_API_URL`, `HH_API_MODEL`, `HH_API_KEY`).

---

## Packaging a Standalone Release

```powershell
powershell -NoProfile -File tools\publish.ps1
```

Creates a self-contained Windows x64 ZIP archive, SHA-256 checksum, and unpacked staging directory in `dist/` (including `HierarchyHarness.exe`, self-contained `broker\Harness.ToolBroker.exe`, `Install.cmd`, `tools\install.ps1`, `tools\uninstall.ps1`, `tools\preflight.ps1`, and `docs\user-guide.md`). End users do not need .NET SDK or Node.js installed; only WebView2 Runtime is required.

---

## Known Limitations (0.4.0)

- **Windows-only**: relies on WPF, WebView2, DPAPI, Job Objects, and Windows AppContainer.
- **Codex CLI**: requires explicit unisolated opt-in because current Codex CLI versions do not allow disabling all built-in tools.
- **Command sandbox**: limited to verified `dotnet build` and `dotnet test` profiles; arbitrary shell execution is intentionally not provided.
- **Schedules**: run while the desktop app is open (no background Windows Service in this version).

---

## Security & Contributing

- Security model and vulnerability reporting: [SECURITY.md](SECURITY.md)
- Contribution guide: [CONTRIBUTING.md](CONTRIBUTING.md)
- Third-party licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- Release history: [CHANGELOG.md](CHANGELOG.md)

## License

Released under the [MIT License](LICENSE).
