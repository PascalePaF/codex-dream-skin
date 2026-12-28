<p align="center"><img src="windows/assets/brand/codex-dream-skin.png" width="120" alt="codex dream skin logo"></p>

# codex dream skin

[What's new](docs/releases/V1.0.1.A41-en.md) · Six playback orders, pinned preview controls, faster group navigation and a more independent status overlay.

Image and video wallpapers for a normally launched official Codex desktop window on Windows. Select a wallpaper, preview your changes, then press Apply. Switching wallpapers does not require restarting the official client.

[简体中文](README.md) · [Downloads](https://github.com/PascalePaF/codex-dream-skin/releases) · [Changes](CUSTOM_CHANGELOG.md) · [Issues](https://github.com/PascalePaF/codex-dream-skin/issues)

This **standalone Windows wallpaper manager** is customized from [CCDawn/Codex-Dynamic-Skin](https://github.com/CCDawn/Codex-Dynamic-Skin). This page describes source version **V1.0.1.A41**. Published installers are available on [Releases](https://github.com/PascalePaF/codex-dream-skin/releases). See [NOTICE](NOTICE.md) for attribution, branding and the project's independent status, and [LICENSE](LICENSE) for the MIT software license.

## Features

- Click **当前应用** (Current wallpaper) to the left of **原图** (Original) in Preview. This shows the active wallpaper and its applied settings, opens the correct library page and scrolls to the selected card. Playback, pause and playlist timing stay intact.
- Run a library check from Settings → Cache management. Review missing sources or suspect media, export verified renders or save an anonymous summary.
- Hold to compare original colors. Copy and paste visual adjustments as one undoable step, or return to the previous successful application during the current run.

- The suit logo follows the light or dark palette. Click the current wallpaper name in the sidebar to copy it.
- A permanent Favorites group collects existing favorites. Completed Workshop downloads are added automatically by default, with an option in Settings.
- Choose a playback group in Preview. Both group selectors stay in sync. Click a thumbnail and check the starting wallpaper above **应用播放** (Apply playback). Click Apply to start there. Clicking the caption copies the name. In the full playlist editor, select a row and click **设为起点** (Set as start) to include and preview that member. You can include an unchecked wallpaper directly from Preview. Browsing or editing leaves the current queue running until you apply. Stop playback keeps the current image. For a single wallpaper, choose **仅当前壁纸** (Current wallpaper only).
- **顺序播放** (Forward) and **倒序播放** (Reverse) follow library order from your selection and wrap around. **顺序播放一次** and **倒序播放一次** stop at the last or first checked member respectively. **随机播放** (Shuffle) starts with the selection and plays every member once per pass. Applying the same shuffle again advances to the next member. **单个循环** (Repeat one) keeps the selection. Search, filters and pagination leave the submitted queue intact.
- Preview and Advanced → Playback share one interval per group, from 30 seconds to seven days. Bare numbers mean seconds. Upgrades keep the previous mode's effective time. The full panel lets you select members, override an individual time or restore the group interval. Pending drafts defer automatic updates.
- Select wallpapers in Batch mode and choose Auto color to analyze each image independently. Cancel while processing or undo the previews before saving. Confirm Save color results to update only the selected colors, preserving saved framing, opacity and playback settings. Reapply the playlist to use the new colors.
- The enlarged preview scales the full client window to fit. The sidebar shows the manager’s CPU, GPU and memory usage.
- Choose Auto, Still image or Video in the right pane or expanded preview, then click Apply. Still mode looks beyond a black introduction for a full-size video frame. An empty or damaged scene image can fall back to a verified recording of the same project. Originals stay intact.
- Auto color preserves exposure, lifting midtones with brightness only when needed and protecting highlights. Manual exposure, Soft and Vivid remain available. Open **参数预设** (Presets) in Preview or Advanced to save a complete set of parameters or set a default for untouched wallpapers.
- Each wallpaper remembers its own local draft across restarts. **还原** (Revert) loads the last saved application or the default. Apply changes playback. Disabling automatic saves in Settings keeps earlier records. Drafts, presets and the custom default stay local. Configuration transfers include applied profiles and explicitly saved batch colors.
- The last playback group, mode and valid intervals return on restart. Press Apply playback to start. When playback starts successfully, the selected wallpaper’s submitted settings are saved if automatic saving is enabled.
- Advanced opens a tool window on the right. Playback extends it to the right while the library and preview keep their widths. Drag the tool window by its title bar if space is tight.
- Zoom the enlarged preview with the wheel or the plus and minus buttons. Press **M** to toggle the Hand tool and drag with the left button, or use the middle button directly. Fit brings the whole window back into view. The manager remembers your chosen window size.

- Minimal custom title bar, light/dark themes, consistent dialogs, installer and uninstaller, and a suit-inspired taskbar/tray icon.
- Local images, videos and downloaded Wallpaper Engine projects, with groups, reordering, rename and search.
- Filter the complete catalog by type, source or favorites. Pages of 160 support direct jumps, Ctrl/Shift ranges, selecting a page or all results and moving between groups. Workshop media preparation is shared across groups. Failed jobs can be reviewed and retried separately.
- Removing a library item preserves the other cards, decoded thumbnails, scroll position and unaffected preview.
- Enable session metrics under **Codex 状态栏** to show two readings in the composer. Each adjusts to its own text. Click the output speed in tok/s to inspect the measurement, or click the latest request’s input cache hit percentage to see context usage. Click outside to dismiss the panel. This feature is off by default.
- Choose whether to enable metrics on each PC. New installations offer a choice above the wallpaper library. In **Codex status bar → Show session metrics**, click the row, drag the switch or press Space to change your choice. Upgrades preserve it.
- With metrics enabled, the manager checks [OpenAI pricing](https://developers.openai.com/api/docs/pricing) every 24 hours. You can also refresh manually under **API reference pricing**. Estimates include GPT-6.3 Astra and use current rates for past requests. Your actual bill may differ. The request needs no API key and sends no chat or usage data. Offline, the manager uses the last valid table or the built-in rates.
- Chats can share a title. In a single official window, the status bar checks the locally recorded thread ID against the visible title. Ambiguous selections stay blank. Measurements resume when local records become available.
- Choose a transparent or opaque background on the same page and see the result in the live preview. Transparent mode shows just the icons, numbers and units. Both indicators and any open details hide while answering a choice prompt or when the chat composer is unavailable.
- Both panels compare the latest request’s input cache hit rate with the rate across the chat. Session statistics show minimum, average and peak output speeds, the estimated total in US dollars, and each model’s priced request count and subtotal.
- Click the tray icon to show or hide the manager. The opacity control has a larger drag target in both previews. CPU, GPU and memory each have an equal-width column.
- Compatible H.264 videos without audio, or with audio when muted in low-GPU mode, use playback copies sized for the wallpaper window, thumbnail preview or expanded canvas. In **Settings → Performance**, the low-GPU playback option limits the copy’s long edge to 1280 pixels. Original-size and tiled layouts use the source video.
- Visible thumbnails load first, with bounded parallel decoding and memory reuse across scrolling, filtering and group changes; original aspect ratios are retained.
- Settings includes a fixed section outline with click-to-jump navigation and scroll-synchronized highlighting.
- Steam manifest changes wait for a stable snapshot; successful source/output verification clears resolved historical errors while retaining genuine unresolved failures.
- Imports run in an appendable background queue. Minimize or close the import window while working; unfinished tasks survive normal exit.
- Wallpaper Engine imports have uncropped previews, multiple selection and search. Scene projects are rendered at their original canvas size and saved as local PNGs, with progress, cancellation and individual failure reports.
- Background monitoring prepares original-size images and 4K MP4s after downloaded files stabilize. Persistent output records prevent duplicate work; pause, image-only processing and 5/10/15/30-second clips are available.
- Drop media files into the library; Ctrl+F searches, Esc leaves editing or expanded preview.
- Resizable three-pane layout, uncropped thumbnails and seven fitting modes.
- Advanced and Playback follow the main window. If the monitor runs out of room, the panels dock along the inside right edge without shrinking the library. Dragging a panel sets its offset relative to the manager.
- In Library → Batch, you can auto-correct colors or set the wallpaper reveal to 0–100% for the entire library, including other groups and filtered-out items. Review the count before saving. Other settings and the current picture stay intact. You can undo the most recent library-wide edit during the current session. Items you have since edited are preserved.
- Fill limits zoom and pan to avoid exposed edges. Smart Fill and Mirror Fit detect black strips independently on each side, sampling video during playback without seeking. Mirror Fit reflects edges into empty space. Dark footage, subtitles or a long black opening can still require manual adjustment.
- Advanced → Fit and crop adjusts all four edges as percentages of the original. Any nonzero value overrides automatic detection. Preview shows the cropped size before fitting. Reset clears all four insets. Apply commits the draft without modifying the source. Transfers containing manual crops require A36 or later.
- In Settings → Manager, enable wallpaper matching for dark and light themes. Speed and cache use primary and secondary hues unless overridden manually. Only existing local theme color fields are synced. Unlinking respects manual desktop edits. You can also import a theme code under [Appearance](https://learn.chatgpt.com/docs/reference/settings#appearance). The desktop app decides [which components use its accent](https://help.openai.com/en/articles/11958281-updating-your-visual-experience-on-chatgpt), including how the send button and scrollbar look.
- The conversation sidebar uses the desktop client's native scrollbar. The manager neither overlays a thumb nor polls its position.
- 0–100% wallpaper reveal, integer snapping, inline numbers, keyboard and focused mouse-wheel adjustments.
- Per-wallpaper display modes compensate dark/light official backgrounds or reduce visual interference for reading.
- Opt into adaptive video playback based on sustained GPU readings, viewport size, foreground activity and power. Disable it to restore your manual preference.
- Schedule a wallpaper with its saved preview or advance a group on selected weekdays in local time. The manager must be running. Paused, sleeping and unavailable clients skip the slot.
- Transfer groups, favorites, saved adjustments, playlists and status bar appearance. The file includes group names and media identifiers. Add matching wallpapers on the destination first, preview matches, then confirm the backed-up merge.
- Preview cache cleanup by category and age. Confirmation checks the candidate set again. Configure generation budgets and AC, idle or fullscreen controls.
- GitHub stable updates with verified downloads, idle installation and manager restart; manual checks and one-hour deferral.
- Collapsible advanced groups for exposure, temperature, tint, highlights, shadows, whites, blacks, vibrance, brightness, contrast, saturation, hue and gamma, shared by image and video previews.
- Minus/plus fine adjustment alongside sliders, direct input, keyboard and focused wheel control; scaling, position, playback speed, mute, and battery/fullscreen automatic pause remain available.
- Independent settings for each wallpaper, with defaults for unconfigured items; fixed advanced undo/redo controls and Ctrl+Z / Ctrl+Y. One continuous drag counts as one step. Settings offers 1–100 history steps, with 20 by default.
- The manager uses one visual design with light and dark palettes. Click Settings or Codex Statusbar again to return to your previous view.
- Expanded preview containing the real official window interface. Changes remain a draft until Apply; one progress bar stays green after completion.
- Pause, remove and restore, with an independent guard restoring original transparency on unexpected manager exit.
- Minimizing Codex preserves the applied wallpaper and window opacity, and pauses video playback. Restoring the window brings the same wallpaper back automatically.
- Installation, updates and removal preserve media, groups and settings. Library removal only removes references; recycling a Wallpaper Engine source project is separate.

## Install

Download the versioned Windows x64 Setup from [Releases](https://github.com/PascalePaF/codex-dream-skin/releases) and check SHA256SUMS.txt. Choose an installation directory, open Codex normally, then choose a wallpaper and press Apply. Verified existing installations retain their location.

Windows 10/11 x64 is required. The installer includes the runtime. Releases are not commercially code-signed, so Windows may display an unverified publisher notice; use this repository's distribution and checksums.

## Limits and data

This mode adjusts opacity for the **whole official window, including text and buttons**, rather than only the chat background. At 100% the official interface disappears and clicks pass through; Restore in the manager recovers it. Display modes mitigate darkening, washout and visual interference, but cannot retain all wallpaper colors and fully opaque text simultaneously. It binds one visible main window; disable always-on-top before applying. Expanded preview is read-only and requires a visible, non-minimized official window.

Scene imports produce a **static PNG of the composed scene**, retaining its original canvas dimensions. While running, the manager monitors downloaded projects, including existing downloads on its first scan, and processes stable files one at a time into PNGs and **10-second, 30 fps 4K MP4s**. Settings can disable monitoring or videos, change clip duration and pause the queue. Completed work survives restarts; changes to sources or video parameters trigger regeneration. Original video files are preserved byte for byte.

Initial generation requires a locally installed official Wallpaper Engine and complete downloaded project assets. When Wallpaper Engine is running, background generation uses a dedicated temporary render window and closes it on completion or cancellation; it does not switch desktop wallpapers or capture the desktop/chat window. Video capture retains aspect ratio and real-time speed without recording system audio. Output is 30 fps, while actual animation smoothness depends on Wallpaper Engine's source playback rate. 4K output cannot create detail absent from the source, and fixed-duration clips are not guaranteed to loop seamlessly. Saved media works without keeping Wallpaper Engine running. Auto, Still image and Video are in the preview pane. Select the format and press Apply. A Workshop cover is labeled if it is the only preview available. Wait for Steam to finish downloading each project before importing it.

Until a scene is ready, Still mode can display a temporary Workshop cover. To allow the same behavior in Auto mode, opt in under Settings → Wallpaper Engine. A completed still replaces the temporary cover on the active card. Auto mode can also switch to the recorded video without resetting the applied settings or the playlist countdown.

Web wallpapers keep their Workshop cover. While Wallpaper Engine is running, the manager records the Web wallpaper in a dedicated window using the configured video settings. The card can then show the original cover or play the saved MP4. The clip records the window at its capture size and preserves the visual changes seen during recording. Large native Workshop movies play directly from their Steam project directory. Application projects offer their Workshop cover only.

Scene capture requires Windows 10 1903 or newer. PNGs are limited to 64 MiB, 16384 pixels per side and 50 million pixels overall. Unsupported sizes fail explicitly instead of being silently downscaled. Portable theme ZIPs retain their existing 10 MiB background-image limit.

The manager does not modify official installation files, inject CSS or read/upload conversations. Settings and compatibility runtime live under %LOCALAPPDATA%\CodexDreamSkin. Source media stays in place; generated images/videos, queue records, saved scene themes and playback cache live in native-wallpaper-cache beside the program, on D with the default installation location. Automatic generation pauses at its configurable cache budget (10 GiB by default). Explicit unused-cache cleanup protects imported and active files; cleaned projects can remain deferred or be regenerated. Update downloads live under Updates in the installation directory. 4K recording uses GPU and disk resources. Uninstall and ordinary library removal preserve these files. Windows-owned file pickers keep their native appearance.

## Development

[Windows build instructions](docs/build-windows.md) · [Contributing](.github/CONTRIBUTING.en.md) · [Security reporting](SECURITY.md)

The application uses .NET 8 / WPF and Windows composition APIs. Upstream engine and macOS sources remain for provenance and compatibility. This customization releases Windows builds. Minor updates after V1.0.1 use V1.0.1.A1, A2, A3 and so on. Larger iterations use B1, B2 and so on, followed by V1.0.2 for the next complete release. The upstream engine uses version 1.8.8. The root VERSION file tracks the product version.
