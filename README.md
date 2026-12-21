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
- Use KeepAwake to prevent the PC from sleeping while the server is running.
- Keep local-only Manager registration and state separate from PalServer data.

## Download

Download the current `PalServerManager-vX.Y.Z-win-x64.zip` from the **[latest GitHub Release](https://github.com/Zhehao-w/pal-server-manager/releases/latest)**. Extract it to a writable folder separate from PalServer, then run `PalServerManager.WinUI.exe`.

Official release archives are framework-dependent Windows x64 builds produced by GitHub Actions. They are not installers.

## Requirements

- Windows x64
- [.NET 10 Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [Windows App SDK 2.4 runtime](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads)
- [Visual C++ Redistributable (x64)](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist)

## Quick Start

1. Download the latest release ZIP and extract it.
2. Run `PalServerManager.WinUI.exe`.
3. Select your server's `PalServer.exe` (or use **Auto Detect**).
4. Setup checks the server installation, current world identity and launch configuration separately. Choose **接入并继续** (“Attach and continue”) once the world check passes. Attaching registers the existing `SaveGames\0` world in place; it does not change saves or configuration.
5. Import any additional saves you want to manage.
6. Use **检查启动配置** (“Check launch configuration”), fix any reported issue, then select a world and start the server.

If PalServer has not created a world yet, start it once outside the Manager, wait for the first save, stop it, and then recheck in the Manager.

## Launch configuration and REST

The **检查启动配置** button is available during server setup, in the world picker, and in the main window. It checks the selected local installation and reports specific problems without changing files. Manager-initiated launches, including restart and restore-and-start, also check configuration before changing saves or shutting down a running server. An offline pass is not a successful launch. When the selected managed server is already running, the main-window check also tries its local REST `info` endpoint and matches the returned world UID.

1. Stop PalServer normally. For an existing UTF-8 configuration, choose **快速修复** (or **修改 REST**), enter a port and password, then **保存并复查**. Leave the password blank to keep a valid existing one. This enables REST and atomically updates the INI without creating a backup. For managed worlds use the world picker or main window. Resolve conflicting world IDs or duplicate settings manually first.
2. For manual changes, use **用记事本打开配置** or open that INI yourself. For a new installation with no settings file, copy `DefaultPalWorldSettings.ini` from the PalServer directory to `Pal\Saved\Config\WindowsServer\PalWorldSettings.ini`; do not replace an existing file with the template. Let the server generate `GameUserSettings.ini` and its first save before setup, if needed.
3. In the existing `OptionSettings=(...)` line under `[/Script/Pal.PalGameWorldSettings]`, set `RESTAPIEnabled=True`, set a nonempty double-quoted `AdminPassword` of your own, and set `RESTAPIPort=8212` or another unused TCP port. Update existing keys instead of adding duplicates. Save the file, recheck, and start the server to load the changes. If the connection test reports an authentication failure on a running server, make sure it was restarted after the last INI edit.
4. The Manager connects to `127.0.0.1`. Do not forward or expose the REST port to the internet. The check never modifies firewall settings or displays the password.

See Pocketpair’s [dedicated server settings](https://docs.palworldgame.com/settings-and-operation/configuration/) for background.

## What's new in 2.7.1

- Added the launcher’s local configuration check and guidance.
- A restore validates the selected backup before stopping a running server, then validates again before replacing save data. Older snapshot profiles retain their archived values and use the current profile only for settings introduced after the archived schema.
- Failed world creation preserves any profile it did not create. Historical backup JSON no longer blocks normal startup; the selected archive is checked at restore time.
- Monitoring retries after a failed first refresh, and the dashboard reports actual KeepAwake confirmation rather than assuming a running server is protected. Atomic file writes release their lock even if temporary-file cleanup fails.

## Data location and moving to another PC

New setups store Manager state in `Data\` next to the application. It includes registrations, per-world settings, logs and Manager snapshots. Existing installations keep using `%LOCALAPPDATA%\PalServerManager` until you explicitly migrate.

- Stop all registered PalServers. In setup or the world picker, open **数据位置… → 迁移到便携目录**. It copies and verifies the data without changing game files or deleting the old copy. If the copy is interrupted, keep the source and retry; two existing data sets are never merged. The Manager remembers an explicit choice for this installation and asks again if the other registration changes; **数据位置… → 下次重新选择数据目录** clears the choice.
- Reopen Manager and choose **使用便携数据**. If the migration is still verifiable, you can keep the old copy (the default) or choose **验证旧副本…** and separately confirm permanent deletion of the displayed AppData directory, including its old backups. Cleanup refuses when verification fails. It does not delete the current Data or any PalServer files. To try later, open **数据位置… → 验证旧副本…** in portable mode.
- For later moves, exit Manager and stop PalServer, then copy **both complete folders**: the Manager folder (including `Data\`) and the PalServer folder (including `Pal\Saved`). Don't move a server mid-transaction. When updating the Manager ZIP, keep your existing `Data\`.
- If the PalServer location changes, choose **重新定位…** and select its new `PalServer.exe`. Manager checks the worlds before updating the path and retains the original registration. If the old path is still reachable on the same PC, don't start that copy by accident: close Manager, then run `PalServerManager.WinUI.exe --setup` to choose **重新定位…** before using the new copy.

If you only have an existing PalServer folder and **no** Manager data, use **接入并继续** to register its current world first. Then import any additional copied slots. Where safe, the Manager adopts copied canonical folders such as `0 - Slot NNN - <tag>` in place.

External worlds use the safe copy-and-verify import path, and their original source remains untouched. An unregistered noncanonical source already inside the current managed SaveGames is also copied and verified into a canonical folder. After successful registration, its old container may be removed only if it is unchanged and contains no extra content; cleanup failure does not invalidate the successfully imported copy. Stop PalServer before importing worlds.

## Data & Safety

Manager state lives under one chosen data root and remains separate from PalServer saves and configuration. `SaveGames\0` is always the active game world. If the registration file is missing but old Manager state is present, Manager stops rather than overwriting it or creating a new identity.

Operations fail closed when world identity is ambiguous, Manager state is incomplete, or recovery work remains unresolved. Rescanning is read-only and does not guess which data is authoritative. World switching uses a transaction journal. Rollback and inactive-world deletion also create verified protective snapshots.

When a managed settings profile takes precedence, `WorldOption.sav` or `WorldOptions.sav` overrides are backed up and disabled under a reversible name rather than silently deleted. Keep independent backups of important worlds.

## Palworld 1.1

The manager targets the [1.1.0 dedicated server guide](https://docs.palworldgame.com/). REST compatibility is checked with synthetic responses. Before upgrading a live world, stop PalServer and back up both `PalServer/Pal/Saved` and `%LOCALAPPDATA%\PalServerManager` independently. Test a copy on Windows through start, save, shutdown and reload.

Version detection now includes the Shipping binaries. Expect a one-time snapshot prompt for each existing world, and another after a restore. The game version comes from REST after launch. A snapshot restores world data, not server binaries.

## Build and Test

Build on Windows x64 with the .NET 10 SDK. Windows App SDK and other package dependencies are restored through NuGet. From the repository root:

```powershell
dotnet restore .\pal-server-manager.slnx
dotnet build .\pal-server-manager.slnx -c Release --no-restore
dotnet run --project .\PalServerManager.RegressionTests\PalServerManager.RegressionTests.csproj -c Release --no-build
dotnet publish .\PalServerManager.WinUI\PalServerManager.WinUI.csproj -c Release -r win-x64 --self-contained false -o .\artifacts\WinUI
dotnet publish .\PalServer-KeepAwake.Native\PalServer-KeepAwake.Native.csproj -c Release -r win-x64 --self-contained false -o .\artifacts\WinUI\Helpers
```

To run selected tests, append a name filter such as `-- "1.1 REST"` to the test command. A filter matching no tests exits with an error.

Regression tests use disposable synthetic server and state roots. Never point them at a real PalServer installation or a user's LocalAppData. Generated `artifacts/` output is excluded from Git.

## License & Asset Notice

PalServerManager source code is available under the [MIT License](LICENSE). The circular project icon is derived from user-supplied artwork; see the existing provenance and third-party IP notes in [docs/ASSETS.md](docs/ASSETS.md). The source license does not grant rights to third-party Palworld characters or trademarks.

Before sharing diagnostics, review [SECURITY.md](SECURITY.md) and remove saves, configuration, passwords, player identities, logs, and Manager runtime state.
