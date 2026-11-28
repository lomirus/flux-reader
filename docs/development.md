# FluxReader development

[Back to the user README](../README.md)

Use this document to build, test, package, and release FluxReader. The project targets Windows 11 only; do not add Windows 10 or legacy compatibility paths.

## Prerequisites

- Windows 11
- The .NET 10 SDK selected by [`global.json`](../global.json)
- Windows SDK 10.0.26100
- Windows App SDK 2.4 Runtime
- Visual Studio with the **WinUI application development** workload, or another editor with PowerShell and the .NET CLI

## Build and run

1. Restore the solution:

   ```powershell
   dotnet restore FluxReader.slnx --configfile NuGet.Config
   ```

2. Build all projects in Release mode:

   ```powershell
   dotnet build FluxReader.slnx --configuration Release --no-restore
   ```

3. Run the unpackaged desktop application:

   ```powershell
   dotnet run --project src\FluxReader\FluxReader.csproj --no-restore
   ```

FluxReader uses the Windows App SDK unpackaged desktop model. Application notifications are registered at startup through `AppNotificationManager.Register()` and do not require manual COM or AUMID setup.

## Test

Run the core test suite after restoring the solution:

```powershell
dotnet test --project tests\FluxReader.Core.Tests\FluxReader.Core.Tests.csproj --configuration Release --no-restore --minimum-expected-tests 1
```

## Architecture

| Area | Choice |
| --- | --- |
| Language and target | C#, .NET 10, `net10.0-windows10.0.26100.0`, minimum Windows platform version `10.0.22000.0` |
| UI | WinUI 3, Windows App SDK component packages, CommunityToolkit.Mvvm |
| Article content | AngleSharp HTML sanitization and WebView2 rendering |
| Data | Microsoft.Data.Sqlite with SQLite WAL |
| Tests and dependencies | MSTest, Microsoft.Testing.Platform, `.slnx`, and NuGet Central Package Management |

Package versions are defined centrally in [`Directory.Packages.props`](../Directory.Packages.props). The default application version is defined in [`Directory.Build.props`](../Directory.Build.props).

```text
src/
  FluxReader.Core/       RSS, Atom, and OPML parsing; content processing and search; no UI dependencies
  FluxReader/            WinUI 3, MVVM, SQLite, refresh, notifications, and system tray
installer/
  FluxReader.Installer/  WiX MSI embedded in Setup
  FluxReader.Setup/      WiX Burn online installer
tests/
  FluxReader.Core.Tests/ Unit tests for core logic
```

## Local state and diagnostics

Application data is stored in `%LOCALAPPDATA%\FluxReader`.

| Path | Purpose |
| --- | --- |
| `reader.db` | Subscriptions, articles, and reading state |
| `settings.json` | Theme, language, refresh interval, and pane widths |
| `Logs\FluxReader-*.jsonl` | Recent session and crash diagnostics |
| `notifications.log` | Notification registration, delivery, or unregistration failures; created only after a failure |
| `notification-icons\`, `WebView2\` | Local notification icon cache and article-view data |

## Unread indicator smoke test

- Pin FluxReader to the taskbar and start it with unread articles. Confirm a red status dot appears on the taskbar button and the tray icon.
- Mark all articles read and confirm both dots disappear. Mark an article unread and confirm both dots return.
- Repeat after restarting the app, minimizing/restoring it, and closing it to the tray and reopening it.
- Restart Windows Explorer while unread articles remain and confirm both indicators are restored.

The taskbar uses `ITaskbarList3.SetOverlayIcon` after `TaskbarButtonCreated`, because pinned buttons can retain their shortcut's base icon despite `AppWindow.SetIcon`. Windows controls the overlay's position. Its 16 px canvas contains a centered 7 px dot so the indicator does not dominate the app icon. The tray continues to use its separate unread icon.

## Content safety boundaries

- RSS, Atom, and OPML parsing disables XML DTDs and external resolution and limits document size.
- Article HTML is sanitized to remove scripts, forms, frames, embedded objects, and unsafe attributes. Only approved elements and HTTP(S) / `mailto:` links remain.
- Article documents enforce `script-src 'none'` through CSP, and WebView2 blocks script resource requests. The script engine is enabled so host-injected animation callbacks can run; article scripts remain blocked. Developer tools and host objects are disabled. Web messages must match both the current host-issued document URL and render version. Article links always open in the system browser.
- Article HTML is served from memory at `http://article.fluxreader.invalid/`, with a unique URL per render and `Cache-Control: no-store` on the HTML only. The stable origin allows WebView2's normal HTTP image cache to be reused across article switches and app restarts, subject to image server cache headers. HTTP preserves support for HTTP images and stylesheets without mixed-content upgrades. Requests to this virtual origin are intercepted locally; unknown and stale document URLs return 404. The document suppresses its virtual Referer; image requests use only the original article's origin under the image request policy.

