# Hierarchy Harness

[English](README.md) | **Русский** | [Руководство пользователя](docs/user-guide.md)

Локальное Windows-приложение для создания, запуска и аудита **иерархических AI-команд** (руководитель → подчинённые) с изоляцией личных контекстов, гранулярными правами на файлы и Git, очередью подтверждений, точечными бэкапами, MCP-мостом инструментов, песочницей AppContainer и расписаниями.

> **Версия:** `0.4.0` (предварительная). Работает локально на Windows 10/11 x64 с базой SQLite; внешний веб-сервер не нужен.

---

## Основные возможности

- **Визуальный конструктор команды**: граф сотрудников на холсте (`@xyflow/react`), переподчинение перетаскиванием, индивидуальные настройки провайдера, модели, личных инструкций, прав доступа и сетевого прокси для каждого агента.
- **Иерархическое выполнение и изоляция контекстов**:
  - Пользователь ставит задачу корневому сотруднику; руководители фиксируют план (`SetPlan`), делегируют подзадачи вниз, принимают результат, возвращают на доработку или переназначают исполнителей.
  - Личная история каждого сотрудника изолирована; при переназначении передаются только официальные отчёты и подтверждённые артефакты.
  - Факты о возможностях, правах, лимитах и статусах подзадач формирует и прикладывает само ядро.
- **Tool Broker, права (по умолчанию запрещено всё) и подтверждения**:
  - **Файлы на месте**: `fs_stat`, `fs_list`, `fs_read`, `fs_search`, `fs_write` (включая `append`), `fs_patch`, `fs_mkdir`, `fs_move`, `fs_delete` с оптимистичной проверкой версии (SHA-256 и размер), защищающей от перезаписи правок из IDE.
  - **Очередь подтверждений**: операции с политикой «Спрашивать» не держат слот модели; после одноразового разрешения пользователя ядро само выполняет сохранённые аргументы с повторной проверкой прав, назначения и версии файла.
  - **Точечные бэкапы и сверка**: перед изменением/удалением файл копируется с проверкой хеша; при сбое посреди операции ставится статус `OutcomeUnknown` и выполняется сверка без слепого повтора.
  - **Безопасный Git**: `status`, `diff`, `log`, `stage` (с защитой от секретов), `commit` (только свои staged-пути). Команд `reset`, `clean`, `push`, `rebase`, `--force` нет.
  - **Песочница Windows AppContainer**: запуск проверенных профилей `dotnet build` и `dotnet test` без сети (включая loopback), без доступа к профилю пользователя, с завершением всего дерева процессов через Job Object и опциональным read-only доступом к кэшу NuGet.
- **Провайдеры**:
  - **Claude Code CLI** — вход по подписке `claude.ai` (`claude auth login`), встроенные инструменты CLI отключены (`--tools ""`), инструменты харнеса передаются через отдельный MCP stdio-мост `Harness.ToolBroker.exe` по локальному named pipe с ACL текущего пользователя и одноразовым nonce.
  - **API (OpenAI-совместимый HTTP)** — vLLM, LiteLLM, Ollama, llama.cpp, LM Studio и совместимые облачные шлюзы (SSE-стриминг, `response_format`, function calling).
  - **Codex CLI** — вход по подписке ChatGPT (`codex login`); требует явной отметки «Без изоляции», так как Codex CLI 0.155 не позволяет отключить свои встроенные инструменты.
  - **ScriptedProvider** — встроенный детерминированный провайдер для тестов и демо.
- **Расписания и проверки ресурсов**: плановые задачи по cron/интервалу и HTTP/TCP-проверки без вызова LLM (работают, пока приложение открыто).
- **Сеть и секреты**: отдельные HTTP-прокси на сотрудника/профиль/приложение, шифрование API-ключей и паролей прокси через Windows DPAPI, автоматическое маскирование секретов в логах и диагностике.

---

## Структура решения

