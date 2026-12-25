namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private ManagerUpdateCoordinator? _updates;
  public bool AutoCheckUpdates
  {
    get => _settings.AutoCheckUpdates;
    set { if (value == _settings.AutoCheckUpdates) return; ChangeSettings(settings => settings.AutoCheckUpdates = value, nameof(AutoCheckUpdates)); UpdateUpdateOptions(); }
  }
  public bool AutoDownloadUpdates
  {
    get => _settings.AutoDownloadUpdates;
    set { if (value == _settings.AutoDownloadUpdates) return; ChangeSettings(settings => settings.AutoDownloadUpdates = value, nameof(AutoDownloadUpdates)); UpdateUpdateOptions(); }
  }
  private string? _updateEditorPrompt;
  internal void SetUpdateEditorPrompt(string? prompt)
  {
    if (_updateEditorPrompt == prompt) return;
    _updateEditorPrompt = prompt;
    Changed(nameof(UpdateStatusText));
  }
  public string UpdateStatusText
  {
    get
    {
      if (UpdateReady && !UpdateIsBusy && !UpdateHasError)
      {
        if (_updateEditorPrompt is not null) return "更新已就绪 · " + _updateEditorPrompt;
        if (HasAnyPlaylistChanges) return $"更新已就绪 · 请先在「播放」中应用轮播或还原草稿。待处理分组：{PendingPlaylistNames}";
      }
      return _updates?.Status.Text ?? "自动更新尚未启动";
    }
  }
  public string UpdateVersionText => _updates?.Status.Version ?? "";
  public string? InstalledBuildHash => _updates?.VerifiedManagerHash;
  public string InstalledBuildText => InstalledBuildHash is { } hash
    ? "管理器构建 · " + hash[..12]
    : _updates?.Status.Error == true ? "管理器构建未核验" : "";
  public double UpdateProgress => _updates?.Status.Progress ?? 0;
  public bool UpdateIsBusy => _updates?.Status.Busy == true;
  public bool UpdateReady => _updates?.Status.Ready == true;
  public bool UpdateCanInstall => _updates?.Status.CanInstall == true && !UpdateIsBusy;
  public bool UpdateHasError => _updates?.Status.Error == true;
  public void InitializeUpdates(Func<bool> canInstall, Func<CancellationToken, Task<bool>> reserveInstall, Action releaseReservation)
  {
    if (_disposed || _updates is not null) return;
    _updates = new ManagerUpdateCoordinator(Version, Environment.ProcessPath ?? "", new GitHubUpdateClient(), canInstall, reserveInstall,
      releaseReservation, savePlayback: SaveUpdatePlayback);
    _updates.StatusChanged += OnUpdateStatusChanged; _updates.Start(AutoCheckUpdates, AutoDownloadUpdates);
  }
  private void OnUpdateStatusChanged(object? sender, EventArgs args)
  {
    if (_disposed) return;
    foreach (var name in new[] { nameof(UpdateStatusText), nameof(UpdateVersionText), nameof(InstalledBuildHash),
      nameof(InstalledBuildText), nameof(UpdateProgress), nameof(UpdateIsBusy),
      nameof(UpdateReady), nameof(UpdateCanInstall), nameof(UpdateHasError) }) Changed(name);
  }
  private void UpdateUpdateOptions() => _updates?.SetOptions(AutoCheckUpdates, AutoDownloadUpdates);
  public Task CheckForUpdatesAsync() => _updates?.CheckAsync() ?? Task.CompletedTask;
  public Task InstallUpdateAsync() => _updates?.InstallAsync() ?? Task.CompletedTask;
  public Task DeferUpdateAsync() => _updates?.DeferAsync() ?? Task.CompletedTask;
  public Task StopUpdatesAsync() => _updates?.StopAsync() ?? Task.CompletedTask;
  private void DisposeUpdates()
  {
    if (_updates is null) return;
    _updates.StatusChanged -= OnUpdateStatusChanged; _updates.Dispose(); _updates = null;
  }
}
