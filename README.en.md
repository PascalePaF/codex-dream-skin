<p align="center"><img src="windows/assets/brand/codex-dream-skin.png" width="120" alt="codex dream skin logo"></p>

# codex dream skin

**codex dream skin** builds on CCDawn’s Codex Dynamic Skin. It is a lightweight skin manager for the Codex desktop app on Windows 11, with an optional add-on for session statistics and context window usage. Put your favorite still image or animated wallpaper behind Codex and make everyday AI coding a little more fun. [Upstream project](https://github.com/CCDawn/Codex-Dynamic-Skin)

**V1.0.1 stable** · [Download the Windows x64 installer](https://github.com/PascalePaF/codex-dream-skin/releases/latest) · [简体中文](README.md) · [Changelog](CUSTOM_CHANGELOG.md) · [Report an issue](https://github.com/PascalePaF/codex-dream-skin/issues)

## Wallpapers, previews and color

- **Wallpaper Engine Workshop import.** Steam downloads the items you subscribe to. The manager detects finished downloads, adds them to your library, and creates original-size still images and 4K videos for compatible scenes. Switch between still and animated versions on the same card, import Workshop items manually, or drag in local images and videos.
- **Favorites, groups and looping.** Right-click a wallpaper and choose **Favorite wallpaper** to find it in **Favorites** later. Loop a single wallpaper or play an entire group in order, on repeat, or shuffled. Set the interval from 30 seconds to seven days.
- **Click to see a full-size preview.** Open the preview on the right to see the wallpaper composited with your current Codex window. Adjust framing, scale and visibility before clicking **Apply**.
- **Color adjustments inspired by Camera Raw.** Fine-tune exposure, temperature, contrast, highlights, shadows and saturation in the advanced panel. **Auto Color** suggests settings based on the wallpaper’s brightness and color. Preview adjustments live on still images and video.
- **Lightweight playback and resource monitoring.** See CPU, GPU and memory usage for the manager and the processes it starts. Video playback uses display-sized copies and reuses cached results. The low-GPU mode reduces decoding work for compatible videos.

## Session statistics and context window

Open **Codex Statusbar** in the manager sidebar and enable session metrics. Two clickable readings appear beside the chat input.

- **Output speed `tok/s`**. See speed samples, averages, peaks and estimated API costs where available.
- **Input cache hit rate**. Click the percentage for the latest request’s cache statistics and a breakdown of how much of the context window is used and how much remains.

Preview the transparent or opaque appearance in settings. Session records are processed locally. API costs are estimates. The status bar adapts work from codex-statusbar. [Source and credits](third_party/codex-statusbar/README.md)

## Install and use

1. Download the Windows x64 Setup and check it against `SHA256SUMS.txt` on the same page. The installer includes the runtime, and Windows may show an unverified publisher notice. [Stable release](https://github.com/PascalePaF/codex-dream-skin/releases/latest)
2. Open the official Codex desktop app as usual, then start codex dream skin. Import an image, a video, or a completed Wallpaper Engine Workshop download.
3. Click the preview to inspect the result, then select **Apply**. Use **Restore** to return to the original appearance.

Generating compatible scene wallpapers for the first time requires Wallpaper Engine to be installed and running. Scene clips default to 10 seconds at 30 fps in 4K. You can adjust the duration in settings. How smoothly a clip loops depends on the recording.

Wallpaper visibility applies to the entire Codex window, including its text and controls. At 100%, the window is hidden and mouse clicks pass through it. You can still restore it from the manager. Upgrades preserve wallpapers, groups and settings.

## Open source and development

This is an independent open-source project released under the MIT license. [License](LICENSE) · [Attribution and branding](NOTICE.md) · [Windows build instructions](docs/build-windows.md) · [Contributing](.github/CONTRIBUTING.en.md)
