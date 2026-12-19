# OasisManager — OasisBot 2.10.1 Bridge + WPF Manager

OasisManager is a Windows desktop Manager for the **official OasisBot 2.10.1 Portable**. It launches the real OasisBot process, embeds the real OasisBot main window inside the Manager, talks to it over an authenticated local Named Pipe through a small Bridge plugin, exposes a handful of whitelisted settings on custom pages, and updates itself from a stable GitHub release.

It does **not** reimplement OasisBot, and it never claims full parity with the original UI. Everything that is not listed on the Coverage page stays in the embedded Original Bot window.

- Repository: <https://github.com/bnmyasser54-boop/DRS-Bot2>
- Target bot: **OasisBot 2.10.1** — release <https://github.com/Silkroad-Developer-Community/OasisBot/releases/tag/2.10.1>, commit `333392804c241197e4b6895cb21cb3f1bf747ad5`
- Manager: WPF, .NET 8, **x86**, WPF-UI 4.3.0, CommunityToolkit.Mvvm 8.4.2

Arabic quick start for non-programmers: [`QUICKSTART-ar.md`](QUICKSTART-ar.md)

---

## 1. What is verified and what is not

Be aware of the difference between "the code builds and its tests pass" and "the bot plays the game correctly":

| Area | Status |
| --- | --- |
| Shared protocol, framing, handshake, authentication failure, SHA-256 and update-package unit tests | Covered by automated tests (`tests/OasisManager.Tests`) and run in GitHub Actions on Windows. |
| Bridge plugin compiles against the official OasisBot 2.10.1 `RSBot.Core.dll` | Verified on Windows in GitHub Actions (compiled against the pinned official portable, `RSBot.Core.dll` SHA-256 `f5b858…a4b9`). |
| Manager, Updater, packaging, archive inspection | Built and verified by the Windows GitHub Actions workflow; archives are inspected by `scripts/verify-package.ps1`. |
| Manager window, Bridge handshake and status polling against the real OasisBot 2.10.1 process | Verified manually on Windows: the published Lite package was extracted, launched, OasisBot 2.10.1 was started for a profile, its real main window was embedded in the Manager, the authenticated Bridge connection reported the live state (bot version 2.10.1, PID, awaiting login) and "Start bot" was rejected with a clear "Agent server is not connected" message before login. |
| In-game behaviour after login (walking, fighting, looting, bot bases, character-bound settings) | **Not verified here** because no game client/login was used. The Bridge code was written against the 2.10.1 source, but no claim is made that every in-game path was exercised end to end. |
| Auto-update flow | Verified manually on Windows against the live `latest-update` release: a published Lite build (1.0.0.5) detected 1.0.0.6, downloaded and SHA-256-verified the incremental package, started the updater, exited, applied 13 files, restarted the Manager and reported "up to date". A failed apply (locked file) was also observed to roll back and restart the existing Manager. |

OasisBot itself is an external project; game-client specific behaviour, Silkroad installation paths and login/captcha steps are owned by OasisBot, not by this Manager.

---

## 2. Repository layout

