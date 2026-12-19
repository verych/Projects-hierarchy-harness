# Changelog

All notable changes to Hierarchy Harness are documented in this file.

## [0.4.0] - 2026-12-19

### Highlights
- First open-source release prepared for GitHub.
- **Hierarchical agent teams**: visual team designer (`@xyflow/react`), strict per-agent context isolation, `SetPlan` workflow, manager review/reassignment, factual journal summaries, and per-task session management.
- **Tool Broker & MCP bridge (`Harness.ToolBroker`)**: per-run ACL-protected named pipe with one-time nonce binding, schema validation, idempotency, and verified CLI boundary checks.
- **In-place file operations & safety**: `fs_stat`, `fs_list`, `fs_read` (with word counts), `fs_search`, `fs_write` (including `append` and up to 1 MB arguments), `fs_patch` (unified diff and exact replacements), `fs_mkdir`, `fs_move`, `fs_delete` (manifest-based directory deletion), SHA-256 optimistic concurrency, targeted hashed backups, `OutcomeUnknown` reconciliation, and one-time approval queue executed by core.
- **Safe Git & AppContainer sandbox**: safe Git operations (`status`, `diff`, `log`, `stage`, `commit`) and isolated `dotnet build` / `dotnet test` execution in Windows AppContainer without network access.
- **Providers & Networking**: Claude Code CLI (subscription + MCP bridge), OpenAI-compatible HTTP API (SSE streaming, auto context discovery from `/models`, function calling), Codex CLI (opt-in unisolated mode), per-agent HTTP proxy routes, DPAPI secret storage, and secret masking.
- **Schedules & Resource Watchers**: cron/interval tasks and LLM-free HTTP/TCP resource probes.
- **Desktop packaging**: self-contained Windows x64 ZIP builder (`tools/publish.ps1`), per-user installer/uninstaller, and preflight checks.
