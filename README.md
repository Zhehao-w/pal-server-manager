<div align="center">
  <img src="PalServerManager.WinUI/Assets/ManagerIconCircular.png" alt="PalServerManager icon" width="112" height="112">
  <h1>PalServerManager</h1>
  <p>A lightweight Windows manager for Palworld Dedicated Servers, with multi-world management, per-world settings, safe switching, backups, rollback, and save migration.</p>

  <p>
    <a href="https://github.com/Zhehao-w/pal-server-manager/releases/latest"><img alt="Latest GitHub release" src="https://img.shields.io/github/v/release/Zhehao-w/pal-server-manager?display_name=tag&sort=semver"></a>
    <a href="https://github.com/Zhehao-w/pal-server-manager/actions/workflows/ci.yml"><img alt="CI status" src="https://github.com/Zhehao-w/pal-server-manager/actions/workflows/ci.yml/badge.svg"></a>
    <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/github/license/Zhehao-w/pal-server-manager"></a>
    <img alt="Platform: Windows x64" src="https://img.shields.io/badge/platform-Windows%20x64-0078D4">
    <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4">
  </p>
</div>

## Overview

PalServerManager is an unofficial WinUI 3 desktop utility for people who run a local **Palworld Dedicated Server** on Windows and want to manage multiple worlds without mixing Manager state with their server installation. It is not affiliated with or endorsed by Pocketpair.

## Features

- Manage multiple Palworld worlds from one registered server installation.
- Attach an existing active `SaveGames\0` world in place without modifying its saves or game configuration.
- Import external saves through a complete copy-and-verify process; the original external source remains untouched.
- Import unregistered noncanonical saves already inside the managed SaveGames into a verified canonical folder, with safe cleanup of an eligible old container only after registration succeeds.
- Adopt copied canonical parked worlds such as `0 - Slot NNN - <tag>` in place during fresh-PC migration.
- Maintain a separate settings profile for each world.
- Switch worlds safely with identity checks, transaction records, protective backups, and rollback.
- Delete an inactive world only after validating it and creating a verified recovery snapshot.
- Protect updates and other sensitive operations with integrity and recovery checks.
- Monitor server health and players, and save, stop, restart, or schedule server actions.
- Prevent automatic system sleep while the Manager monitors a running server. The display can still turn off.
- Keep local-only Manager registration and state separate from PalServer data.

## Download