```text
.github/workflows/ci.yml        Windows CI: tests, change detection, builds, packaging, archive inspection, release
OASISBOT_REF.json               Pinned OasisBot 2.10.1 commit, official portable URL and SHA-256 hashes
.gitmodules                     Optional OasisBot source submodule (pinned to 2.10.1, not needed for normal builds)
VERSION                         Base Manager version (builds append the CI run number)
Directory.Build.props           Shared MSBuild settings
patches/
  0001-respect-OASISBOT_USER_ROOT.patch   Optional OasisBot source patch (honours OASISBOT_USER_ROOT in Kernel.UserPath)
scripts/
  fetch-oasisbot.ps1            Download + SHA-256 verify + 7-Zip extract the official OasisBot 2.10.1 Portable
  detect-changes.ps1            Change detection rules + self-test
  package-lite.ps1              Builds OasisManager-Lite.zip (and is reused for the optional Full Portable)
  package-full.ps1              Explicit Full Portable build (self-contained x86 Manager)
  package-update.ps1            Builds OasisManager-AutoUpdate.zip, OasisManager-Update.zip, update-manifest.json
  verify-package.ps1            Archive inspection (layout, whitelist, hashes, manifest consistency)
  apply-patches.ps1             Applies / checks patches against an OasisBot source checkout
  common.ps1                    Shared helper functions
src/
  OasisManager.Shared/          Protocol, models, settings catalog, coverage matrix, updater application logic
  OasisManager.Bridge/          OasisBot plugin (only public 2.10.1 APIs), hosts the Named Pipe server
  OasisManager.App/             WPF Manager (WPF-UI + MVVM Toolkit)
  OasisManager.Updater/         Stand-alone updater started by the Manager before it exits
tests/
  OasisManager.Tests/           xUnit tests (protocol, framing, handshake/auth, settings catalog, updates, hashing)
```

### OasisBot reference pinning

`OASISBOT_REF.json` is the single source of truth for the bot version:

- Source repository `Silkroad-Developer-Community/OasisBot`, tag `2.10.1`, commit `333392804c241197e4b6895cb21cb3f1bf747ad5`.
- Official portable: `OasisBot-Portable-2.10.1.zip`, SHA-256 `80837c76f0146782b18a77ad4d58988df0b408487913c315b314e346df065a84` (LZMA zip — must be extracted with 7-Zip).
- `RSBot.Core.dll` SHA-256 `f5b8582744ecb7034ad2922854955cc71b2fe1f6124ff864d154f9178179a4b9`.

The Bridge is compiled against `RSBot.Core.dll` from that exact official portable (`scripts/fetch-oasisbot.ps1`). The repository also carries a gitlink submodule entry for `oasisbot-src` pinned to the same commit; it is optional and only required to build OasisBot from source or run `scripts/apply-patches.ps1`:

```powershell
git submodule update --init oasisbot-src
pwsh scripts/apply-patches.ps1 -SourceDir oasisbot-src -CheckOnly
```

---

## 3. How it works

### 3.1 Process, isolation and profile data

