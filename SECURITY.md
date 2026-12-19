# Security Policy

## Security Model Overview

Hierarchy Harness is designed around defense-in-depth for local AI agent execution:

- **Default-deny permissions**: Agents start with no file, Git, or command permissions. Folder access (`Read` / `Write` / `Delete`) uses most-specific-path precedence, and internal app data, other agents' private folders, and secrets are always denied.
- **Core-enforced identity & approvals**: Model outputs never define caller identity; `ToolBroker` resolves the active run and agent from core state (and for MCP calls, from a per-run user-ACL named pipe with a one-time nonce). Approved `Ask` operations are executed directly by the core using the stored arguments after re-verifying permissions, assignment, and file hashes.
- **Execution boundary verification**: `BrokerOnly` mode for CLI providers is admitted only after probing the installed CLI version to verify built-in tools are disabled. Providers that cannot disable built-in tools (such as Codex CLI 0.155) require explicit user opt-in ("without isolation").
- **Command sandbox**: `dotnet build` and `dotnet test` run inside a Windows AppContainer with no network capability (including loopback), no access to the user profile, and Job Object termination.
- **Secret handling**: API keys and proxy credentials are encrypted at rest with Windows DPAPI (`ProtectedData`, `CurrentUser` scope) and masked in logs, events, and diagnostic exports.

## Supported Versions

Security fixes are applied to the latest `0.4.x` / `main` branch.

## Reporting a Vulnerability

Please **do not** open public GitHub issues for security vulnerabilities (such as sandbox escapes, permission bypasses, path traversal, or secret leakage).

Instead:
1. Use GitHub's **Private Vulnerability Reporting** ("Security" tab → "Report a vulnerability") once enabled on the repository, or contact the repository maintainer directly.
2. Include a clear description of the issue, reproduction steps, affected component (`Harness.Core`, `Harness.ToolBroker`, `Harness.Providers`, `Harness.App`, etc.), and Windows / CLI versions.

You can expect an initial acknowledgement within a few days and coordinated disclosure once a fix is verified.
