---
name: system-architecture
description: >-
  Complete system structure, architecture, domain models, API endpoints, frontend
  routes, workflows, and engineering rules for Remote Rsync Manager (Remember).
  ALWAYS load and read this skill first on any task instead of re-analyzing the
  entire repository, and ALWAYS update this file whenever features, models,
  endpoints, routes, or architectural rules change.
---

# Remote Rsync Manager (Remember) — System Architecture & Rules

> [!IMPORTANT]
> **Protocol for AI Agents:**
> 1. **Read First:** Read this document at the start of a task to understand the system layout, models, flows, and conventions. Do **not** scan or grep the whole repository to rediscover the architecture—only inspect the specific files you need to modify.
> 2. **Keep Current (Mandatory):** Whenever you add, remove, or change a feature, entity, migration, endpoint, page/route, service, or rule, **update this `SKILL.md` in the same task** so it remains the single source of truth.

---

## 1. System Overview & Tech Stack

**Remote Rsync Manager (Remember)** is a containerized web orchestrator for centralizing pull-based `rsync` over SSH backups onto snapshot-enabled host storage (e.g., ZFS, TrueNAS Scale, Btrfs).

- **Backend (`src/server`):** .NET 10 (`net10.0`, C# 13, Nullable & ImplicitUsings enabled), ASP.NET Core Web API, Entity Framework Core 10 (`Sqlite`), SignalR, `NCrontab` 3.3.3, `Telegram.Bot` 22.0.0, `Scalar.AspNetCore` 2.10.3.
- **Frontend (`src/client`):** React 19, TypeScript ~5.9, Vite 7, React Router DOM v7, Tailwind CSS v3, Radix UI (`alert-dialog`, `label`, `slot`, `switch`), Lucide React, `@xterm/xterm` 5.5 + `@xterm/addon-fit`, `@microsoft/signalr` 10, `cron-parser` + `cronstrue`.
- **Storage (`./data`):** Dual SQLite databases (`server.db`, `logs.db`), ASP.NET Data Protection keyring (`data/keys/`), self-signed TLS cert (`data/server.pfx`), unpacked extensions (`data/extensions/{id}/`), and SSH `known_hosts`.
- **Deployment:** Multi-stage `Dockerfile` (`.NET 10` + `Node 20` + `openssh-client` + `rsync` + `procps`), `docker-compose.yml` (ports `5001` HTTPS, host storage mounted via `volumes:` under `/host/`), `entrypoint.sh` (production serves `wwwroot`; dev `CLIENT_DEV_MODE=true` runs Vite on `5173` alongside server).

---

## 2. Repository Structure

```text
├── .agents/
│   ├── rules/coding-standards.md        # Always-on Antigravity rules
│   └── skills/system-architecture/
│       └── SKILL.md                     # This file (architecture + rules source of truth)
├── .codellm/rules/rules.md              # CodeLLM/Cursor fallback rules
├── AGENTS.md / CLAUDE.md / ARCHITECTURE.md
├── Dockerfile / docker-compose.yml / entrypoint.sh
├── remote_rsync_manager.slnx
├── HTTPTests/                           # Bruno API test collections
├── extension-example/                   # Sample external extension
└── src/
    ├── server/
    │   ├── Program.cs                   # Bootstrap, Kestrel TLS, dual DB migration, JWT, SignalR, SPA fallback
    │   ├── server.csproj
    │   ├── Controllers/
    │   │   ├── AgentController.cs
    │   │   ├── AuthController.cs
    │   │   ├── BackupLogController.cs
    │   │   ├── BackupPlanController.cs
    │   │   ├── BackupRestoreController.cs
    │   │   ├── DashboardController.cs
    │   │   ├── ExtensionController.cs
    │   │   ├── FileSystemController.cs
    │   │   ├── NotificationController.cs
    │   │   ├── SettingsController.cs
    │   │   ├── TelegramController.cs
    │   │   └── UserController.cs
    │   ├── Data/
    │   │   ├── DBContext.cs             # App config DB (data/server.db)
    │   │   ├── DBContextFactory.cs
    │   │   ├── LogDbContext.cs          # High-volume logs DB (data/logs.db)
    │   │   └── LogDbContextFactory.cs
    │   ├── HostedServices/
    │   │   ├── BackupRunner.cs          # 1-min NCrontab scheduler for BackupPlans
    │   │   ├── BackupPlanExecutor.cs    # Dry-run + rsync execution + log capture
    │   │   ├── ExtensionRunner.cs       # 1-min NCrontab scheduler for Extensions
    │   │   ├── LogRetentionService.cs   # Hourly cleanup of old executions/logs
    │   │   └── TelegramHostedService.cs # Telegram bot polling/lifecycle
    │   ├── Hubs/TerminalHub.cs          # SignalR hub (/hubs/terminal)
    │   ├── Logging/                     # CustomLogger & CustomLoggerProvider
    │   ├── Migrations/                  # Separated: Migrations/DBContext/ & Migrations/LogDbContext/
    │   ├── Models/                      # Entities & Request/Response DTOs
    │   └── Services/
    │       ├── AuthService.cs / IAuthService.cs
    │       ├── JwtService.cs / IJwtService.cs
    │       ├── TokenStore.cs / ITokenStore.cs
    │       ├── SecretProtectionService.cs / ISecretProtectionService.cs
    │       ├── ExtensionExecutor.cs / ExtensionProcessTracker.cs / ProcessHelper.cs
    │       ├── NotificationService.cs / INotificationService.cs
    │       ├── TelegramService.cs / ITelegramService.cs
    │       ├── TerminalService.cs
    │       └── BackupExecutionStatusHelper.cs
    └── client/src/
        ├── App.tsx                      # All React Router routes
        ├── lib/api.ts                   # Centralized fetch wrapper (Bearer JWT + 401 redirect)
        ├── lib/useSelectedTimezone.ts   # Hook for selectedTimezone + timezoneChanged event
        ├── lib/utils.ts
        ├── components/
        │   ├── Layout.tsx, Sidebar.tsx, Notifications.tsx, Terminal.tsx
        │   ├── ExecutionStatusBadge.tsx, SimulationResults.tsx, LastSuccessfulBackupInfo.tsx
        │   ├── FileBrowser.tsx, ServerFileBrowser.tsx
        │   ├── CronDescription.tsx, EnvironmentVariablesGrid.tsx
        │   ├── ThemeProvider.tsx, ThemeToggle.tsx, TimezoneSelector.tsx, login-form.tsx
        │   └── ui/                      # Radix UI primitives (alert-dialog, button, input, label, switch)
        └── pages/
            ├── Login.tsx, Dashboard.tsx, About.tsx
            ├── AgentsList.tsx, AddAgent.tsx, EditAgent.tsx, AgentBackupPlans.tsx
            ├── BackupPlansList.tsx, AddBackupPlan.tsx, EditBackupPlan.tsx
            ├── BackupLogs.tsx, AllLogs.tsx
            ├── ExtensionsList.tsx, AddExtension.tsx, EditExtension.tsx, ExtensionLogs.tsx
            ├── Profile.tsx, Settings.tsx, Users.tsx, BackupRestore.tsx
```

---

## 3. Dual Database Architecture

Two SQLite databases prevent high-volume rsync log writes from locking application configuration reads/writes. **Never cross-reference navigation properties across contexts.**

### A. `DBContext` (`data/server.db`)
| DbSet | Table | Key Fields & Notes |
| :--- | :--- | :--- |
| `Users` | `user` | `id`, `username` (unique), `email` (unique), `passwordHash`, `isAdmin`, `isActive`, `timezone`, `theme`, `securityStamp` |
| `Agents` | `agent` | `id`, `name`, `hostname`, `token`, `rsyncUser`, `rsyncPort` (default 22), `rsyncSshKey` (protected via `ISecretProtectionService`) |
| `BackupPlans` | `backup_plan` | `id`, `name`, `description`, `schedule`, `source`, `destination`, `active`, `rsyncHost`, `rsyncUser`, `rsyncPort`, `rsyncSshKey`, `lastSuccessfulBackupAt`, `Agent? agent` |
| `Extensions` | `extension` | `id`, `name`, `description`, `command`, `schedule`, `active`, `folderPath`, `environmentVariables` (JSON), `lastRunAt`, `lastExitCode`, `lastStatus` |
| `CertificateConfigs` | `certificate_config` | `id`, `certificatePath` (`data/server.pfx`), `certificatePassword` |
| `JwtConfigs` | `jwt_config` | `id`, `secretKey` (auto-generated 64-byte), `issuer`, `audience` |
| `AppSettings` | `app_settings` | `id`, `key` (unique, e.g. `LogRetentionPeriodMonths`), `value` |
| `Notifications` | `notification` | `id`, `type`, `title`, `message`, `isRead`, `createdAt` — index `(createdAt, isRead)` |
| `TelegramConfigs` | `telegram_config` | `id`, `botToken`, `webhookUrl`, `isEnabled`, `notificationsEnabled`, `notificationChatId` |

### B. `LogDbContext` (`data/logs.db`)
| DbSet | Table | Key Fields & Indexes |
| :--- | :--- | :--- |
| `BackupExecutions` | `backup_execution` | `id`, `backupPlanId`, `name`, `startDateTime`, `endDateTime`, `currentFileName`, `currentFilePath`, `totalFilesToProcess`, `currentFileIndex`, `isAutomatic`, `isSimulation` — index `(backupPlanId, startDateTime)` |
| `LogEntries` | `log_entry` | `id`, `backupPlanId`, `executionId`, `datetime`, `fileName`, `filePath`, `size`, `action` (`Copy`, `Delete`, `Ignored`, `CopyError`, `DeleteError`, `CopySkipped`, `DeleteSkipped`, `System`), `reason` — indexes `(backupPlanId, datetime)` and `(executionId)` |
| `ExtensionExecutions` | `extension_execution` | `id`, `extensionId`, `extensionName`, `command`, `startDateTime`, `endDateTime`, `exitCode`, `output`, `status` (`Running`/`Success`/`Failed`), `isAutomatic` — index `(extensionId, startDateTime)` |

---

## 4. Core Workflows & Backend Behavior

1. **Startup & Security (`Program.cs`):**
   - Ensures `data/` exists; configures ASP.NET DataProtection keys in `data/keys` (`ApplicationName = "Remember"`).
   - Auto-migrates both `DBContext` and `LogDbContext`, then runs `BackupExecutionStatusHelper.BackfillLastSuccessfulBackupsAsync` to populate `BackupPlan.lastSuccessfulBackupAt` from historical `logs.db` entries when null.
   - Auto-generates 2048-bit RSA self-signed cert in `data/server.pfx` (binds Kestrel HTTPS on `ASPNETCORE_HTTPS_PORT` or `5001`); reconciles path across environments.
   - Auto-generates 512-bit `JwtConfig` and seeds default admin (`admin` / `admin`) if missing.
   - Enforces `0600` file permissions on `server.pfx`, `server.db`, `logs.db` on Linux/macOS.
   - `JwtBearerEvents.OnTokenValidated` verifies `user.isActive` and `security_stamp` claim against DB (`User.securityStamp`) so password/role/user updates invalidate old tokens immediately.
   - `JwtBearerEvents.OnMessageReceived` extracts `access_token` from query string on `/hubs/*` requests for SignalR WebSocket auth.
   - JSON serialization uses `camelCase` globally. Static files serve from `wwwroot/` with `MapFallbackToFile("index.html")` for SPA routing. In `Development`, OpenAPI + Scalar API Reference are mapped.

2. **Backup Execution (`BackupRunner` -> `BackupPlanExecutor`):**
   - `BackupRunner` ticks every 1 minute, parses active `BackupPlan.schedule` via `NCrontab`, and triggers `BackupPlanExecutor.ExecuteBackupPlanAsync`.
   - `BackupPlanExecutor`:
     - Sends start notification via `INotificationService` (which also triggers Telegram if enabled).
     - Unprotects `agent.rsyncSshKey` via `ISecretProtectionService`, normalizes line endings (CRLF -> LF + trailing newline), writes UTF-8 without BOM to `/tmp/ssh_key_{guid}` with `0600` (`File.SetUnixFileMode` + `chmod 600` fallback), and **always deletes it in `finally`**.
     - For real runs (`!isSimulation`), runs a dry-run pass first to count `totalFilesToProcess`.
     - Invokes `rsync` directly via `ProcessStartInfo.ArgumentList` (no shell injection): `--dry-run` (if simulation), `-avz --progress --delete --itemize-changes --stats`, `-e "ssh -i \"{key}\" -p {port} -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{knownHostsPath}\""`, `--`, `{source}`, `{destination}`.
     - Captures stderr lines (`Permission denied`, `failed to open`, `opendir ... failed`, `rsync: [sender]`/`[receiver]`) into `LogEntry` (`CopyError`) and awaits all pending stderr DB writes before writing `rsync-finish` and `endDateTime`.
     - Streams output to `LogDbContext` (`BackupExecution` + `LogEntry`), updates progress, sets `ExecutionResult.HasErrors`/`ExitCode`/`WarningMessage` on exit code `23` (partial transfer) or recorded transfer errors (dispatching a `⚠️ Backup Completed with Errors` Telegram notification instead of `✅`), updates `BackupPlan.lastSuccessfulBackupAt` in `DBContext` when `!isSimulation && process.ExitCode == 0 && !result.HasErrors`, and relies on `BackupExecutionStatusHelper` / `BackupLogController` to resolve execution status as `Completed`, `CompletedWithErrors`, `Interrupted`, or `Running` (plus `ErrorCount`) across both `/executions` lists and `/stats`.

3. **External Extensions (`ExtensionController`, `ExtensionRunner`, `ExtensionExecutor`):**
   - Upload `.zip` (max 100 MB) validated against path traversal (`Path.GetFullPath` prefix check) and extracted to `data/extensions/{id}/`.
   - `ExtensionRunner` checks active extensions every 1 minute via `NCrontab`.
   - `ExtensionExecutor` runs `extension.command` in `folderPath` injecting built-in env vars (`STORE_PATH` / `REMEMBER_STORE_PATH` fixed to `/app/data/`, `HOST_PATH` / `REMEMBER_HOST_PATH` fixed to `/host`, `DATA_PATH`, `REMEMBER_DATA_PATH`, `EXTENSION_DIR`, `EXTENSION_PATH`, `REMEMBER_EXTENSION_DIR`) plus custom JSON `environmentVariables` (host env vars `STORE_PATH`/`HOST_PATH` are no longer read).
   - Tracks active PIDs via singleton `ExtensionProcessTracker` and supports forceful tree termination via `ProcessHelper.KillProcessTree` (`Process.Kill(true)` + Linux `/proc` children + `kill -9`).

4. **Config Export / Import (`BackupRestoreController`):**
   - **Admin-only.** Exports/imports `User`, `Agent`, and `BackupPlan` entities as `RemoteRSyncManager-yyyy-MM-dd-HH-mm-ss.json` (excludes `LogDbContext` and `Extension`).
   - Flow: `GET /export` -> `POST /preview` (detects ID/name/email conflicts and returns associated plans) -> `POST /import` (executes merge inside `BeginTransactionAsync` supporting `keep_existing`, `overwrite`, `create_new`, `skip`, and plan re-association).

5. **File Browser, Terminal, Retention, Telegram:**
   - `FileSystemController`: Local browsing/directory creation strictly scoped to `/host` (default), `/app/data/`, and local `data` (blocks `..` traversal). `ServerFileBrowser` always starts at `/host`. Remote browsing uses `GET /api/agent/{id}/browse` over SSH.
   - `TerminalHub` (`/hubs/terminal`) + `TerminalService`: Authenticated interactive `/bin/bash -i -l` session piped to xterm.js.
   - `LogRetentionService`: Runs hourly; deletes `BackupExecutions` and `LogEntries` older than `AppSettings["LogRetentionPeriodMonths"]`.

---

## 5. API Endpoints & Frontend Routes Reference

### Backend Endpoints (all `[Authorize]` except `POST /login`)
- **Auth (`AuthController`):** `POST /login`
- **Dashboard (`DashboardController`):** `GET /api/dashboard/stats`
- **Agents (`AgentController`, `/api/agent`):** `GET`, `GET /{id}`, `POST`, `PUT /{id}`, `DELETE /{id}`, `POST /validate`, `POST /{id}/validate` (accepts optional `RevalidateAgentRequest`; compares submitted SSH key against stored key and tests new key ephemerally without persisting until `PUT /{id}`), `GET /{id}/ssh-key`, `GET /{id}/browse`
- **Backup Plans (`BackupPlanController`):** `GET/POST /api/backupplan`, `GET/PUT/DELETE /api/backupplan/{id}`, `GET /api/backupplan/agent/{agentId}`, `POST /api/backupplan/{id}/simulate`, `POST /api/backupplan/{id}/execute` (creates `BackupExecution` eagerly and returns `{ message, backupPlanId, executionId }` so UI navigates directly to `/backup-plans/{id}/logs/{executionId}`)
- **Logs & Executions (`BackupLogController`):** `GET /api/backupplan/{id}/executions`, `GET /api/backupplan/{id}/logs`, `GET /api/backupplan/{id}/logs/summary`, `GET /api/backupplan/{id}/executions/{executionId}/stats`, `GET /api/logs`, `GET /api/executions`
- **Extensions (`ExtensionController`, `/api/extension`):** `GET`, `GET /{id}`, `POST`, `PUT /{id}`, `DELETE /{id}`, `POST /{id}/toggle-active`, `POST /{id}/execute`, `GET /{id}/executions`, `GET /{id}/executions/{executionId}`, `POST /{id}/stop`, `POST /{id}/executions/{executionId}/stop`
- **Users (`UserController`):** `GET/POST /api/users`, `GET/PUT/DELETE /api/users/{id}`, `GET /api/users/me`, `PUT /api/users/me/change-password`, `PUT /api/users/me/change-username`, `PUT /api/users/me/preferences`, `PUT /api/users/{id}/change-password`, `PUT /api/users/{id}/change-username` (admin checks enforced for user management)
- **Backup & Restore (`BackupRestoreController`):** `GET /api/backup-restore/export`, `POST /api/backup-restore/preview`, `POST /api/backup-restore/import` (admin-only)
- **FileSystem (`FileSystemController`, `/api/filesystem`):** `GET /browse`, `POST /create-directory`, `POST /directory`
- **Notifications (`NotificationController`):** `GET /api/notifications`, `GET /api/notifications/unread-count`, `POST /api/notifications/{id}/read`, `POST /api/notifications/mark-all-read`, `DELETE /api/notifications/{id}`
- **Settings (`SettingsController`):** `GET/POST /api/settings/log-retention-date`, `GET/POST /api/settings/log-retention-period`, `POST /api/settings/delete-logs-before-date`
- **Telegram (`TelegramController`, `/api/telegram`):** `GET/POST /config`, `POST /test`, `POST /webhook`, `POST /send`, `POST /webhook/set`, `POST /webhook/delete`
- **Hub & Misc:** `/hubs/terminal`, `GET /api/protected`

### Frontend Routes (`src/client/src/App.tsx` & `Sidebar.tsx`)
- Public: `/login`
- Protected (`<Layout />`): `/`, `/dashboard`, `/agents`, `/agents/add`, `/agents/:id/edit`, `/agents/:agentId/backup-plans`, `/agents/:agentId/backup-plans/add`, `/agents/:agentId/backup-plans/:planId/edit`, `/backup-plans`, `/backup-plans/:planId/edit`, `/backup-plans/:planId/logs`, `/backup-plans/:planId/logs/:executionId`, `/extensions`, `/extensions/add`, `/extensions/:id/edit`, `/extensions/:id/logs`, `/logs`, `/logs/:executionId`, `/profile`, `/settings`, `/about`
- Admin-only sidebar links: `/users`, `/backup-restore`

---

## 6. Mandatory Engineering Rules & Build Commands

### Rules
1. **Dual-DB Segregation:** App config/entities go in `DBContext` (`server.db`); high-volume logs/execution history go in `LogDbContext` (`logs.db`). Never add cross-context EF navigation properties.
2. **Secret & SSH Key Safety:** Protect sensitive stored secrets (`Agent.rsyncSshKey`, etc.) using `ISecretProtectionService` (`ENC:` DataProtection prefix). Never log secrets, JWT keys, passwords, or bot tokens. Temp SSH keys must use `0600` (`File.SetUnixFileMode` + `chmod 600`) and be deleted in `finally`.
3. **Path & Process Safety:** Reject `..` traversal and enforce allowed root checks (`/host`, `/app/data/`, and local `data` for local FS; `targetFolder` prefix for ZIP extraction). Use `ProcessStartInfo.ArgumentList` for external processes (`rsync`, `ssh`, `kill`)—never concatenate untrusted input into shell commands.
4. **Admin & Auth Integrity:** Enforce `isAdmin` checks for user management and backup/restore endpoints. Rotate `User.securityStamp` when invalidating sessions.
5. **Mandatory Backup/Restore Sync:** Whenever new configuration entities, fields, or settings are added, update `BackupRestoreController.cs`, `BackupRestoreModels.cs`, and `BackupRestore.tsx` so export/import stays complete.
6. **Frontend Conventions:** Use `apiRequest`/`apiGet`/`apiPost`/`apiPut`/`apiDelete` and `API_URL` from `@/lib/api.ts` (handles `sessionStorage` JWT, 401 redirect, and dev-server fallback from ports `5173`/`3000`/`8080` to `https://<hostname>:5001` when `VITE_API_URL` is unset). Use Tailwind CSS, Radix UI (`@/components/ui/*`), and Lucide icons.
7. **Always Verify Builds & Update This Skill:** After C# or React edits, run the verification builds below, and update this `SKILL.md` with any structural, API, model, or rule changes.

### Commands
- **Backend Build (prefix `XDG_RUNTIME_DIR=/tmp` in sandbox/restricted Linux):**
  ```bash
  XDG_RUNTIME_DIR=/tmp dotnet build src/server/server.csproj
  ```
- **Frontend Type-Check, Build & Lint:**
  ```bash
  npm --prefix src/client run build
  npm --prefix src/client run lint
  ```
- **EF Core Migrations:**
  ```bash
  dotnet ef migrations add <Name> --context DBContext --output-dir Migrations/DBContext --project src/server
  dotnet ef migrations add <Name> --context LogDbContext --output-dir Migrations/LogDbContext --project src/server
  dotnet ef database update --context DBContext --project src/server
  dotnet ef database update --context LogDbContext --project src/server
  ```