- All Manager data lives under `%LOCALAPPDATA%\OasisManager` (override with `OASISMANAGER_DATA_DIR`, used by tests):
  - `manager-settings.json` — profile list, selected profile, optional external bot folder
  - `Profiles\<profile-id>\User\` — the only place OasisBot writes user data for that profile
  - `Profiles\<profile-id>\Runtime\` — per-launch sandbox (see below)
  - `logs\manager.log`, `logs\bridge.log`, `updates\`, `manager-crash.log`, `update.log`
- The stock OasisBot 2.10.1 portable reads its user data from `<its folder>\User`. To isolate profiles **without rebuilding OasisBot**, the Manager prepares `Profiles\<id>\Runtime` before each launch:
  - hardlinks (or copies when crossing volumes) of the bot's root files,
  - directory junctions to the bot's own read-only root folders (`Data`, `runtimes`, …),
  - a `User` junction pointing at `Profiles\<id>\User`.
  It then starts `Runtime\OasisBot.exe -p Default` with the Bridge environment variables. The Bot folder itself is never modified for the bundled bot (for an external folder, only the two Bridge DLLs are copied into its `Data\Plugins`).
- Existing user data is never deleted or overwritten. Removing a profile only removes it from the Manager list; the `User` folder stays on disk. Renaming changes the display name only. Adding a profile reuses an existing folder only by adding a numeric suffix (e.g. `Name-2`).
- Optional: building OasisBot from source with `patches/0001-respect-OASISBOT_USER_ROOT.patch` makes OasisBot honour `OASISBOT_USER_ROOT` directly (the Manager always sets it as well). This is **not required** for the stock portable.
- Optional source patch `patches/0002-tolerate-client-exit-monitoring-access-denied.patch` handles Win32 error 5 when OasisBot registers for game-client exit events. It prevents that monitoring failure from crashing OasisBot after the client starts; it must be applied and built into OasisBot to affect the bot. The official prebuilt portable is intentionally hash-pinned and is not modified by this Manager.

### 3.2 Bridge (OasisBot side)

- One authenticated Named Pipe per bot process, created with `PipeOptions.CurrentUserOnly`.
- Pipe name and 32-byte random token are passed only through the environment: `OASISBOT_BRIDGE_PIPE`, `OASISBOT_BRIDGE_TOKEN`. If either is missing the Bridge disables itself safely and OasisBot runs normally. Tokens are never logged.
- Newline-delimited JSON, bounded message size, correlation IDs, request/response + server events, structured error codes.
- Operations (whitelisted, validated):
  - `system.status`, `system.startBot`, `system.stopBot`, `system.processInfo`
  - `general.read`, `general.update`
  - `skills.read`, `skills.update`
  - `protection.read`, `protection.update`
  - `coverage.report`
- Events: character loaded/unloaded, bot started/stopped, connection disconnected, status changed.
- The Bridge does not automate login, captcha, passwords or character selection. `system.startBot` returns clear errors (`AGENT_NOT_CONNECTED`, `CHARACTER_NOT_LOADED`, `NO_BOTBASE`, `BOT_ALREADY_RUNNING`, …) which the Manager shows as plain sentences.
- No HTTP, WebSocket, LAN or internet-facing listener exists anywhere in the Bridge or Manager.

### 3.3 Manager UI

- Sidebar (visible on every page): profiles list + Add / Rename / Remove, page navigation, **Launch OasisBot**, **Close OasisBot**, **Start bot**, **Stop bot**, **Open Original UI**, **Show Original UI**, **Hide Original UI**, update status with **Check for updates** / **Install update and restart**, and version/commit info.
- `Start bot` / `Stop bot` act through the Bridge on the already-running connected process; they never start a second bot. `Launch OasisBot` starts the process; `Close OasisBot` closes it (graceful close request, then process-tree termination).
- One active bot session at a time. Adding, renaming, removing or switching profiles is disabled while a session is running.
- Pages:
  - **Dashboard** — session/connection/character/botbase/process/version status and quick start.
  - **General**, **Skills**, **Protection** — only the settings whitelisted in `OasisManager.Shared/Settings/SettingsCatalog.cs`; each edit is sent immediately through the Bridge and reverted with a reason if rejected. General settings load when the Bridge connects; Skills/Protection load once a character is loaded.
  - **Logs** — live Manager log (`logs\manager.log`) and Bridge log (`logs\bridge.log`).
  - **Coverage** — honest feature matrix (`custom` / `partial` / `original-only`).
  - **Original Bot** — the real OasisBot main window embedded in the Manager (never the splash screen); a separate-window fallback is available if embedding fails.
  - **Settings** — external OasisBot 2.10.1 folder selection/reset, data folders, update info, version/about.
- Notice banner shows successes/errors (for example "Character is not loaded. Log in through the Original Bot page first.").

### 3.4 Embedding the original window

- `BotWindowEmbedder` waits for a top-level, visible window of the launched process whose title starts with `OasisBot` (not `Splash`), rectangle is at least 800×550 and class starts with `WindowsForms`.
- The Manager waits until the same visible OasisBot window has at least one child control for five continuous seconds before embedding. Changes in child count during normal WinForms initialization do not restart the timer.
- It saves the original window style, reparents the OasisBot window into the `WindowsFormsHost` panel, then applies the child styles and resizes it with the host.
- It does not issue an extra `ShowWindow` call to the reparented OasisBot form; the WPF host controls embedded visibility, avoiding an unnecessary `WM_SHOWWINDOW` during WinForms initialization.
- If the window does not stabilize within 30 seconds or `SetParent` is rejected, the Manager restores the original style and uses the separate-window fallback; **Show/Hide Original UI** controls the embedded host or fallback window.
- Closing the Manager stops any launched OasisBot process (graceful `WM_CLOSE`, then process-tree kill). Crashes are written to `%LOCALAPPDATA%\OasisManager\manager-crash.log` and the child process is killed by the crash handler.

---

## 4. Packages and exact folder layout

### 4.1 Lite package (default) — `OasisManager-Lite.zip`

Framework-dependent .NET 8, **x86**, no bundled CoreCLR. Requires the **.NET 8 Desktop Runtime (x86)** on the machine. The zip contains one root folder:

```text
OasisManager/
  OasisManager.App.exe
  OasisManager.App.dll
  OasisManager.App.deps.json
  OasisManager.App.runtimeconfig.json
  OasisManager.Shared.dll
  Wpf.Ui.dll
  Wpf.Ui.Abstractions.dll
  CommunityToolkit.Mvvm.dll
  OasisManager.Updater.exe
  OasisManager.Updater.dll
  OasisManager.Updater.deps.json
  OasisManager.Updater.runtimeconfig.json
  build-info.json                  (version, commit, builtAtUtc, botVersion)
  README.md
  QUICKSTART-ar.md
  Bot/                             official OasisBot 2.10.1 Portable, untouched + two DLLs
    OasisBot.exe
    OasisBot.dll
    RSBot.Core.dll
    ...
    Data/
      Bots/  Languages/  Plugins/  Python/  Scripts/  ...
      Plugins/
        OasisManager.Bridge.dll
        OasisManager.Shared.dll
        ... existing official OasisBot plugins ...
    runtimes/
