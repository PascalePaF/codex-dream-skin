namespace CodexDreamSkin.Manager;

internal sealed record WorkshopMediaChoice(WallpaperMediaMode Value, string Label);

internal sealed partial class ManagerViewModel
{
  private readonly Dictionary<string, WallpaperAutoRenderResult> _pendingWorkshopArtifacts = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<string, WallpaperAutoRenderResult> _unmatchedWorkshopResults = new(StringComparer.OrdinalIgnoreCase);
  private bool _workshopGridDirty;
  private bool _restoringPreviousMovies;
  private DateTime _retryPreviousMoviesUtc = DateTime.MaxValue;
  private readonly HashSet<string> _updatedWorkshopMedia = new(StringComparer.OrdinalIgnoreCase);

  private WallpaperEngineReference? WorkshopReference(string key) =>
    _settings.WallpaperEngineImports.FirstOrDefault(reference => WallpaperLibraryState.TryKeyForReference(reference, out var candidate) &&
      string.Equals(key, candidate, StringComparison.OrdinalIgnoreCase));

  private void AttachPreviouslyCompletedDownload(WallpaperEngineItem item)
  {
    if (_unmatchedWorkshopResults.Remove(item.MediaPath, out var result)) _ = QueueGeneratedSceneSyncAsync(item, result);
  }

  public bool RecordWebWallpapers
  {
    get => _settings.RecordWebWallpapers;
    set { if (value != RecordWebWallpapers) ChangeAutoRenderSettings(settings => settings.RecordWebWallpapers = value, nameof(RecordWebWallpapers)); }
  }

  public bool AutoGroupWallpaperEngine
  {
    get => _settings.AutoGroupWallpaperEngine;
    set { if (value != AutoGroupWallpaperEngine) ChangeAutoRenderSettings(settings => settings.AutoGroupWallpaperEngine = value, nameof(AutoGroupWallpaperEngine)); }
  }
  public WallpaperMediaMode MediaMode
  {
    get => _draft.MediaMode;
    set { SetDraft(_draft with { MediaMode = value }); Changed(nameof(MediaModeHint)); }
  }
  public bool MediaModeAvailable => SelectedWallpaper?.Item.Kind is WallpaperKind.Scene or WallpaperKind.Video ||
    SelectedWallpaper?.Item.ProjectType == WorkshopProjectType.Web;
  public IReadOnlyList<WorkshopMediaChoice> MediaModeChoices { get; } = new[] {
    new WorkshopMediaChoice(WallpaperMediaMode.Auto, "自动 · 动态优先"),
    new WorkshopMediaChoice(WallpaperMediaMode.Still, "静态图片"),
    new WorkshopMediaChoice(WallpaperMediaMode.Motion, "动态视频"),
  };
  public string MediaModeHint => SelectedWallpaper?.Item is { ProjectType: WorkshopProjectType.Web } web
    ? string.IsNullOrEmpty(web.WallpaperEngineReference?.RenderedVideoPath) ? "动态视频待生成。静态图片使用原工坊封面。" : "静态图片使用原工坊封面，动态视频使用已录制版本。"
    : SelectedWallpaper?.Item.ProjectType == WorkshopProjectType.Application ? "程序壁纸使用原工坊封面。"
    : SelectedWallpaper?.Item is { Kind: WallpaperKind.Scene, WallpaperEngineReference: { } reference }
    && string.IsNullOrEmpty(reference.RenderedVideoPath)
    ? MediaMode == WallpaperMediaMode.Motion ? "动态视频待生成，当前预览显示静态画面。"
      : string.IsNullOrEmpty(reference.RenderedImagePath)
        ? MediaMode == WallpaperMediaMode.Still || AllowTemporarySceneCover
          ? "临时封面 · 完整场景生成后会自动替换。"
          : "完整场景待生成。可选静态图片，或在设置中允许临时封面。"
      : "静态图已就绪。打开 Wallpaper Engine 并启用视频生成后会补全动态版本。"
    : "";

  private void OnSceneStillReady(WallpaperEngineItem item) => PostToUi(() => _ = QueueGeneratedSceneSyncAsync(item));

