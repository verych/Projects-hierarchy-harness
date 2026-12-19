# Third-Party Notices

Hierarchy Harness uses the following open-source libraries and platform components. All trademarks and copyrights belong to their respective owners.

## .NET / NuGet Dependencies

| Package | License | Source |
| --- | --- | --- |
| `Microsoft.Data.Sqlite` | MIT | https://github.com/dotnet/efcore |
| `Microsoft.Extensions.DependencyInjection` | MIT | https://github.com/dotnet/runtime |
| `System.Security.Cryptography.ProtectedData` | MIT | https://github.com/dotnet/runtime |
| `ModelContextProtocol.Core` | Apache-2.0 | https://github.com/modelcontextprotocol/csharp-sdk |
| `Cronos` | MIT | https://github.com/HangfireIO/Cronos |
| `Microsoft.Web.WebView2` | Microsoft Software License Terms (WebView2 SDK) | https://developer.microsoft.com/microsoft-edge/webview2/ |
| `Microsoft.NET.Test.Sdk` (test only) | MIT | https://github.com/microsoft/vstest |
| `xunit` / `xunit.runner.visualstudio` (test only) | Apache-2.0 | https://github.com/xunit/xunit |

## Frontend / npm Dependencies (`src/Harness.Web`)

| Package | License | Source |
| --- | --- | --- |
| `react` / `react-dom` | MIT | https://github.com/facebook/react |
| `@xyflow/react` | MIT | https://github.com/xyflow/xyflow |
| `vite` (build only) | MIT | https://github.com/vitejs/vite |
| `typescript` (build only) | Apache-2.0 | https://github.com/microsoft/TypeScript |

## External Runtime Components

- **Microsoft Edge WebView2 Evergreen Runtime** is not bundled in the repository and is subject to Microsoft's license terms.
- **Claude Code CLI**, **Codex CLI**, and **Git for Windows** are optional external executables installed and authenticated independently by the user.