```

### 4.2 Incremental update package — `OasisManager-AutoUpdate.zip` / `OasisManager-Update.zip`

Built by `scripts/package-update.ps1`. Contains **only changed outputs** compared by SHA-256 with the previously published `OasisManager-AutoUpdate.zip` (or all candidates when no baseline exists):

- root-level Manager files matching the whitelist (`OasisManager.*`, `Wpf.Ui.*`, `CommunityToolkit.*`, `Microsoft.*`, `System.*` with `.exe/.dll/.json/.md`) plus `build-info.json`, `README.md`, `QUICKSTART-ar.md`,
- `Bot/Data/Plugins/OasisManager.Bridge.dll` and `Bot/Data/Plugins/OasisManager.Shared.dll` when changed,
- `CHANGED-FILES.txt` listing every entry.

`OasisManager-Update.zip` has the same bytes as `OasisManager-AutoUpdate.zip`. The official OasisBot binaries and user data are never part of an update package.

### 4.3 Update manifest — `update-manifest.json`

Published on the stable GitHub release tagged `latest-update` together with the packages:

```json
{
  "version": "1.0.0.12",
  "commit": "<full commit sha>",
  "channel": "latest-update",
  "builtAtUtc": "2026-...Z",
  "sha256": "<sha256 of OasisManager-AutoUpdate.zip>",
  "size": 123456,
  "url": "https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip",
  "files": ["Bot/Data/Plugins/OasisManager.Bridge.dll", "..."],
  "notes": "..."
}
```

### 4.4 Full Portable (optional, explicit only) — `OasisManager-Full-Portable.zip`

Self-contained x86 publish of the Manager and Updater (includes the .NET runtime) with the same layout as Lite. It is built only by manual workflow dispatch with **Also build Full Portable** enabled, or locally with `scripts/package-full.ps1`.

### 4.5 What does *not* go into any package

No `%LOCALAPPDATA%\OasisManager` data, no `Profiles`, no `User` folder, no `manager-settings.json`, no logs, no `*.pdb`, no tokens, no `.git` files. `scripts/verify-package.ps1` fails the build if any of those appear.

---

## 5. Build locally (Windows)

Prerequisites: Windows 10/11 x64, .NET 8 SDK, Git, 7-Zip (`7z.exe`), PowerShell 5.1 or 7.

```powershell
# 1. Get the pinned, hash-verified official OasisBot 2.10.1 Portable
pwsh scripts\fetch-oasisbot.ps1                  # -> .botref\bot