  private static WallpaperLibraryGroup FindEngineGroup(AppSettings settings)
  {
    // Older versions used either a stable ID or a generated ID. Remember the
    // actual import group before it is renamed or moved by the user.
    var group = settings.LibraryGroups.FirstOrDefault(value => value.Id == settings.WallpaperEngineAutoGroupId)
      ?? settings.LibraryGroups.FirstOrDefault(value => value.Id == WallpaperLibraryState.WallpaperEngineGroupId)
      ?? settings.LibraryGroups.FirstOrDefault(value => value.Name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase))
      ?? WallpaperLibraryState.CreateGroup(settings, "Wallpaper Engine");
    settings.WallpaperEngineAutoGroupId = group.Id;
    return group;
  }

  internal async Task CatalogDownloadedWallpapersAsync(IReadOnlyList<WallpaperEngineItem> items)
  {
    if (!AutoGroupWallpaperEngine || _disposed || _stoppingGeneration || IsUpdateReserved) return;
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      if (!AutoGroupWallpaperEngine || _disposed || _stoppingGeneration || IsUpdateReserved) return;
      var known = new HashSet<string>(_settings.ExcludedWallpaperKeys, StringComparer.OrdinalIgnoreCase);
      foreach (var reference in _settings.WallpaperEngineImports)
        if (WallpaperLibraryState.TryKeyForReference(reference, out var source)) known.Add(source);
      var newItems = items.Where(item => !_recyclingProjects.Contains(item.ProjectDirectory) && known.Add(Path.GetFullPath(item.MediaPath)))
        .Select(WorkshopMediaFiles.AsLibraryItem).ToArray();
      if (newItems.Length == 0) return;
      SaveSettings(settings => WallpaperLibraryState.AddToGroup(settings, FindEngineGroup(settings).Id, newItems));
      AppendMissingGroups();
      await ReloadLibraryAsync();
      foreach (var card in newItems) AttachPreviouslyCompletedDownload(ToEngineItem(card));
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error) { ReportError(error); }
  }

  // A13 allowed users to add a recording as a separate local wallpaper.
  // Match by the checked, source-specific render manifest, including earlier
  // clip lengths. A similarly named or identical-looking user file stays put.
  internal async Task RestorePreviousMoviesAsync()
  {
    if (_restoringPreviousMovies || _disposed || _stoppingGeneration) return;
    _restoringPreviousMovies = true;
    _retryPreviousMoviesUtc = DateTime.MaxValue;
    try
    {
      var cache = Path.Combine(_service.NativeDataRoot, "scene-renders");
      var legacy = _settings.LocalWallpaperPaths.Where(file => Path.GetExtension(file).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetDirectoryName(file), cache, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
      var needsOfflineLinks = !AutoGenerateEnabled && !AutoGroupWallpaperEngine;
      if (legacy.Count == 0 && !needsOfflineLinks) return;
      var sources = _settings.WallpaperEngineImports.Select(reference => WallpaperLibraryState.TryKeyForReference(reference, out var key) ? key : null)
        .OfType<string>().Where(key => Path.GetFileName(key).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase)).ToArray();
      var changed = false;
      foreach (var source in sources)
      {
        _lifetime.Token.ThrowIfCancellationRequested();
        if (WorkshopReference(source) is not { } before) continue;
        var link = needsOfflineLinks && string.IsNullOrEmpty(before.RenderedVideoPath);
        if (legacy.Count == 0 && !link) continue;
        var movies = await _service.ReadPreviousMoviesAsync(source, AutoGenerateVideoSeconds, link ? null : legacy, _lifetime.Token);
        if (movies.Count == 0) continue;
        await WaitForCacheMaintenanceAsync(_lifetime.Token);
        if (WorkshopReference(source) is not { } current) continue;
        var oldCards = movies.Where(movie => HasLegacyVideoEntry(movie.Path, WallpaperKind.Scene)).ToArray();
        foreach (var movie in oldCards) AdoptLegacyVideoProfile(source, movie.Path);
        var attachMovie = string.IsNullOrEmpty(current.RenderedVideoPath);
        if (!attachMovie && oldCards.Length == 0) continue;
        SaveSettings(settings =>
        {
          var reference = settings.WallpaperEngineImports.First(row =>
            WallpaperLibraryState.TryKeyForReference(row, out var key) && string.Equals(key, source, StringComparison.OrdinalIgnoreCase));
          if (attachMovie) { reference.RenderedVideoPath = movies[0].Path; reference.RenderedVideoSha256 = movies[0].Sha256; }
          foreach (var movie in oldCards) MergeLegacyVideoEntry(settings, source, movie.Path);
        });
        foreach (var movie in oldCards) legacy.Remove(movie.Path);
        changed = true;
      }
      if (changed && !_disposed && !await ReloadLibraryAsync(reportErrors: false)) _workshopGridDirty = true;
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (!_disposed) { _retryPreviousMoviesUtc = DateTime.UtcNow.AddSeconds(30); ReportError(error); }
    }
    finally { _restoringPreviousMovies = false; }
  }

  private void AppendMissingGroups()
  {
    var previousCount = Groups.Count;
    var desired = WallpaperLibraryState.GetOrderedGroups(_settings);
    for (var index = 0; index < desired.Count; index++)
    {
      var group = desired[index];
      if (Groups.All(existing => existing.Id != group.Id))
        Groups.Insert(Math.Min(index, Groups.Count), new LibraryGroup(group.Id, group.Name));
    }
    if (Groups.Count != previousCount) RefreshPreviewGroups();
  }

  private static WallpaperEngineItem ToEngineItem(WallpaperItem card)
  {
    var reference = card.WallpaperEngineReference ?? throw new ArgumentException("工坊壁纸缺少来源记录。");
    return new(reference.WorkshopId, card.Name, reference.WorkshopRoot, Path.Combine(reference.WorkshopRoot, reference.WorkshopId),
      reference.RelativePath, card.Path, card.Kind, card.Length, card.ProjectType ?? reference.ProjectType);
  }

  private bool HasLegacyVideoEntry(string movie, WallpaperKind kind) => kind == WallpaperKind.Scene &&
    _settings.LocalWallpaperPaths.Contains(movie, StringComparer.OrdinalIgnoreCase);

  private void AdoptLegacyVideoProfile(string sourceKey, string movieKey)
  {
    lock (_presentationGate)
    {
      if (!_presentations.ContainsKey(sourceKey) && _editorMemory.Drafts.TryGetValue(movieKey, out var draft) &&
          _editorMemory.Drafts.TryAdd(sourceKey, draft with { MediaMode = WallpaperMediaMode.Motion }))
        EditorMemoryChanged();
      if (_presentations.TryGetValue(movieKey, out var legacy) && !_presentations.ContainsKey(sourceKey))
      {
        _presentations.Add(sourceKey, legacy with { MediaMode = WallpaperMediaMode.Motion });
        _presentationRevision++;
      }
    }
    // Persist profile first so a failed write leaves the old library entry and
    // its only saved parameters reachable. Existing scene profiles win.
    if ((FlushPresentationProfiles() ?? FlushEditorMemory()) is { } error) throw error;
  }

  private static void MergeLegacyVideoEntry(AppSettings settings, string source, string movie)
  {
    var comparer = StringComparer.OrdinalIgnoreCase;
    void Transfer(List<string> keys)
    {
      if (!keys.Contains(movie, comparer)) return;
      if (keys.Contains(source, comparer)) keys.RemoveAll(value => comparer.Equals(value, movie));
      else for (var index = 0; index < keys.Count; index++)
        if (comparer.Equals(keys[index], movie)) keys[index] = source;
    }
    foreach (var group in settings.LibraryGroups) Transfer(group.WallpaperKeys);
    foreach (var playlist in settings.GroupPlaylists.Values)
    {
      if (playlist.Members is { } members) Transfer(members);
      if (playlist.Durations is { } durations && durations.Remove(movie, out var seconds))
        durations.TryAdd(source, seconds);
    }
    Transfer(settings.FavoriteWallpaperKeys);
    settings.LocalWallpaperPaths.RemoveAll(value => comparer.Equals(value, movie));
    settings.LocalWallpaperNames.Remove(movie);
    if (!settings.ExcludedWallpaperKeys.Contains(movie, comparer)) settings.ExcludedWallpaperKeys.Add(movie);
  }
}
