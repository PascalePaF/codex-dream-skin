namespace CodexDreamSkin.Manager;

internal sealed record DesktopPalettePreview(string Label, WallpaperDesktopColors Colors)
{
  internal static DesktopPalettePreview[] Rows(WallpaperSample sample) =>
    [new("深色", WallpaperDesktopColors.From(sample, false)), new("浅色", WallpaperDesktopColors.From(sample, true))];
}

internal sealed partial class ManagerViewModel
{
  private long _desktopGeneration;
  private WallpaperSample? _desktopColor;
  public DesktopPalettePreview[] DesktopPalettes { get; private set; } = [];
  private string _desktopColorStatus = "已关闭。也可单独复制当前壁纸的主题码。";
  public string DesktopColorStatus => _desktopColorStatus;
  public StatusbarAppearance LiveStatusbarAppearance => _desktopColor is { } color
    ? StatusbarAppearance with { WallpaperAccent = color } : StatusbarAppearance;
  private CodexStatusbarPreferences LiveStatusbarOptions => StatusbarOptions with { Appearance = LiveStatusbarAppearance };

  public bool MatchDesktopColors
  {
    get => _settings.MatchDesktopColors;
    set
    {
      if (_disposed || MatchDesktopColors == value) return;
      ChangeSettings(s => s.MatchDesktopColors = value, nameof(MatchDesktopColors));
      if (MatchDesktopColors == value) SyncDesktopColors(restore: !value, force: true);
    }
  }

  internal string? DesktopColorExport(bool light) => _service.ActiveWallpaperSwatch() is { } color
    ? WallpaperDesktopColors.From(color, light).Export(light) : null;

  internal void RetryDesktopColors() => SyncDesktopColors(restore: !MatchDesktopColors, force: true);

  // Only a committed host generation can update the client, never a preview,
  // queued selection, failed candidate or an intermediate video frame.
  private void SyncDesktopColors(bool restore = false, bool force = false)
  {
    if (_disposed) return;
    void Message(string text) => Set(ref _desktopColorStatus, text, nameof(DesktopColorStatus));
    try
    {
      var generation = restore ? 0 : _service.PaletteGeneration;
      if (!restore && generation <= 0)
      {
        if (force || _desktopColor == null) Message("已开启，等待应用壁纸。");
        return;
      }
      if (!force && !restore && generation == _desktopGeneration) return;
      var swatch = restore ? null : _service.ActiveWallpaperSwatch();
      if (!restore && swatch == null) { Message("等待壁纸画面就绪。"); return; }
      _desktopGeneration = generation;
      _desktopColor = swatch;
      DesktopPalettes = swatch is { } active ? DesktopPalettePreview.Rows(active) : [];
      Changed(nameof(DesktopPalettes));
      Changed(nameof(LiveStatusbarAppearance));
      _codexStatusbar?.Update(LiveStatusbarOptions);

      // Sandboxed tests, alternate profiles and exported settings must not be
      // able to redirect writes to the desktop app's real profile.
      if (!string.Equals(_preferences.SettingsPath, new SettingsStore().SettingsPath, StringComparison.OrdinalIgnoreCase))
        return;
      var complete = DesktopThemeFile.ForCurrentUser(_preferences.SettingsPath).Sync(swatch);
      if (restore)
        Message(complete ? "已恢复原配色。" : "已恢复配色，保留了桌面端手动修改的颜色。");
      else
      {
        Message("已同步深浅两套主题配置。桌面端未刷新时，可在「设置 → 外观」导入主题码。");
      }
    }
    catch (InvalidOperationException error) { Message(error.Message); }
    catch (InvalidDataException) { Message("未识别完整的深浅配色表或恢复记录，未改动桌面配置。可使用主题码。"); }
    catch (Exception)
    {
      Message(restore ? "未能恢复配色。请检查配置是否被占用，点击重试。" :
        "未能同步桌面配置。请检查文件占用后重试，也可复制主题码。");
    }
  }
}

public partial class ManagerWindow
{
  private void OnRetryDesktopColors(object sender, System.Windows.RoutedEventArgs args) => _viewModel.RetryDesktopColors();
  private void OnCopyDesktopColors(object sender, System.Windows.RoutedEventArgs args)
  {
    try
    {
      bool light = sender == LightThemeCode;
      var code = _viewModel.DesktopColorExport(light);
      if (code == null) { ShowCopyNotice("请先应用一张壁纸"); return; }
      _writeClipboardText(code);
      ShowCopyNotice(light ? "已复制浅色主题码" : "已复制深色主题码");
    }
    catch (Exception) { ShowCopyNotice("无法复制主题码，请重试"); }
  }
}