Download [**PalServerManager.exe**](https://github.com/Zhehao-w/pal-server-manager/releases/latest/download/PalServerManager.exe) for Windows x64 and save it in a dedicated writable folder separate from PalServer. See the [v3.1.3 release and upgrade notes in Chinese](docs/v3.1.3.md).

The single executable includes .NET 10 and the Windows App SDK. The first launch extracts runtime files to a per-user cache. Portable data stays in `Data\` beside the EXE. Open **管理设置 → 关于与许可** for the embedded license and asset notices.

To verify the download, compare the PowerShell output below with `SHA256SUMS.txt` from the [same release](https://github.com/Zhehao-w/pal-server-manager/releases).

```powershell
Get-FileHash .\PalServerManager.exe -Algorithm SHA256
```

### Upgrading from v3.x

Exit the Manager and replace only `PalServerManager.exe` in its current folder. Keep `Data`, `.data-location.json` and any installed tools in place. If you use AppData, keep using the same data location. Check the active world after reopening. Exiting cancels pending Manager schedules, so set any needed shutdown time again.

### Upgrading from v2.5.0

1. Save and stop PalServer and exit the old Manager. Make independent copies of the complete `Pal\Saved` folder and `%LOCALAPPDATA%\PalServerManager`. Keep the v2.5.0 application folder until you have tested the upgrade.
2. On the same Windows account, run the new EXE in a fresh writable folder outside PalServer. The Manager detects the existing AppData registration. If prompted, choose the original AppData copy. If the world list is empty or unexpected, stop and check the data location before attaching or importing anything.
3. Verify the server path, active UID, parked worlds and settings. Check launch configuration, then test joining, saving and restarting. Review **管理设置 → 备份空间** because automatic retention is enabled by default.
4. Optionally [move to portable data](#data-location-and-moving-to-another-pc) after verification. Treat SteamCMD migration as a separate step. Swapping back to the old EXE alone does not undo changes to settings or saves.

### Upgrading from v2.8 or v2.9

Close the Manager and put PalServerManager.exe in the old Manager folder. Launch the new EXE instead of the old WinUI launcher. Preserve .data-location.json if present. Keep your existing `Data\` folder and any separately installed tools. If you use AppData, leave it in place. Your Steam desktop server can keep running from its current location. If an older Manager started a separate KeepAwake helper, that helper can stay active until the server process exits. Restart the server once to switch fully to Manager-owned sleep protection. To switch to Manager-controlled updates, [migrate to SteamCMD](#install-migrate-or-update-with-steamcmd) after saving and stopping the server.

## Requirements

- Windows x64
- [Visual C++ Redistributable (x64)](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist)

## Quick Start

1. Save the downloaded EXE in its own writable folder outside PalServer.
2. Run `PalServerManager.exe`.
3. To install a new server, see [SteamCMD setup](#install-migrate-or-update-with-steamcmd). Otherwise, select your server's `PalServer.exe` (or use **Auto Detect**).
4. Setup checks the server installation, current world identity and launch configuration separately. Choose **接入并继续** (“Attach and continue”) once the world check passes. Attaching registers the existing `SaveGames\0` world in place; it does not change saves or configuration.
5. Use **扫描与导入** to find additional local worlds or import from another folder. Double-click a world to start it.
6. Use **检查启动配置** (“Check launch configuration”), fix any reported issue, then select a world and start the server.

If an existing desktop Steam server has not created a world yet, start it once outside the Manager, wait for the first save, stop it, and then recheck in the Manager.

## Install, migrate, or update with SteamCMD

Existing installations from the Steam desktop app continue to work. Update those in Steam, or use the Manager to install an independent SteamCMD server. The Manager does not edit Steam library manifests, require a Steam account, or update a desktop Steam directory.

- **Install** — In **服务器设置**, choose **安装新服务器…**. Type or browse for two separate writable folders outside Steam libraries. Use an empty server folder such as `D:\PalServers\Palworld`. Allow several GB for downloads and extra space for migration. You can also install the tool separately under **管理 SteamCMD…**. The Manager checks Valve's signature with Windows PowerShell, uses anonymous access for App ID 2394010, and verifies the installed build and executables.
- **First world** — Choose **初始化服务器…** to configure local REST, launch PalServer, verify and save the new world, then shut down gracefully. Cancelling stops the wait and may leave PalServer running. You can also run it manually once. Recheck the world and select **接入并继续**.
- **Migrate** — Save and stop the desktop Steam server, select it, then choose **迁移到 SteamCMD…**. Enter supported Steam launch options manually, including any custom `-port`. Check external mods before starting. The Manager copies and verifies the complete `Pal\Saved` tree, including parked worlds, configuration and native backups. The result shows the installed build, copied world and player counts, and the active world UID when available. The source stays intact. Files outside that tree, including some mods, need separate installation. Existing registrations retain their ID, Manager settings and snapshots. Even on first attachment the Manager checks for a running server at the old path. Verify the new worlds, settings and connections before retiring the old copy.
- **Update** — The world picker and dashboard show newer public builds. The dashboard checks again every six hours. Use **管理设置 → 服务器安装与更新…** to check manually. Confirming an update saves and stops the managed server and verifies a protection snapshot before downloading. You can start the current world after verification or leave it stopped. An interrupted update blocks launch until recovery. Retry keeps the required build even if Steam is temporarily unavailable. World snapshots cannot restore Steam binaries.
- **Move** — Keep the server's `.pal-manager-*` files. Tools inside the Manager folder use relative paths. After moving, use **重新定位 SteamCMD…** to confirm the tool on the new machine or select a new directory.

**After moving the server:** a Windows Firewall rule that names the old executable does not follow the new path. Use the migration result or **服务器安装与更新…** to copy the program path and open firewall settings. Confirm any suggested path against the actual UDP listener after starting. If friends can no longer connect, open **Windows Defender Firewall with Advanced Security → Inbound Rules**, review the old rule, and create a custom inbound rule scoped to the new executable that actually listens (often `Pal\Binaries\Win64\PalServer-Win64-Shipping-Cmd.exe`), the existing game UDP port (default 8211), and the same network profiles and source restrictions as before. Do not open REST or RCON. The Manager makes no firewall or router changes. See [Microsoft firewall guidance](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/create-an-inbound-port-rule) and the [Pocketpair server guide](https://docs.palworldgame.com/getting-started/deploy-dedicated-server/).

**Before inviting players back**, start the migrated world and check the server name, world UID, player progress and game port. Save, restart and reconnect to confirm the same world loads. Keep the old server stopped during these checks. The two copies do not sync, so starting the old copy later can split player progress.

## Launch configuration and REST

The **检查启动配置** button is available during server setup, in the world picker, and in the main window. It checks the selected local installation and reports specific problems without changing files. Manager-initiated launches, including restart and restore-and-start, also check configuration before changing saves or shutting down a running server. When PalServer is stopped, the check flags a REST port already in use. If you see a conflict, choose an unused TCP port and recheck. Start the server to verify the actual REST connection. When the selected managed server is already running, the main-window check also tries its local REST `info` endpoint and matches the returned world UID.

1. Stop PalServer normally. For an existing UTF-8 configuration, choose **快速修复** (or **修改 REST**), enter a port and password, then **保存并复查**. Leave the password blank to keep a valid existing one. This enables REST and atomically updates the INI without creating a backup. For managed worlds use the world picker or main window. Resolve conflicting world IDs or duplicate settings manually first.
2. For manual changes, use **用记事本打开配置** or open that INI yourself. For a new installation with no settings file, copy `DefaultPalWorldSettings.ini` from the PalServer directory to `Pal\Saved\Config\WindowsServer\PalWorldSettings.ini`; do not replace an existing file with the template. Let the server generate `GameUserSettings.ini` and its first save before setup, if needed.
3. In the existing `OptionSettings=(...)` line under `[/Script/Pal.PalGameWorldSettings]`, set `RESTAPIEnabled=True`, set a nonempty double-quoted `AdminPassword` of your own, and set `RESTAPIPort=8212` or another unused TCP port. Update existing keys instead of adding duplicates. Save the file, recheck, and start the server to load the changes. If the connection test reports an authentication failure on a running server, make sure it was restarted after the last INI edit.
4. The Manager verifies the local TCP listener belongs to the selected installation before sending REST credentials to `127.0.0.1`. If the world UID does not match, check the active world, REST port and running process before retrying. Do not forward or expose the REST port to the internet. The check never modifies firewall settings or displays the password.

See Pocketpair’s [dedicated server settings](https://docs.palworldgame.com/settings-and-operation/configuration/) for background.

## Changes in 3.1.3

- Fixed a blank world list and WinUI crashes in the single-file build. Package checks now verify the bound list and active selection with two synthetic worlds.
- Startup and world list failures now record the exception type, error code and stack trace in `Logs/Startup.log` under the selected Manager data folder.

## Changes in 3.1.2

- **Scheduled shutdown** applies only to the running server instance. A stop or restart cancels the schedule, even when the same world starts again. The PC stays on by default. Enable **预约关服后关闭电脑** only if you also want Windows to shut down.
- **Save checks** require nonempty `Level.sav` and `LevelMeta.sav`. Incomplete backups are excluded from rollback. Cancelling a deleted-world restore during copying cleans up the partial copy so it won't block startup.
- **Backup space** matches Manager snapshots by world UID and slot number. If you reimport a world under a new number, earlier snapshots remain available for manual cleanup under their original number. They are excluded from rollback and automatic cleanup. Restoring a deleted world requires its original slot to be free and its UID to be unregistered.
- **Dashboard** clears metrics that fail to refresh and marks the update as incomplete. Use **选世界并启动…** to choose and start a world when the server is stopped. The world editor shows only global options present in your INI. Custom imports leave those options alone.

## Changes in 3.1.1

- Imports verify the published files before removing a local source. Save changes check for stale registrations. Failed restores retain unexpected writes for inspection.
- Monitoring and automatic shutdown continue while you view diagnostics or edit world and launch settings. Short notices leave error messages visible.
- Use the update status button to jump to the relevant SteamCMD action. If Steam cannot confirm the build, retry the check or explicitly confirm the risk of stopping the server. Resuming migration keeps the installed launch options.

## Changes in 3.1.0

- **Dashboard** shows the current world, sleep protection, Steam update status and the last successful Manager save this session. On narrow windows the account or UID column collapses. In the picker, **主存档** measures Level.sav and **占用详情** counts the full world on demand.
- **管理设置 → 服务器安装与更新** groups installation, migration, updates and firewall guidance. To finish a migration interrupted after copying, keep both servers stopped and select the same source, SteamCMD tool and target again. **验证并继续接管** checks the origin and compares both Saved trees before continuing. If they differ, preserve both copies and review the differences.
- **启动参数** previews the next command. Optional `-players` overrides the world limit. Community IP and port advertise a public endpoint without changing the local listener. Worker count requires all three threading flags. Leave these unset initially on game version 1.0 or later. Log format and the game data API are optional. See [official launch arguments](https://docs.palworldgame.com/settings-and-operation/arguments).
- **备份空间** separates game storage from Manager snapshots. After stopping the server, select one verified deletion copy and choose **恢复已删除世界**. This restores the world and profile as an inactive slot with the original ID. It preserves the current world, global configuration and recovery copy. Player activity and build history are not rolled back.
- **Automatic shutdown** reports Windows command failures. After Windows accepts a request, the dashboard offers cancellation during the 30-second countdown. Exiting the Manager leaves the Windows shutdown scheduled. Save other work first. Windows may force applications to close.

## Changes in 3.0.1

- Deletion and rollback recheck staged world files before destructive changes. Force stop targets verified processes individually.
- Startup checks flag invalid launch arguments and unfinished SteamCMD updates. Pending Manager settings are saved before exit.
- **备份空间** now lists historical snapshots of unregistered worlds. These are excluded from automatic and rule-based cleanup. Use **删除所选** only after checking the UID and confirming that you no longer need the files.

## What's new in 3.0.0

- **Dashboard** — After a manual stop the Manager stays open. Start the current world, switch worlds or update the server here. To restore the previous behavior, enable **管理设置 → 手动关服后退出管理器**. Force stop and deletion still require confirmation. Scheduled shutdown uses the power-off switch as it stands at execution time.
- **Exit and reconnect** — Closing the window while PalServer is running asks for confirmation. Exiting leaves PalServer running and ends sleep protection, monitoring, idle shutdown and any scheduled shutdown. There is no tray process. Minimize the window to keep these features active. Reopening the Manager detects a running server at the registered path and resumes monitoring and sleep protection. Select the server first if you have multiple registrations. Cancelled schedules are not restored.
- **Server tools** — In **管理设置**, choose **服务器诊断** for installation, disk space, world, REST and firewall checks. Use **启动参数** to change supported options for the next Manager launch. Set the game port, public port, public IP, community listing and thread options individually. Review the command preview or choose **恢复默认参数** to clear all overrides. Save to apply on the next launch. Review firewall rules after changing the game port.
- **World settings** — Search by label, description or INI key, select a category, or enable **仅看未保存**. The reset arrow loads a single world option from the installed game defaults. Save to apply your edits. If another program changes the files during editing, reopen the editor before saving.
- **Backup space** — Open **管理设置 → 备份空间** to filter by world and snapshot type. **按规则清理** applies the saved rules to the filtered list. **删除所选** removes an explicit selection. Both show a confirmation with the estimated space to reclaim. Deleted-world recovery copies require manual selection and may be the only copy left. Game backups are read-only.
- **Automatic cleanup is on by default.** Each world keeps up to three pre-update and three pre-rollback snapshots for up to 90 days. Exceeding either limit makes older copies eligible. The newest of each type is protected. A failed integrity check or pending recovery blocks cleanup. The Manager checks once per day at startup and checks the affected type after a new update snapshot or successful rollback. Review the log for removals. Change the limits or disable automatic cleanup under **清理设置 → 保存规则** for the current server.
- **Space warnings** appear at 10 GB of Manager backups or below 5 GB free on the backup drive. These thresholds never trigger extra deletions. Directory usage includes incomplete copies and recovery archives, while the filtered list also shows game backups stored separately.
- **Update protection** — SteamCMD build IDs now participate in world protection, including content-only updates. A matching pre-update snapshot can be reused after its world data, local overrides and settings have been verified. After an update the Manager rechecks the installed build, launch arguments, current world and local configuration before offering to start. If a check fails, open diagnostics from the result dialog.

## Data location and moving to another PC

New setups store Manager state in `Data\` next to the application. It includes registrations, per-world settings, logs and Manager snapshots. Existing installations keep using `%LOCALAPPDATA%\PalServerManager` until you explicitly migrate.

- Stop all registered PalServers. In setup, open **数据位置… → 迁移到便携目录**. It copies and verifies the data without changing game files or deleting the old copy. If the copy is interrupted, keep the source and retry; two existing data sets are never merged. When prompted, compare server names, world counts and registry timestamps. Leave **记住此次选择** checked to save the choice for this installation. If the remembered folder disappears, restore it or explicitly select another copy. If the other registration changes, Manager asks again. **数据位置… → 下次重新选择数据目录** clears the choice.
- Choose **重启并使用便携数据**, or reopen Manager and choose **使用便携数据**. Changes to the old folder after migration are not synchronized. If the migration is still verifiable, you can keep the old copy (the default) or choose **验证旧副本…** and separately confirm permanent deletion of the displayed AppData directory, including its old backups. Cleanup refuses when verification fails. It does not delete the current Data or any PalServer files. To try later, open **数据位置… → 验证旧副本…** in portable mode.
- For later moves, exit Manager and stop PalServer, then copy **both complete folders**: the Manager folder (including `Data\`) and the PalServer folder (including `Pal\Saved`). Don't move a server mid-transaction. When replacing the Manager EXE, keep your existing `Data\`.
- If the PalServer location changes, choose **重新定位…** and select its new `PalServer.exe`. Manager checks the worlds before updating the path and retains the original registration. If the old path is still reachable, use **管理设置 → 服务器设置…** before starting the server, or launch `PalServerManager.exe --setup` directly.

If you only have an existing PalServer folder and **no** Manager data, use **接入并继续** to register its current world first. The Manager picks a free slot number, skipping parked folders already on disk. Use **扫描与导入** for the remaining worlds. When a folder such as `0 - Slot NNN - <tag>` can be registered in place, the Manager keeps its number and label. Use **修改标签** after registration to rename it.

External worlds use the safe copy-and-verify import path, and their original source remains untouched. An unregistered noncanonical source already inside the current managed SaveGames is also copied and verified into a canonical folder. After successful registration, its old container may be removed only if it is unchanged and contains no extra content; cleanup failure does not invalidate the successfully imported copy. Stop PalServer before importing worlds.

## Data & Safety

Manager state lives under one chosen data root and remains separate from PalServer saves and configuration. `SaveGames\0` is always the active game world. If the registration file is missing but old Manager state is present, Manager stops rather than overwriting it or creating a new identity.

Operations fail closed when world identity is ambiguous, Manager state is incomplete, or recovery work remains unresolved. Rescanning is read-only and does not guess which data is authoritative. World switching uses a transaction journal. Rollback and inactive-world deletion also create verified protective snapshots.

When a managed settings profile takes precedence, `WorldOption.sav` or `WorldOptions.sav` overrides are backed up and disabled under a reversible name rather than silently deleted. Keep independent backups of important worlds.

## Palworld 1.1

The manager targets the [1.1.0 dedicated server guide](https://docs.palworldgame.com/). REST compatibility is checked with synthetic responses. Before upgrading a live world, stop PalServer and back up both `PalServer/Pal/Saved` and the active Manager data folder shown under **数据位置…** (`Data\` or `%LOCALAPPDATA%\PalServerManager`) independently. Test a copy on Windows through start, save, shutdown and reload.

Version detection now includes the Shipping binaries. Expect a one-time snapshot prompt for each existing world, and another after a restore. The game version comes from REST after launch. A snapshot restores world data, not server binaries.

## Build and Test

Build on Windows x64 with the .NET 10 SDK. Windows App SDK and other package dependencies are restored through NuGet. From the repository root:

```powershell
dotnet restore .\pal-server-manager.slnx -p:Configuration=Release
dotnet build .\pal-server-manager.slnx -c Release --no-restore
dotnet run --project .\PalServerManager.RegressionTests\PalServerManager.RegressionTests.csproj -c Release --no-build
dotnet publish .\PalServerManager.WinUI\PalServerManager.WinUI.csproj -c Release -o .\artifacts\WinUI
```

Release builds use partial trimming and source-generated JSON metadata. Register new serialized types in `ManagerJson`. Run `.\.github\scripts\Test-Package.ps1 -PublishDir .\artifacts\WinUI` to check the single EXE, cold and warm startup, bundled resources and settings round-trip on Windows.

For a version tag, Release reuses the tested Windows executable from a successful main push at the same commit. It waits up to 7½ minutes for pending CI. Missing, cancelled or expired builds trigger a full build and test. A failed CI run or a timeout stops publication.

To run selected tests, append a name filter such as `-- "1.1 REST"` to the test command. A filter matching no tests exits with an error.

Regression tests use disposable synthetic server and state roots. Never point them at a real PalServer installation or a user's LocalAppData. Generated `artifacts/` output is excluded from Git.

## License & Asset Notice

PalServerManager source code is available under the [MIT License](LICENSE). The circular project icon is derived from user-supplied artwork; see the existing provenance and third-party IP notes in [docs/ASSETS.md](docs/ASSETS.md). The source license does not grant rights to third-party Palworld characters or trademarks.

Before sharing diagnostics, review [SECURITY.md](SECURITY.md) and remove saves, configuration, passwords, player identities, logs, and Manager runtime state.
