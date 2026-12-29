# Foxhole Multiboxer 2.0

Windows x64 desktop app built with C#, .NET 10 and WPF. Each account uses its own Windows user, Steam client and profile. The game library is shared.

## Run

Launch FoxholeMultiboxer.exe from the workspace root. The single-file build includes its runtime.

- **Accounts** lets you add an existing Windows user or create a managed local standard user. Sign into Steam for each user and complete Steam Guard there. Marking an account as main protects it from automated Steam shutdown.
- **Workflows** saves account selections, launch and close operations, or keep-online rotation. Assign up to eight favorites. The first four appear on the launcher bar.
- **Layouts** captures positions or creates a grid for the selected display. Edit slots by dragging, resizing or entering normalized coordinates. Split a display, fit remaining windows around an anchor, or show desktop guides. Apply one slot or the whole preset. Four favorites and automatic placement are available.
- **Previews** shows live thumbnails. Click to focus a game. Show on desktop opens independent floating previews. Drag a header or resize a corner. Choose a display, grid or row, size, opacity, edge snapping and linked movement or resizing. Save arrangements for reuse.
- **Settings** provides theme, launch options, executable paths, hotkeys, storage reports and diagnostic export.

Layouts and preview positions follow ascending Foxhole process ID. A restarted client can occupy a different slot.

## Application data

Settings, accounts, workflows, layouts, preview arrangements, avatar cache and logs live under %LOCALAPPDATA%\FoxholeMultiboxerV2. The app saves config.json atomically and retains the previous version in config.json.bak. Windows credentials use Credential Manager or a user-scoped DPAPI store. Steam instances reside under %ProgramData%\FoxholeMultiboxerV2\SteamInstances so each Windows user can access its assigned client.

Use **Copy Foxhole settings** to seed managed profiles. Close Foxhole on destination accounts and review the source and destination list before approving the copy. The elevated helper verifies ownership and backs up replaced files.

## Build

Run .\Build.ps1 from this project folder with the .NET 10 SDK. It closes the workspace app, restores dependencies, runs Release tests, publishes the compressed self-contained win-x64 executable under Foxhole Multiboxer\publish, copies it to the workspace root, verifies size and timestamp, then starts it.

See [architecture](ARCHITECTURE.md), [testing](TESTING.md) and [native account findings](NATIVE-ACCOUNT-FINDINGS.md).
