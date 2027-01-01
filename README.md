# Viewer

A lightweight native Windows file and web-resource viewer with a browser-like interface. Viewer does not embed a browser engine.

## Current scope

- Native WPF window with tabs, address bar, navigation, refresh, bookmarks, and bookmark bar.
- `viewer://newtab` displays `Placeholder`.
- `file://` displays `No library yet` until format libraries are added.
- `http://` and `https://` perform a bounded network fetch and display `Fetch success` or `Failed to fetch` above `No library yet`.
- Built-in GitHub Releases update checker.
- Windows x64 portable ZIP release only; no installer.

## Build

Requires the .NET 10 SDK on Windows:

```powershell
dotnet build Viewer.sln -c Release
dotnet publish src/Viewer/Viewer.csproj -c Release -r win-x64 --self-contained true
```

The release workflow publishes a portable ZIP containing `Viewer.exe` and `Viewer.Updater.exe`.

## Update design

Viewer checks the latest stable GitHub Release. It downloads the portable ZIP and its SHA-256 sidecar, verifies the archive before extraction, stages the new `Viewer.exe` beside the running application, and delegates replacement to the separate updater helper. The helper waits for Viewer to exit, atomically replaces the executable, and restarts it. User data is stored separately under the user's local application data directory.

## Project status

Early foundation build. File-format rendering libraries will be integrated in later stages.