# 2. Change detection self-test + unit tests
pwsh scripts\detect-changes.ps1 -SelfTest
dotnet test tests\OasisManager.Tests\OasisManager.Tests.csproj -c Release --nologo

# 3. Build Bridge (against the official RSBot.Core.dll) and publish the Manager + Updater
$v = (Get-Content VERSION -Raw).Trim()
dotnet build src\OasisManager.Bridge\OasisManager.Bridge.csproj -c Release -p:BotReferenceDir="$PWD\.botref\bot" -p:Version=$v -p:Platform=x86 -o artifacts\bridge
dotnet publish src\OasisManager.App\OasisManager.App.csproj -c Release -r win-x86 --self-contained false -p:Version=$v -p:Platform=x86 -o artifacts\app
dotnet publish src\OasisManager.Updater\OasisManager.Updater.csproj -c Release -r win-x86 --self-contained false -p:Version=$v -p:Platform=x86 -o artifacts\updater

# 4. Package and inspect
$stamp = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
pwsh scripts\package-lite.ps1 -Version $v -Commit local -BuiltAtUtc $stamp
pwsh scripts\package-update.ps1 -Version $v -Commit local -BuiltAtUtc $stamp -BaselineZip ''   # omit -BaselineZip (or pass '') for a first/full update
pwsh scripts\verify-package.ps1 -ExpectedVersion $v
```

Outputs land in `artifacts\packages\`: `OasisManager-Lite.zip`, `OasisManager-AutoUpdate.zip`, `OasisManager-Update.zip`, `update-manifest.json`, `CHANGED-FILES.txt`.

To try the optional full build mode locally: `pwsh scripts\package-full.ps1 -Commit local` (runs the self-contained publishes).

---

## 6. Install and first run (Lite)

1. Install the **.NET 8 Desktop Runtime (x86)** if it is not already installed (the x64 runtime alone is not enough, OasisBot and the Manager are x86).
2. Download `OasisManager-Lite.zip` from the `latest-update` release (or the Actions run artifact) and extract it to a writable folder, for example `C:\Games\OasisManager`. You should see `OasisManager\OasisManager.App.exe` and `OasisManager\Bot\OasisBot.exe`.
3. Run `OasisManager\OasisManager.App.exe`. Windows SmartScreen may warn because the build is not code-signed; choose "More info → Run anyway" only if you trust the source. The Manager itself does not need administrator rights.
4. On first launch the Manager opens on the Dashboard. The profile list starts with a single `Default` profile; use **Add** in the sidebar to create more.
5. Click **Launch OasisBot**. The Manager prepares `%LOCALAPPDATA%\OasisManager\Profiles\Default\Runtime`, starts the official `OasisBot.exe` there and switches to the **Original Bot** page.
6. On the very first run, finish OasisBot's own Silkroad folder prompt and log in **yourself** in the embedded Original Bot window (account, password, captcha, character selection). The Manager never types credentials, solves captchas or picks characters.
7. Wait for the character to load. The Dashboard then shows the character name and agent status. Choose a botbase in the Original Bot page if needed, then click **Start bot** in the sidebar. If the agent is not connected or no character is loaded, Start bot shows a clear error instead of doing anything silently.
8. Use **General / Skills / Protection** for the whitelisted settings; use the **Original Bot** page for everything else (see Coverage).
9. Closing the Manager closes the OasisBot process it launched.

### Using an existing OasisBot 2.10.1 folder

Settings → **Choose OasisBot 2.10.1 folder…** accepts another folder only if it contains `OasisBot.exe`, `RSBot.Core.dll` and reports version 2.10.1. The Manager copies `OasisManager.Bridge.dll` and `OasisManager.Shared.dll` into that folder's `Data\Plugins` on launch (hash-compared first). **Use bundled Bot folder** switches back. Profile data still lives under `%LOCALAPPDATA%\OasisManager\Profiles`, never inside the selected bot folder.

---

## 7. Change detection and CI

`.github/workflows/ci.yml` runs on Windows for pushes to `main` and manual dispatch. It intentionally does not build pull requests; this avoids building the same change once for the PR and a second time after merge. The single main-branch run performs tests, package verification and publishing.

1. `scripts/detect-changes.ps1 -SelfTest` (change-detection rules are unit-tested in CI).
2. Classifies the diff:
   - `src/OasisManager.App/**`, `src/OasisManager.Updater/**` → Manager build + packages.
   - `src/OasisManager.Bridge/**` → Bridge build + incremental update only.
   - `src/OasisManager.Shared/**` → both Manager and Bridge.
   - `patches/**`, `scripts/**`, `.github/**`, `Directory.Build.props`, `VERSION`, `.gitmodules`, `OASISBOT_REF.json`, or unknown paths → full rebuild.
   - `README.md`, `QUICKSTART-ar.md`, `docs/**`, `.gitignore` only → **no binary rebuild, no release**.
3. A main push with no valid base commit or a manual `full_build` dispatch → full rebuild.
4. Restores, runs the protocol tests, downloads and hash-verifies the official OasisBot portable (cached), builds only what is needed, packs `OasisManager-Lite.zip` + `OasisManager-AutoUpdate.zip` + `OasisManager-Update.zip` + `update-manifest.json`, and runs `scripts/verify-package.ps1`.
5. The `release` job (only on pushes to `main`, least-privilege `contents: write`) downloads the previous `OasisManager-AutoUpdate.zip` as baseline, uploads the new packages to the `latest-update` release and uploads `update-manifest.json` **last** so clients never see a manifest pointing at a missing zip.

Versioning: `VERSION` holds the base version (e.g. `1.0.0`); CI appends the run number (`1.0.0.12`) so every published build is newer than the previous one and auto-update triggers for Manager and Bridge-only changes alike.

Manual full builds: **Actions → Build, Test and Release → Run workflow**, tick *Force a full rebuild* and/or *Also build Full Portable*.

---

## 8. Automatic updates

- On startup (after 4 s) and every 6 hours the Manager fetches `https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/update-manifest.json`, validates it (version, commit, SHA-256 format, size limit, HTTPS GitHub release URL under this repository) and compares versions.
- Sidebar shows the status: checking, up to date, update available, downloading (with progress), installing, or error. **Check for updates** re-checks; **Install update and restart** appears only when a verified update is available.
- Install flow: download to `%LOCALAPPDATA%\OasisManager\updates\OasisManager-AutoUpdate-<version>.zip.download` → enforce the size limit → verify size and SHA-256 → write `updates\update-plan.json` → start `OasisManager.Updater.exe --plan <plan>` → Manager closes (stopping any running bot first).
- `OasisManager.Updater.exe` waits for the Manager PID to exit (up to 90 s), re-verifies the package, extracts only whitelisted entries (zip-slip and size/entry-count limits), backs up replaced files, applies the files, deletes the plan/zip and restarts the Manager. On any failure it rolls back, writes `%LOCALAPPDATA%\OasisManager\update.log` and restarts the existing Manager untouched.
- Exit codes: `0` success, `1` apply failed or was rolled back (the existing Manager is restarted untouched), `2` invalid plan, `3` the Manager did not exit in time, `4` the Manager executable could not be found/restarted, `5` unexpected updater error (see `src/OasisManager.Updater/Program.cs` and `update.log`).
- Profiles, user data, logs and the OasisBot binaries are never modified by an update. If the Manager is installed under a protected folder (e.g. `Program Files`), updates cannot overwrite files there; keep it in a user-writable folder.

---

## 9. Tests

```powershell
dotnet test tests\OasisManager.Tests\OasisManager.Tests.csproj --nologo
```

Covered: protocol serialization and error shapes, NDJSON framing limits, handshake/authentication success and failure, pipe client/server behaviour, settings catalog whitelist and defaults, coverage matrix honesty rules, manifest validation, SHA-256/size verification, update plan/apply/rollback against temporary folders, change-detection self-test.

---

## 10. Troubleshooting

| Symptom | What to do |
| --- | --- |
| `OasisManager.App.exe` does not start or shows a .NET error | Install the **.NET 8 Desktop Runtime (x86)**. The Lite package is x86 and framework-dependent. |
| "The bundled OasisBot 2.10.1 folder is missing or incomplete" | The Lite zip must be fully extracted including `OasisManager\Bot\…`. Re-extract; do not run the exe from inside the zip. Or select a complete OasisBot 2.10.1 folder in Settings. |
| "OasisBot 2.10.1 is required, but … contains version …" | The chosen folder is a different version or a modified build. Select the official 2.10.1 Portable folder or reset to the bundled Bot. |
| Start bot says "Agent server is not connected" | Log in through the **Original Bot** page first and make sure the agent server is running inside OasisBot. |
| Start bot says "Character is not loaded" | Finish logging in and wait until the character is fully in game; then pick a botbase in Original Bot if needed. |
| Original Bot page keeps saying "Waiting for the OasisBot main window" | OasisBot is still on its splash screen, a first-run Silkroad folder prompt, or a modal dialog. Finish that prompt in the original window (it is the separate window until the main window appears). Check `logs\manager.log` and `manager-crash.log`. |
| "Separate window fallback (embedding was not possible)" | The OasisBot window rejected embedding. Use **Show Original UI** / **Hide Original UI** in the sidebar; the separate window is minimized first so it does not pop up unexpectedly. Restart the Manager to retry embedding. |
| Skills/Protection pages show "Log in through the Original Bot page first" | Those settings are stored per character. Connect the Bridge and load a character; the pages refresh automatically. |
| Settings show "Saving…" then revert | The Bridge rejected the value (out of range, or a state that does not allow the change). The reason is displayed in the banner above the settings. |
| Update check fails | Check the internet connection and that `latest-update` release exists on GitHub. The error detail is shown in the sidebar and logged. The Manager keeps working. |
| Update installed but version did not change | Look at `%LOCALAPPDATA%\OasisManager\update.log`. If the install folder is read-only (e.g. `Program Files`), move the folder to a writable location. |
| Another OasisBot is already running / files locked when launching | Close every OasisBot window for that profile and any external OasisBot that uses the same Bot folder; the Manager only runs one session at a time. |
| Antivirus or SmartScreen warning | The build is unsigned. Builds come from GitHub Actions in this repository; verify the SHA-256 in `update-manifest.json` if in doubt. |
| Need the full log | `%LOCALAPPDATA%\OasisManager\logs\manager.log`, `logs\bridge.log`, `update.log`, `manager-crash.log`. Tokens and passwords are never logged. |
| Manager crashed | The crash handler stops the launched bot process and writes `%LOCALAPPDATA%\OasisManager\manager-crash.log`. Attach that file to an issue. |

---

## 11. Security notes

- The Bridge listens only on a per-process Named Pipe with `PipeOptions.CurrentUserOnly`; there is no network listener.
- Pipe name and token are random per launch and passed via environment variables only; the token is never written to logs, files or the manifest.
- The Manager only allows whitelisted operations and whitelisted setting names; the Bridge validates types and ranges again on its side.
- File names in update packages are validated against a strict whitelist; paths are normalized and confined to the installation folder; packages are size-limited and SHA-256-verified before and after download.
- The Manager never stores or transmits game account credentials; you type them only into the original OasisBot window.

## 12. License / third parties

This repository contains only the Bridge plugin, the Manager and its tooling. OasisBot 2.10.1 is distributed by its own authors under their license; the Lite package bundles their unmodified official portable plus the two Bridge DLLs. WPF-UI and CommunityToolkit.Mvvm are used under their respective licenses (MIT).
