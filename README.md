# Borderless Window Manager for Windows 11

A lightweight, locally running Windows 11 system tray utility built in C# (.NET 9 + WinForms + native Win32 APIs) that lets you run YouTube and other web/desktop apps in a clean, borderless **windowed fullscreen** mode inside any half or custom region of your screen—while keeping other apps like Google Docs, Word, or Discord side-by-side and interactive.

## Project Structure

- `src/BorderlessWindowManager/` — Main Windows system tray application (`BorderlessWindowManager.exe`)
  - `Native/Win32.cs` — P/Invoke bindings (`SetWindowPos`, `SetWindowLongPtr`, `SetWindowRgn`, `RegisterHotKey`, `SetWinEventHook`, `SetWindowsHookEx`, `MonitorFromWindow`, `DwmGetWindowAttribute`)
  - `Config/AppSettings.cs` — JSON settings persistence and customizable hotkey/bridge configuration
  - `Core/WindowStateSnapshot.cs` — Captured original window bounds/styles, viewport crop insets, and modification mode state
  - `Core/WindowManagerService.cs` — Snapshot capture, borderless style stripping, Chromium viewport region cropping, off-screen positioning, `Alt+Drag` move/resize, and window restoration
  - `Core/WindowCoordinator.cs` — Foreground/target window resolution, borderless/fullscreen toggling, split coordination, and companion extension commands
  - `Core/UiAutomationHelper.cs` — UI Automation viewport detection fallback for Chromium (`TopContainerView` / `SidebarContentsSplitView`)
  - `Core/BrowserBridgeServer.cs` — Local loopback WebSocket server (`ws://127.0.0.1:47832`) for the companion browser extension
  - `Core/SplitScreenService.cs` — Multi-monitor, PerMonitorV2 DPI-aware 50/50, 70/30, 30/70, and custom split layout engine
  - `Core/HotkeyManager.cs` — Global `RegisterHotKey` shortcut handler
  - `UI/` — System tray context menu, Hotkey/Settings dialog, Custom Coordinates (`-X`/`-Y`) dialog, Split Setup dialog, and Extension Setup guide
- `extension/` — Lightweight Manifest V3 companion extension for Microsoft Edge & Google Chrome
- `tests/BorderlessWindowManager.Tests/` — Automated integration & unit tests

## Default Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl + Alt + F` | Toggle borderless / windowed fullscreen on active window |
| `Ctrl + Alt + R` | Restore active/selected window to original size, position, and style |
| `Ctrl + Alt + M` | Toggle off-screen movement mode (`Alt + Left-Drag` to move, `Alt + Right-Drag` to resize) |
| `Ctrl + Alt + S` | Arrange active window and previous window in a 50/50 split |
| `Ctrl + Alt + 7` | Arrange active window and previous window in a 70/30 split |
| `Ctrl + Alt + E` | Emergency restore all borderless/fullscreen-modified windows |

All shortcuts can be customized via **Tray Icon -> Configure Hotkeys & Settings...**.

## One-Time Companion Extension Setup (For YouTube Video-Only Zoom)

Removing Windows window borders alone cannot hide Edge's internal tab strip, address bar, or YouTube's search header/comments. Borderless Window Manager solves both layers cleanly without modifying browser installation files:

1. **OS & Browser Chrome Layer (Desktop App):** Measures Edge/Chrome's active web viewport via `Chrome_RenderWidgetHostHWND` / UI Automation and applies a Win32 `SetWindowRgn` crop + `WS_CAPTION` removal, hiding the title bar, tabs, address bar, and bookmarks bar.
2. **YouTube & HTML5 Video Layer (Companion Extension):** Connects to the tray app over `ws://127.0.0.1:47832` so desktop hotkeys (`Ctrl + Alt + F`) automatically toggle CSS (`bwm-yt-fullscreen`) on **YouTube** (`youtube.com`, via `content_scripts`), expanding `#movie_player` to `100vw x 100vh` inside the browser tab without invoking OS fullscreen. On other generic HTML5 `<video>` sites, click the **extension toolbar icon** (which uses `activeTab` permission on that tab) to toggle video-only zoom—keeping playback, audio, quality, captions, and player controls intact, and never exiting or expanding when you click Google Docs or Discord on the other half of your monitor.

To enable the companion extension:
1. Open `edge://extensions` in Microsoft Edge (or `chrome://extensions` in Chrome).
2. Enable **Developer mode**.
3. Click **Load unpacked** and select the `extension` folder next to `BorderlessWindowManager.exe` (you can copy the exact path from **Tray Icon -> Companion Browser Extension Setup...**).

## Building & Publishing

Requires the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows:

```powershell
# Build solution
dotnet build BorderlessWindowManager.sln -c Release

# Run automated integration & unit tests (uses isolated temp Edge profiles)
dotnet run --project tests/BorderlessWindowManager.Tests/BorderlessWindowManager.Tests.csproj -c Release

# Publish standalone executable (uses installed .NET 9 Windows Desktop Runtime)
dotnet publish src/BorderlessWindowManager/BorderlessWindowManager.csproj -c Release -r win-x64 -p:PublishSingleFile=true --self-contained false -o publish

# Or publish fully self-contained (no .NET runtime needed on target PC)
dotnet publish src/BorderlessWindowManager/BorderlessWindowManager.csproj -c Release -r win-x64 -p:PublishSingleFile=true --self-contained true -o publish-standalone
```

Launch `publish\BorderlessWindowManager.exe`. It runs quietly in the Windows system tray and automatically restores all borderless/fullscreen-modified windows (while leaving split or `Alt+Drag` positioned windows in place) if you exit via **Tray Icon -> Exit**.

## Known Technical Limitations

- **Elevated (Administrator) Windows:** Windows UIPI prevents non-elevated applications from modifying or `Alt+Drag`ging windows running as Administrator (e.g., Task Manager or an elevated terminal).
- **Protected / UWP / Exclusive Fullscreen Games:** Certain UWP/WinUI windows or exclusive-fullscreen DirectX apps may ignore `SetWindowLongPtr` border removal.
- **Native YouTube Fullscreen (`F` key inside player):** Pressing YouTube's built-in `F` button still triggers Chromium's native OS fullscreen, which Chromium forces to cover the whole monitor (`WM_WINDOWPOSCHANGING`). Use `Ctrl + Alt + F` (or the extension toolbar icon) for confined windowed fullscreen instead.
- **Edge/Chrome Companion Extension Requirement for Page-Level Crop:** Without loading the unpacked companion extension, `Ctrl + Alt + F` still removes Edge's window frame, tabs, address bar, and bookmarks bar, while webpage headers/comments remain inside the page. Desktop hotkeys (`Ctrl + Alt + F`) trigger page-level video zoom automatically on `youtube.com`; for generic HTML5 `<video>` pages on other sites, click the extension's toolbar icon to grant `activeTab` access and toggle video-only zoom.
