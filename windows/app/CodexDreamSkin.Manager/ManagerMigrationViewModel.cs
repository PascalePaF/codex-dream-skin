using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed record ManagerMigrationPreview(WallpaperMigration.Package File, WallpaperMigration.Plan Plan,
  SettingsStore Destination, AppSettings Original, long ProfileRevision);

internal sealed partial class ManagerViewModel
{
  // Own the same reservation as cache maintenance, including both file
  // dialogs. Release it while the preview awaits a human decision.
  private async Task<T> WithMigrationAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancel)
  {
    if (_disposed || !CanManageCache || _playlistSwitching)
      throw new InvalidOperationException("请等导入、应用、缓存清理或更新完成后再试。");
    if (_presentationLoadError is not null) throw new InvalidOperationException("本机壁纸参数未能正常读取，已停止迁移。");
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _lifetime.Token);
    SetCacheBusy(true);
    try
    {
      linked.Token.ThrowIfCancellationRequested();
      return await work(linked.Token);
    }
    finally { SetCacheBusy(false); }
  }

  private async Task<IReadOnlyList<WallpaperItem>> MigrationCatalogAsync(AppSettings snapshot, CancellationToken token)
  {
    // Reference resolution may prune stale entries from its argument. Never
    // allow a scan for export/preview to change the pending or live settings.
    var scan = _loadPlaylistLibrary(snapshot.LibraryPath, null, token);
    var references = snapshot.WallpaperEngineImports.Count == 0 && snapshot.LocalWallpaperPaths.Count == 0
      ? Task.FromResult(Array.Empty<WallpaperItem>()) : ReadLibraryReferencesAsync(snapshot, null, token);
    await Task.WhenAll(scan, references).ConfigureAwait(false);
    token.ThrowIfCancellationRequested();
    return WallpaperLibraryState.Filter(snapshot, scan.Result.Concat(references.Result), WallpaperLibraryState.AllGroupId);
  }

  private Dictionary<string, WallpaperPresentation> MigrationProfiles(out long revision)
  {
    lock (_presentationGate)
    {
      revision = _presentationRevision;
      if (_savedPresentationRevision != revision) throw new InvalidOperationException("有壁纸参数尚未保存，请先完成保存再迁移。");
      return new(_presentations, StringComparer.OrdinalIgnoreCase);
    }
  }

  internal Task<WallpaperMigration.Package> ExportMigrationAsync(Func<string?> chooseFile, CancellationToken cancel) =>
    WithMigrationAsync(async token =>
    {
      var path = chooseFile() ?? throw new OperationCanceledException();
      var source = CloneSettings();
      var profiles = MigrationProfiles(out _);
      return await Task.Run(async () =>
      {
        var settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(source))
          ?? throw new InvalidDataException("无法读取壁纸库配置。");
        var library = await MigrationCatalogAsync(source, token);
        var file = await WallpaperMigration.ExportAsync(settings, profiles, library, token);
        WallpaperMigration.Write(path, file, token);
        return file;
      }, token);
    }, cancel);

  internal Task<ManagerMigrationPreview> PreviewMigrationAsync(Func<string?> chooseFile, CancellationToken cancel) =>
    WithMigrationAsync(async token =>
    {
      var path = chooseFile() ?? throw new OperationCanceledException();
      var original = _settings;
      var snapshot = CloneSettings();
      var profiles = MigrationProfiles(out var revision);
      return await Task.Run(async () =>
      {
        var file = WallpaperMigration.Read(path);
        // Use an independent store so another settings save (inside this
        // manager too) invalidates the stored preview instead of rebasing it.
        var destination = new SettingsStore(_store.SettingsPath);
        var target = destination.Load();
        if (!JsonSerializer.SerializeToUtf8Bytes(snapshot).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(target)))
          throw StaleMigration();
        var library = await MigrationCatalogAsync(snapshot, token);
        var match = await WallpaperMigration.MatchAsync(file, library, token);
        return new ManagerMigrationPreview(file, WallpaperMigration.Merge(file, match, target, profiles), destination, original, revision);
      }, token);
    }, cancel);

  private static InvalidOperationException StaleMigration() => new("本机配置或匹配结果已变化，请重新选择文件预览。");

  internal Task<string> ConfirmMigrationAsync(ManagerMigrationPreview preview, bool replaceStyle, CancellationToken cancel) =>
    WithMigrationAsync(async token =>
    {
      var plan = preview.Plan;
      if (!plan.Changes(replaceStyle)) return "当前配置已包含这些项目，无需合并。";
      void CheckPreview()
      {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_settings, preview.Original) || _presentationRevision != preview.ProfileRevision ||
            _disposed || _stoppingGeneration || IsUpdateReserved || IsApplying || _playlistSwitching)
          throw StaleMigration();
        if (HasAnyPlaylistChanges) throw new InvalidOperationException("请先应用或撤销未保存的分组播放修改，再重新预览。");
      }
      CheckPreview();
      var snapshot = CloneSettings();
      var match = await Task.Run(async () => await WallpaperMigration.MatchAsync(preview.File,
        await MigrationCatalogAsync(snapshot, token), token), token);
      CheckPreview();
      if (!match.SameAs(plan.Match)) throw StaleMigration();

      var style = plan.StatusChange || replaceStyle && plan.StatusConflict;
      plan.Settings.CodexStatusbar = style
        ? preview.File.Statusbar.Apply(StatusbarOptions) : StatusbarOptions with { };
      var directory = await Task.Run(() =>
      {
        lock (_presentationStorageGate)
          return WallpaperMigration.Commit(preview.Destination, _presentationStore, plan, token);
      }, token);

      // The stores have committed. A refresh problem must not be reported as
      // a failed import or cause a second automatic write.
      var result = "配置已合并。本机备份位于 migration-backups\\" + Path.GetFileName(directory);
      if (_disposed || _stoppingGeneration) return result;
      try
      {
        _settings = _store.Load();
        _playlistSettingsVersion++;
        if (plan.Parameters > 0) AdoptMigratedParameters(plan.Profiles);
        if (style)
        {
          _codexStatusbar?.Update(StatusbarOptions);
          foreach (var property in new[] { nameof(StatusbarAppearance), nameof(StatusbarTransparentBackground),
            nameof(StatusbarFirstToken), nameof(StatusbarFirstText), nameof(StatusbarTotal), nameof(StatusbarCache) })
            Changed(property);
        }
        foreach (var (id, draft) in _playlistDrafts.ToArray())
          if (draft.HasSameOptions(preview.Original.GroupPlaylists.GetValueOrDefault(id)?.UnifiedCopy() ?? new())) _playlistDrafts.Remove(id);
        RefreshGroups(); NotifyPlaylistInputs();
        if (!await ReloadLibraryAsync(reportErrors: false)) result += "。请重新打开壁纸库以刷新列表。";
        return result;
      }
      catch (Exception) { return result + "。界面刷新未完成，请重新打开管理器。"; }
    }, cancel);

  private void AdoptMigratedParameters(Dictionary<string, WallpaperPresentation> profiles)
  {
    var refreshDraft = false;
    lock (_presentationGate)
    {
      foreach (var (key, value) in profiles)
      {
        if (!_presentations.TryAdd(key, value)) continue;
        // A dirty draft and its undo chain always stay in the editor.
        if (!_presentationHistories.TryGetValue(key, out var history) || history.IsEditing || history.CanUndo ||
            history.CanRedo || history.Current != DefaultPresentation || _editorMemory.Drafts.ContainsKey(key)) continue;
        _presentationHistories[key] = new WallpaperEditHistory(value, UndoHistoryLimit);
        if (string.Equals(_presentationKey, key, StringComparison.OrdinalIgnoreCase))
        { _draft = value; refreshDraft = true; }
      }
      _savedPresentationRevision = ++_presentationRevision;
    }
    if (refreshDraft) { NotifyPresentationProperties(); DraftChanged(); NotifySettingsHistory(); }
  }
}
