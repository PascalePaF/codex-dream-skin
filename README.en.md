<p align="center"><img src="windows/assets/brand/codex-dream-skin.png" width="120" alt="codex dream skin logo"></p>

# codex dream skin

Image and video wallpapers for a normally launched official Codex desktop window on Windows. Select a wallpaper, preview your changes, then press Apply. Switching wallpapers does not require restarting the official client.

[简体中文](README.md) · [Downloads](https://github.com/PascalePaF/codex-dream-skin/releases) · [Changes](CUSTOM_CHANGELOG.md) · [Issues](https://github.com/PascalePaF/codex-dream-skin/issues)

This **standalone Windows wallpaper manager** is customized from [CCDawn/Codex-Dynamic-Skin](https://github.com/CCDawn/Codex-Dynamic-Skin). Current product version: **V1.0.0.A8**. It is an independent project, not an official OpenAI product, and does not take over how Codex starts. See [NOTICE](NOTICE.md) for attribution and branding, and [LICENSE](LICENSE) for the MIT software license.

## Features

- Minimal custom title bar, light/dark themes, consistent dialogs, installer and uninstaller, and a suit-inspired taskbar/tray icon.
- Local images, videos and downloaded Wallpaper Engine projects, with groups, reordering, rename and search.
- Drop media files into the library; Ctrl+F searches, Esc leaves editing or expanded preview.
- Resizable three-pane layout, uncropped thumbnails and five fitting modes.
- 0–60% wallpaper reveal, integer snapping, inline numbers, keyboard and focused mouse-wheel adjustments.
- Advanced scaling, position, brightness, contrast, saturation, hue, gamma, speed, mute, and battery/fullscreen automatic pause.
- Expanded preview containing the real official window interface. Changes remain a draft until Apply; one progress bar stays green after completion.
- Pause, remove and restore, with an independent guard restoring original transparency on unexpected manager exit.
- Installation, updates and removal preserve media, groups and settings. Library removal only removes references; recycling a Wallpaper Engine source project is separate.

## Install

Download the versioned Windows x64 Setup from [Releases](https://github.com/PascalePaF/codex-dream-skin/releases) and check SHA256SUMS.txt. Choose an installation directory, open Codex normally, then choose a wallpaper and press Apply. Verified existing installations retain their location.

Windows 10/11 x64 is required. The installer includes the runtime. Releases are not commercially code-signed, so Windows may display an unverified publisher notice; use this repository's distribution and checksums.

## Limits and data

This mode adjusts opacity for the **whole official window, including text and buttons**, rather than only the chat background. It binds one visible main window; disable always-on-top before applying. Scene projects use a static project preview; Web projects are unsupported. Expanded preview is read-only and requires a visible, non-minimized official window.

The manager does not modify official installation files, inject CSS or read/upload conversations. Settings and compatibility runtime live under %LOCALAPPDATA%\CodexDreamSkin. Media stays at its source; playback cache lives beside the program. Uninstall preserves user data. Windows-owned file pickers keep their native appearance.

## Development

[Windows build instructions](docs/build-windows.md) · [Contributing](.github/CONTRIBUTING.en.md) · [Security reporting](SECURITY.md)

The application uses .NET 8 / WPF and Windows composition APIs. Upstream engine and macOS sources remain for provenance and compatibility; this customization releases Windows only. Product versions follow V1.0.0.A1, A2, …; larger iterations use B1, B2, …; a completed version becomes V1.0.1. The upstream 1.8.8 engine version is independent from product VERSION.