## Back navigation regression checks

Verify these in the Windows 11 app after changing settings or about page navigation:

- Open About and press the mouse back side button (XBUTTON1) over empty space, the page header, and the GitHub link. Each press must return to the reader, just like the on-screen back arrow.
- Repeat on Settings, including over a selector, a number input, and the scrollable content. Reopen Settings and verify its controls still work.
- Left, right, middle, and forward side button clicks must not close either page. The mouse back side button on the reader must not reopen a closed page.

## Article presentation regression checks

Verify these in the Windows 11 app after changing WebView2 loading or visibility:

- Switch repeatedly between articles in both light and dark themes. Keep the opaque loading layer over the WebView until its first frame; watch for old content, blank frames, or black flashes.
- Confirm the article background matches the WinUI theme surface, including after changing the app or system theme and with external stylesheets enabled. Pass the theme background to the HTML document explicitly; transparent HTML with a dark color scheme can expose Chromium's `#121212` canvas.
- Load an article with an image response delayed by several seconds, then one whose image fails. Text must become visible before the image request completes. The `article.html_first_frame_ready` diagnostic should precede `article.html_navigation_completed` for slow images.
- Include empty and image-only articles. Their loading layer must also be removed after a frame without waiting for images.
- Load an article whose image host requires a website Referer. Image requests without an existing Referer must send the article's origin only, excluding credentials, paths, and query parameters. HTTPS articles must not send it to HTTP images. Switch between articles from different sites and confirm each uses its own origin, including after an article with no valid HTTP(S) link. The virtual document origin must never be sent as a Referer.
- Open an article with an image that sends `Cache-Control: public, max-age=3600`, switch away, and return. Repeat after restarting the app. The image must be reused without another network download. Images marked `no-store` must still be fetched again. Verify HTTP-only images keep their original scheme and load normally.
- Switch again while an article is still loading. A previous article's DOM, frame-ready, or completion notification must not reveal the new article prematurely.
- Confirm article scripts and event handlers cannot run. Do not disable the WebView2 script engine to enforce this: that also prevents the host's animation callbacks and leaves the loading layer waiting indefinitely. Keep sanitization, CSP, and script request blocking in place.

## Build installers

Installer builds require Visual Studio 2026 Build Tools with MSVC for each target architecture and the Windows 11 SDK. MSVC builds the WiX extension that queries Windows for registered App Runtime packages and checks their versions before Setup downloads a runtime installer.

1. Choose a three-part version and build the Setup EXE for each target architecture:

   ```powershell
   .\scripts\Build-Installer.ps1 -Version 1.0.0 -Architecture x64
   .\scripts\Build-Installer.ps1 -Version 1.0.0 -Architecture arm64
   ```

2. After one online build has populated the NuGet assets and prerequisite cache, verify an offline build when needed:

   ```powershell
   .\scripts\Build-Installer.ps1 -Version 1.0.0 -Architecture x64 -Offline
   ```

3. Collect `FluxReaderSetup-{version}-{architecture}.exe` from `artifacts\installers`. The build rejects installers larger than 15 MiB before they can be uploaded.

The build script pins the .NET 10 Runtime, Visual C++ Runtime, and Windows App Runtime 2.4 payloads and caches them by architecture in `artifacts\cache\prerequisites`. Cached files are verified with SHA-256 before reuse. `-Offline` skips restore and fails when either NuGet assets or prerequisite payloads are incomplete.

Setup installs FluxReader to `Program Files\FluxReader`, creates a Start menu shortcut, supports uninstall from **Installed apps**, and upgrades older versions. A machine without the required runtimes needs internet access during installation. The bundle does not create a Windows system restore point; MSI transactional rollback remains enabled.

An MSI cannot overwrite an already published or installed build with the same version. Increment the version whenever published content changes.

## Release

1. Push a unique `vMAJOR.MINOR.PATCH` tag:

   ```powershell
   git tag v1.0.0
   git push origin v1.0.0
   ```

2. GitHub Actions validates the tag, runs the tests, and builds x64 and ARM64 Setup executables.
3. The workflow creates a GitHub Release and attaches both installers.

The release workflow is defined in [`.github/workflows/release.yml`](../.github/workflows/release.yml). Before public distribution, sign the application binaries, the internal MSI, and then the Setup EXE.