| Проект | Назначение |
| --- | --- |
| `src/Harness.App` | WPF-оболочка (`net10.0-windows`), WebView2 и типизированный мост `BridgeDispatcher`. |
| `src/Harness.Web` | Фронтенд на React 19 + TypeScript + Vite (собирается в `src/Harness.App/wwwroot`). |
| `src/Harness.Core` | Ядро: модели, тикеты, обработчик команд, планировщик, Tool Broker, права, файловые/Git/AppContainer исполнители, воркспейсы, расписания. |
| `src/Harness.ToolBroker` | Отдельный процесс MCP stdio-моста (`ModelContextProtocol.Core`) для CLI-адаптеров. |
| `src/Harness.Providers` | Адаптеры Claude Code CLI, Codex CLI, OpenAI-совместимого HTTP API и тестовый провайдер. |
| `src/Harness.Storage` | Хранилище SQLite (`Microsoft.Data.Sqlite`), SQL-миграции, автобэкап перед миграцией, DPAPI `SecretStore`. |
| `tests/Harness.Core.Tests` | Юнит-тесты правил ядра и маскирования секретов. |
| `tests/Harness.IntegrationTests` | 200+ интеграционных тестов и опциональные реальные smoke-тесты провайдеров. |

---

## Требования

- **ОС**: Windows 10/11 x64
- **Для запуска**: [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), Git for Windows (для Git-проектов)
- **Для разработки**: [.NET 10 SDK](https://dotnet.microsoft.com/) (см. `global.json`), [Node.js](https://nodejs.org/) (LTS 20+) и npm

---

## Сборка и тестирование

```powershell
# 1. Тесты .NET
dotnet test HierarchyHarness.slnx

# 2. Сборка и тесты фронтенда
Push-Location src\Harness.Web
npm.cmd ci
npm.cmd test
npm.cmd run build
Pop-Location

# 3. Release-сборка приложения
dotnet build src\Harness.App\Harness.App.csproj -c Release
```

### Реальные CLI / API smoke-тесты (опционально)

По умолчанию внешние тесты пропущены, чтобы не тратить лимиты подписок и не требовать ключей:

```powershell
$env:HH_REAL_CLAUDE = '1'
# При необходимости укажите локальный HTTP-прокси:
# $env:HH_PROXY = 'http://127.0.0.1:2080'
dotnet test tests\Harness.IntegrationTests --filter FullyQualifiedName~RealClaude
Remove-Item Env:HH_REAL_CLAUDE, Env:HH_PROXY -ErrorAction SilentlyContinue
```

Также поддерживаются флаги `HH_REAL_CODEX=1` (и `HH_CODEX_MODEL`) и `HH_REAL_API=1` (`HH_API_URL`, `HH_API_MODEL`, `HH_API_KEY`).

---

## Сборка локального пакета

```powershell
powershell -NoProfile -File tools\publish.ps1
```

В `dist/` создаются self-contained архив `HierarchyHarness-<версия>-win-x64.zip`, файл `.sha256` и распакованная папка с самостоятельными рантаймами приложения и MCP-моста (`broker\Harness.ToolBroker.exe`), установщиком (`Install.cmd`, `tools\install.ps1`, `tools\uninstall.ps1`, `tools\preflight.ps1`) и руководством (`docs\user-guide.md`). Для обычного запуска Node.js и .NET SDK не требуются; нужен только WebView2 Runtime.

---

## Ограничения текущей версии (0.4.0)

- Только Windows x64 (WPF, WebView2, DPAPI, Job Objects, AppContainer).
- Codex CLI работает только с явной отметкой «Без изоляции».
- Команды в песочнице ограничены проверенными профилями `dotnet build` и `dotnet test`; произвольного shell нет.
- Расписания работают только пока открыто приложение.

---

## Безопасность, участие и лицензия

- Модель безопасности и сообщения об уязвимостях: [SECURITY.md](SECURITY.md)
- Руководство контрибьютора: [CONTRIBUTING.md](CONTRIBUTING.md)
- Сторонние лицензии: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- История изменений: [CHANGELOG.md](CHANGELOG.md)
- Лицензия: [MIT](LICENSE)
