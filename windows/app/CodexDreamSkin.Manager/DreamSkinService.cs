using System.Diagnostics;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed class WallpaperConnectionPendingException(string message) : Exception(message);

internal sealed class DreamSkinService : IDisposable
{
  private readonly RuntimeProvisioner _runtime;
  private readonly IWallpaperHost _wallpaperHost;
  private readonly Func<bool> _clientRunningProbe;
  private readonly string _nativeDataRoot;
  private readonly WallpaperSceneRenderer _sceneRenderer;
  private readonly NativeSceneThemeStore _sceneThemes;
  private readonly Func<string, CancellationToken, Task<WallpaperRenderedScene?>> _readGeneratedImage;
  private readonly object _preparationLock = new();
  private readonly CancellationTokenSource _preparationLifetime = new();
  private readonly HashSet<Task> _preparations = new();
  private readonly SemaphoreSlim _cacheGate = new(1, 1);
  private readonly object _mediaProtectionLock = new();
  private readonly HashSet<string> _loadingMediaPaths = new(StringComparer.OrdinalIgnoreCase);
  private string[] _committedMediaPaths = Array.Empty<string>();
  private bool _preparationStopped;
  private bool _disposed;
  private readonly Dictionary<long, WallpaperRenderedScene> _renderedHistory = new();
  private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _execute;
  private SavedTheme? _appliedTheme;
  private string? _appliedMediaPath;
  private readonly Dictionary<long, (SavedTheme Theme, string Path)> _appliedHistory = new();
  private long? _storeGeneration;
  private CancellationTokenSource? _applyCancellation;
  private IProgress<WallpaperApplyProgress>? _applyProgress;
  private WallpaperPresentation _savedPresentation = WallpaperPresentation.Default;
  private string? _preferenceError;
  internal string NativeDataRoot => _nativeDataRoot;

  internal WallpaperAutoRenderMonitor CreateAutoRenderMonitor(WallpaperAutoRenderOptions options) =>
    new(_nativeDataRoot, ListWallpaperEngineAsync, GenerateWallpaperMediaAsync, options);

  internal async Task<WallpaperAutoRenderResult> GenerateWallpaperMediaAsync(WallpaperAutoRenderRequest request,
    IProgress<WallpaperAutoRenderProgress> progress, CancellationToken token)
  {
    var artifacts = new List<WallpaperAutoRenderArtifact>();
    if (request.Item.Kind == WallpaperKind.Scene)
    {
      var scene = await RenderSceneAsync(request.Item.MediaPath, token,
        new InlineProgress<string>(stage => progress.Report(new(5, stage))), request.SourceFingerprint);
      artifacts.Add(new(scene.Path, new FileInfo(scene.Path).Length, scene.Sha256));
      progress.Report(new(request.GenerateVideo ? 25 : 100, "原始分辨率静态图已保存"));
      if (request.GenerateVideo)
      {
        var video = await TrackPreparation(cancellation => _sceneRenderer.RenderVideoAsync(request.Item.MediaPath,
          request.VideoSeconds, cancellation, new InlineProgress<string>(stage => progress.Report(new(35, stage))),
          request.SourceFingerprint), token);
        artifacts.Add(new(video.Path, new FileInfo(video.Path).Length, video.Sha256));
      }
    }
    else if (request.Item.Kind == WallpaperKind.Video)
    {
      progress.Report(new(10, "正在保留完整原始视频…"));
      artifacts.Add(await TrackPreparation(cancellation => WallpaperOriginalVideoStore.PreserveAsync(request.Item,
        Path.Combine(_nativeDataRoot, "source-videos"), cancellation), token));
    }
    else throw new InvalidDataException("此项目暂不支持自动生成。");
    progress.Report(new(100, "本地成品已保存"));
    return new WallpaperAutoRenderResult(artifacts);
  }

  internal Task<WallpaperRenderedScene?> ReadGeneratedImageAsync(string scenePath, CancellationToken token) =>
    TrackPreparation(cancellation => _readGeneratedImage(scenePath, cancellation), token);

  internal Task<string?> ReadGeneratedVideoPathAsync(string scenePath, int seconds, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() => { cancellation.ThrowIfCancellationRequested(); return _sceneRenderer.TryReadCachedVideo(scenePath, seconds,
      requireCurrentSource: File.Exists(scenePath))?.Path; }, cancellation), token);

  private Task<WallpaperRenderedScene> RenderSceneAsync(string path, CancellationToken token,
    IProgress<string>? progress = null, string? fingerprint = null) =>
    TrackPreparation(cancellation => _sceneRenderer.RenderAsync(path, cancellation, progress, fingerprint), token);

  private Task<T> TrackPreparation<T>(Func<CancellationToken, Task<T>> start, CancellationToken token)
  {
    lock (_preparationLock)
    {
      if (_preparationStopped) return Task.FromCanceled<T>(new CancellationToken(true));
      var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _preparationLifetime.Token);
      Task<T> operation;
      try { operation = RunWithCacheGateAsync(start, linked.Token); }
      catch { linked.Dispose(); throw; }
      _preparations.Add(operation);
      return ObservePreparationAsync(operation, linked);
    }
  }
  private async Task<T> RunWithCacheGateAsync<T>(Func<CancellationToken, Task<T>> start, CancellationToken token)
  {
    await _cacheGate.WaitAsync(token).ConfigureAwait(false);
    try { token.ThrowIfCancellationRequested(); return await start(token).ConfigureAwait(false); }
    finally { _cacheGate.Release(); }
  }

  internal Task<WallpaperCacheSnapshot> InspectCacheAsync(IReadOnlyCollection<string> protectedPaths,
    CancellationToken token = default)
  {
    ArgumentNullException.ThrowIfNull(protectedPaths);
    var externalProtection = protectedPaths.ToArray();
    return TrackPreparation(cancellation => Task.Run(() =>
      new WallpaperCacheMaintenance(_nativeDataRoot).Inspect(AddSavedProtection(CacheProtection(externalProtection), cancellation), cancellation).Snapshot, cancellation), token);
  }

  internal async Task<WallpaperCacheCleanupResult> CleanCacheAsync(IReadOnlyCollection<string> protectedPaths,
    WallpaperAutoRenderMonitor? monitor, CancellationToken token = default)
  {
    // First drain the monitor, then enter the service gate. The reverse order
    // could deadlock against a monitor job waiting for this same gate.
    await using var maintenance = monitor is null ? null : await monitor.PauseForMaintenanceAsync(token);
    ArgumentNullException.ThrowIfNull(protectedPaths);
    var externalProtection = protectedPaths.ToArray();
    return await TrackPreparation(cancellation => Task.Run(() =>
    {
      var cache = new WallpaperCacheMaintenance(_nativeDataRoot);
      var plan = cache.Inspect(AddSavedProtection(CacheProtection(externalProtection), cancellation), cancellation);
      cancellation.ThrowIfCancellationRequested();
      maintenance?.SuppressBeforeDeletion(plan.Entries.Where(entry => entry.Reclaimable).Select(entry => entry.Path).ToArray(), plan.SourcePaths);
      return cache.Delete(plan, cancellation);
    }, cancellation), token);
  }

  private string[] AddSavedProtection(string[] paths, CancellationToken token)
  {
    var saved = new List<string>(paths);
    foreach (var theme in _sceneThemes.List())
    {
      token.ThrowIfCancellationRequested();
      saved.Add(_sceneThemes.Read(theme.Id, token).Scene.Path);
    }
    return saved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }

  private string[] CacheProtection(IReadOnlyCollection<string> paths)
  {
    ArgumentNullException.ThrowIfNull(paths);
    // Read only after acquiring the cache gate. Native loading holds a pin,
    // rather than the gate, so unrelated cache reads can continue. Registering
    // a new pin also takes the gate and cannot race a cleanup plan.
    lock (_mediaProtectionLock)
      return paths.Concat(_committedMediaPaths).Concat(_loadingMediaPaths)
        .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }
  private async Task<T> ObservePreparationAsync<T>(Task<T> operation, CancellationTokenSource linked)
  {
    try { return await operation.ConfigureAwait(false); }
    finally { lock (_preparationLock) _preparations.Remove(operation); linked.Dispose(); }
  }
  internal async Task ShutdownMediaPreparationAsync()
  {
    Task[] operations;
    lock (_preparationLock) { _preparationStopped = true; operations = _preparations.ToArray(); }
    _preparationLifetime.Cancel();
    try { await Task.WhenAll(operations).ConfigureAwait(false); }
    catch (OperationCanceledException) { /* Awaited tasks include renderer cleanup. */ }
  }

  public DreamSkinService(RuntimeProvisioner runtime,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? execute = null,
    IWallpaperHost? wallpaperHost = null, string? nativeDataRoot = null, Func<bool>? clientRunningProbe = null,
    Func<string, CancellationToken, Task<WallpaperRenderedScene?>>? readGeneratedImage = null)
  {
    _runtime = runtime;
    _nativeDataRoot = Path.GetFullPath(nativeDataRoot ?? Path.Combine(AppContext.BaseDirectory, "native-wallpaper-cache"));
    _sceneRenderer = new WallpaperSceneRenderer(Path.Combine(_nativeDataRoot, "scene-renders"));
    _readGeneratedImage = readGeneratedImage ?? ((path, token) => Task.Run(() =>
      { token.ThrowIfCancellationRequested(); return _sceneRenderer.TryReadCached(path, requireCurrentSource: true, token: token); }, token));
    _sceneThemes = new NativeSceneThemeStore(Path.Combine(_nativeDataRoot, "saved-scenes"));
    _wallpaperHost = wallpaperHost ?? new NativeWallpaperHost(_nativeDataRoot);
    _clientRunningProbe = clientRunningProbe ?? (() => IsAnyProcessRunning("ChatGPT") || IsAnyProcessRunning("Codex"));
    var runner = new PowerShellRunner(runtime);
    _execute = execute ?? ((script, arguments, cancellation) => runner.RunScriptAsync(script, arguments, cancellation));
    _savedPresentation = ReadNativePresentation();
    _wallpaperHost.SetReveal(_savedPresentation.RevealPercent);
  }

  public WallpaperPresentation GetPresentation() => _wallpaperHost.IsActive || _wallpaperHost.IsPaused
    ? _wallpaperHost.Presentation : _savedPresentation;

  internal async Task<IReadOnlyCollection<string>> GetOfficialPreviewExecutablesAsync(CancellationToken cancellationToken) =>
    await ReadOfficialClientsAsync(cancellationToken, reportProgress: false);

  public async Task ApplySelectionAsync(WallpaperItem item, WallpaperPresentation presentation,
    CancellationToken cancellationToken = default, IProgress<WallpaperApplyProgress>? progress = null)
  {
    presentation.Validate();
    if (_applyCancellation is not null) throw new InvalidOperationException("壁纸正在应用，请稍后再点击应用。");
    using var applying = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    _applyCancellation = applying;
    _applyProgress = progress;
    try
    {
      ReportApplyProgress(5, "正在准备壁纸…");
      if (item.Source == WallpaperSource.WallpaperEngine && item.Kind == WallpaperKind.Scene)
      {
        ReportApplyProgress(8, "正在准备完整场景图片…");
        var rendered = await ResolveRenderedSceneAsync(item, applying.Token,
          new InlineProgress<string>(message => ReportApplyProgress(8, message)));
        await ApplyRenderedSceneAsync(rendered, item.Name, applying.Token, presentation);
      }
      else if (item.Source == WallpaperSource.RenderedScene)
      {
        var rendered = await Task.Run(() => RenderedSceneFiles.Read(item.WallpaperEngineReference
          ?? throw new InvalidDataException("本地场景图片缺少来源记录。"), applying.Token), applying.Token);
        await ApplyRenderedSceneAsync(rendered, item.Name, applying.Token, presentation);
      }
      else if (item.Source == WallpaperSource.WallpaperEngine)
        await ApplyWallpaperEngineAsync(item.Path, applying.Token, presentation);
      else await ApplyWallpaperAsync(item.Path, applying.Token, presentation);
      applying.Token.ThrowIfCancellationRequested();
      if (_appliedTheme is not null)
      {
        _appliedTheme = _appliedTheme with { Name = item.Name };
        _appliedHistory[_wallpaperHost.ActiveGeneration] = (_appliedTheme, _appliedMediaPath!);
      }
    }
    finally
    {
      if (ReferenceEquals(_applyCancellation, applying))
      { _applyCancellation = null; _applyProgress = null; }
    }
  }

  private void ReportApplyProgress(double value, string message) =>
    _applyProgress?.Report(new WallpaperApplyProgress(value, message));

  private async Task<string[]> ReadOfficialClientsAsync(CancellationToken cancellationToken, bool reportProgress = true)
  {
    if (reportProgress) ReportApplyProgress(12, "正在查找窗口…");
    var result = await RunManagerCommandAsync(new[] { "-Action", "NativeClientInfo" }, cancellationToken);
    result.ThrowIfFailed("识别官方 ChatGPT 窗口");
    using var response = JsonDocument.Parse(result.StandardOutput);
    var root = response.RootElement;
    if (!root.GetProperty("codexRunning").GetBoolean())
      throw new WallpaperConnectionPendingException("壁纸未应用：请先正常打开官方 ChatGPT，再点击「应用」。");
    var items = root.GetProperty("executables");
    if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 32)
      throw new InvalidOperationException("无法确认官方客户端的安装位置。");
    var paths = items.EnumerateArray().Select(item => item.GetString()).ToArray();
    if (paths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
      throw new InvalidOperationException("官方客户端的安装信息无效。");
    if (reportProgress) ReportApplyProgress(25, "正在读取壁纸…");
    return paths.Select(path => Path.GetFullPath(path!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }

  public async Task ApplyWallpaperAsync(string path, CancellationToken cancellationToken = default,
    WallpaperPresentation? presentation = null)
  {
    if (!File.Exists(path) || !WallpaperCatalog.IsSupported(path))
      throw new InvalidOperationException("请选择有效的 PNG、JPEG、WebP、MP4 或 WebM 文件。");
    var clients = await ReadOfficialClientsAsync(cancellationToken);
    _storeGeneration = null;
    var result = await RunManagerCommandAsync(new[] { "-Action", "SetWallpaper", "-Path", path }, cancellationToken);
    result.ThrowIfFailed("读取壁纸");
    await ApplyPreparedThemeAsync(result.StandardOutput, clients, cancellationToken, presentation);
  }

  private async Task<SavedTheme> ApplyPreparedThemeAsync(string json, string[] clients, CancellationToken cancellationToken,
    WallpaperPresentation? presentation = null)
  {
    _storeGeneration = null;
    using var response = JsonDocument.Parse(json);
    var theme = ParseSavedTheme(response.RootElement);
    var mediaPath = RequireJsonString(response.RootElement, "mediaPath");
    if (theme.Kind == WallpaperKind.Scene)
    {
      if (!Path.IsPathFullyQualified(mediaPath) ||
          !Path.GetFileName(mediaPath).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("场景主题的媒体入口无效。");
      var rendered = await RenderSceneAsync(mediaPath, cancellationToken);
      await ActivateMediaAsync(theme with { Kind = WallpaperKind.Image }, rendered.Path, clients,
        cancellationToken, presentation, rendered);
      return theme with { Kind = WallpaperKind.Image };
    }
    await ActivateMediaAsync(theme, mediaPath, clients, cancellationToken, presentation);
    return theme;
  }

  private async Task ActivateMediaAsync(SavedTheme theme, string mediaPath, string[] clients,
    CancellationToken cancellationToken, WallpaperPresentation? presentation, WallpaperRenderedScene? rendered = null)
  {
    if (!Path.IsPathFullyQualified(mediaPath) || !File.Exists(mediaPath))
      throw new InvalidOperationException("壁纸文件已经移动或不可读取。");
    ReportApplyProgress(48, "正在准备画面…");
    // Retire a previous renderer skin without closing its client. Native
    // wallpaper uses the ordinary window and never resumes that watcher.
    var pause = await RunManagerCommandAsync(new[] { "-Action", "Pause" }, cancellationToken);
    pause.ThrowIfFailed("停用旧壁纸层");
    ReportApplyProgress(65, "正在加载画面…");
    await _cacheGate.WaitAsync(cancellationToken);
    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      lock (_mediaProtectionLock) _loadingMediaPaths.Add(mediaPath);
    }
    finally { _cacheGate.Release(); }
    try
    {
      await _wallpaperHost.ApplyAsync(mediaPath, theme.Kind, clients, cancellationToken, presentation);
      ReportApplyProgress(94, "正在完成应用…");
      _appliedTheme = theme;
      _appliedMediaPath = mediaPath;
      _appliedHistory[_wallpaperHost.ActiveGeneration] = (theme, mediaPath);
      _storeGeneration = _wallpaperHost.ActiveGeneration;
      if (rendered is not null) _renderedHistory[_wallpaperHost.ActiveGeneration] = rendered;
      foreach (var generation in _appliedHistory.Keys.Where(key => key != _wallpaperHost.ActiveGeneration &&
        key != _wallpaperHost.FallbackGeneration).ToArray()) _appliedHistory.Remove(generation);
      foreach (var generation in _renderedHistory.Keys.Where(key => !_appliedHistory.ContainsKey(key)).ToArray())
        _renderedHistory.Remove(generation);
      // Publish committed protection before dropping the preparation pin, so
      // cleanup never sees a gap between loading and active/fallback ownership.
      lock (_mediaProtectionLock)
        _committedMediaPaths = _appliedHistory.Values.Select(value => value.Path)
          .Concat(_renderedHistory.Values.Select(value => value.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      _preferenceError = null;
      if (presentation is not null)
      {
        _savedPresentation = presentation;
        try { SavePresentation(presentation); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
          // Applying succeeded. A persistence failure must not claim the old
          // wallpaper is still active, or silently overwrite the user's draft.
          _preferenceError = "壁纸已应用，但本次参数未能保存到下次启动。" + error.Message;
        }
      }
    }
    finally { lock (_mediaProtectionLock) _loadingMediaPaths.Remove(mediaPath); }
  }

  private async Task ApplyRenderedSceneAsync(WallpaperRenderedScene scene, string name,
    CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
  {
    var clients = await ReadOfficialClientsAsync(cancellationToken);
    _storeGeneration = null;
    await ActivateMediaAsync(new SavedTheme("native-scene-current", name, WallpaperKind.Image), scene.Path,
      clients, cancellationToken, presentation, scene);
  }

  private async Task<WallpaperRenderedScene> ResolveRenderedSceneAsync(WallpaperItem item,
    CancellationToken token, IProgress<string>? progress = null)
  {
    // Once exported, the finished picture is usable without Wallpaper Engine
    // or the workshop source. Reimport explicitly regenerates changed scenes.
    if (RenderedSceneFiles.HasReference(item.WallpaperEngineReference))
      return await Task.Run(() => RenderedSceneFiles.Read(item.WallpaperEngineReference!, token), token);
    return await RenderSceneAsync(item.Path, token, progress);
  }

  internal async Task<WallpaperItem> PrepareWallpaperEngineImportAsync(WallpaperEngineItem item,
    CancellationToken token, IProgress<string>? progress = null)
  {
    var reference = new WallpaperEngineReference { WorkshopId = item.WorkshopId, WorkshopRoot = item.WorkshopRoot,
      RelativePath = item.RelativePath, Name = item.Name };
    if (item.Kind == WallpaperKind.Scene)
    {
      var fingerprint = await Task.Run(() => WallpaperAutoRenderMonitor.ReadSourceFingerprint(item, token), token);
      var rendered = await RenderSceneAsync(item.MediaPath, token, progress, fingerprint);
      reference = RenderedSceneFiles.Attach(reference, rendered);
    }
    else if (item.Kind != WallpaperKind.Video || !File.Exists(item.MediaPath))
      throw new InvalidDataException("这个项目没有可用的本地图片或视频，或尚未下载完成。");
    return new WallpaperItem(item.MediaPath, item.Name, Path.GetExtension(item.MediaPath).ToUpperInvariant(),
      item.Kind, item.Length, File.GetLastWriteTime(item.MediaPath), WallpaperSource.WallpaperEngine, reference);
  }

  internal Task<WallpaperItem> GetPreviewWallpaperAsync(WallpaperItem item, CancellationToken token = default) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      cancellation.ThrowIfCancellationRequested();
      if (item.Kind != WallpaperKind.Scene) return item;
      var scene = RenderedSceneFiles.HasReference(item.WallpaperEngineReference)
        ? RenderedSceneFiles.Read(item.WallpaperEngineReference!, cancellation) : _sceneRenderer.TryReadCached(item.Path, token: cancellation);
      if (scene is null) return item;
      var reference = item.WallpaperEngineReference ?? new WallpaperEngineReference();
      return RenderedSceneFiles.AsWallpaper(scene, item.Name, RenderedSceneFiles.Attach(reference, scene));
    }, cancellation), token);

  public async Task<IReadOnlyList<WallpaperEngineItem>> ListWallpaperEngineAsync(CancellationToken cancellationToken = default)
  {
    var result = await RunManagerCommandAsync(new[] { "-Action", "ListWallpaperEngine" }, cancellationToken);
    result.ThrowIfFailed("读取 Wallpaper Engine 本地壁纸");
    using var response = JsonDocument.Parse(result.StandardOutput);
    if (!response.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
      throw new InvalidOperationException("Wallpaper Engine 壁纸列表响应无效。");
    return items.EnumerateArray().Select(ParseWallpaperEngineItem).ToArray();
  }

  public async Task<SavedTheme> ApplyWallpaperEngineAsync(string mediaPath, CancellationToken cancellationToken = default,
    WallpaperPresentation? presentation = null)
  {
    if (string.IsNullOrWhiteSpace(mediaPath)) throw new ArgumentException("Wallpaper Engine 媒体路径不能为空。", nameof(mediaPath));
    var clients = await ReadOfficialClientsAsync(cancellationToken);
    if (Path.GetFileName(mediaPath).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase))
    {
      var rendered = await RenderSceneAsync(mediaPath, cancellationToken);
      var theme = new SavedTheme("native-scene-current", "Wallpaper Engine 场景", WallpaperKind.Image);
      await ActivateMediaAsync(theme, rendered.Path, clients, cancellationToken, presentation, rendered);
      return theme;
    }
    _storeGeneration = null;
    var result = await RunManagerCommandAsync(new[] { "-Action", "UseWallpaperEngine", "-Path", mediaPath }, cancellationToken);
    result.ThrowIfFailed("读取 Wallpaper Engine 壁纸");
    return await ApplyPreparedThemeAsync(result.StandardOutput, clients, cancellationToken, presentation);
  }

  public async Task ApplyWallpaperEngineSceneFallbackAsync(string mediaPath, Exception origin,
    CancellationToken cancellationToken = default, WallpaperPresentation? presentation = null)
  {
    // Legacy callers use the same full scene cache; never downgrade to a thumbnail.
    await ApplyWallpaperEngineAsync(mediaPath, cancellationToken, presentation);
  }

  internal static string PrepareStaticPreview(string previewPath, string temporaryDirectory)
  {
    if (!Path.GetExtension(previewPath).Equals(".gif", StringComparison.OrdinalIgnoreCase)) return previewPath;
    var temporary = Path.Combine(temporaryDirectory, $"scene-preview-{Guid.NewGuid():N}.png");
    try
    {
      using var image = Image.FromFile(previewPath);
      image.Save(temporary, System.Drawing.Imaging.ImageFormat.Png);
      return temporary;
    }
    catch { File.Delete(temporary); throw; }
  }

  public async Task<IReadOnlyList<SavedTheme>> ListSavedThemesAsync(CancellationToken cancellationToken = default)
  {
    var result = await RunManagerCommandAsync(new[] { "-Action", "ListThemes" }, cancellationToken);
    result.ThrowIfFailed("读取已保存主题");
    using var response = JsonDocument.Parse(result.StandardOutput);
    if (!response.RootElement.TryGetProperty("themes", out var themes) || themes.ValueKind != JsonValueKind.Array)
      throw new InvalidOperationException("主题列表响应无效。");
    return themes.EnumerateArray().Select(ParseSavedTheme).Concat(_sceneThemes.List()).ToArray();
  }

  public async Task<SavedTheme> SaveCurrentThemeAsync(string name, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("主题名称不能为空。", nameof(name));
    if (_applyCancellation is not null)
      throw new InvalidOperationException("请等待当前应用完成，再保存主题。");
    if (_storeGeneration is null || _storeGeneration != _wallpaperHost.ActiveGeneration)
      throw new InvalidOperationException("请选择要保存的壁纸并点击「应用」，成功后再保存，避免保存到播放失败的壁纸。");
    if (_renderedHistory.TryGetValue(_wallpaperHost.ActiveGeneration, out var rendered))
      return await Task.Run(() => _sceneThemes.Save(name, rendered, cancellationToken), cancellationToken);
    var result = await RunManagerCommandAsync(new[] { "-Action", "SaveTheme", "-Name", name.Trim() }, cancellationToken);
    result.ThrowIfFailed("保存当前主题");
    using var response = JsonDocument.Parse(result.StandardOutput);
    return ParseSavedTheme(response.RootElement);
  }

  public async Task<SavedTheme> ApplySavedThemeAsync(string themeId, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(themeId)) throw new ArgumentException("主题标识不能为空。", nameof(themeId));
    if (NativeSceneThemeStore.Owns(themeId))
    {
      var saved = await Task.Run(() => _sceneThemes.Read(themeId, cancellationToken), cancellationToken);
      await ApplyRenderedSceneAsync(saved.Scene, saved.Theme.Name, cancellationToken);
      return saved.Theme;
    }
    var clients = await ReadOfficialClientsAsync(cancellationToken);
    _storeGeneration = null;
    var result = await RunManagerCommandAsync(new[] { "-Action", "UseTheme", "-ThemeId", themeId }, cancellationToken);
    result.ThrowIfFailed("读取已保存主题");
    return await ApplyPreparedThemeAsync(result.StandardOutput, clients, cancellationToken);
  }

  public async Task<WallpaperItem> GetSavedThemeWallpaperAsync(SavedTheme theme,
    CancellationToken cancellationToken = default)
  {
    if (NativeSceneThemeStore.Owns(theme.Id))
    {
      var saved = await Task.Run(() => _sceneThemes.Read(theme.Id, cancellationToken), cancellationToken);
      return RenderedSceneFiles.AsWallpaper(saved.Scene, saved.Theme.Name,
        RenderedSceneFiles.Attach(new WallpaperEngineReference(), saved.Scene));
    }
    var result = await RunManagerCommandAsync(new[] { "-Action", "ReadTheme", "-ThemeId", theme.Id }, cancellationToken);
    result.ThrowIfFailed("读取已保存主题的预览");
    using var document = JsonDocument.Parse(result.StandardOutput);
    var loaded = ParseSavedTheme(document.RootElement);
    var path = RequireJsonString(document.RootElement, "mediaPath");
    if (loaded.Kind == WallpaperKind.Scene)
    {
      var rendered = await RenderSceneAsync(path, cancellationToken);
      return RenderedSceneFiles.AsWallpaper(rendered, loaded.Name,
        RenderedSceneFiles.Attach(new WallpaperEngineReference(), rendered));
    }
    if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !WallpaperCatalog.IsSupported(path))
      throw new InvalidOperationException("该主题没有可以预览的图片或视频。");
    var info = new FileInfo(path);
    return new WallpaperItem(info.FullName, loaded.Name, info.Extension.ToUpperInvariant(), loaded.Kind,
      info.Length, info.LastWriteTime);
  }

  public async Task SetRevealAsync(int percent, CancellationToken cancellationToken = default)
  {
    if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
    cancellationToken.ThrowIfCancellationRequested();
    EnsureNativeDataDirectory();
    var path = Path.Combine(_nativeDataRoot, "preferences.json");
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    var previous = _wallpaperHost.RevealPercent;
    try
    {
      var next = GetPresentation() with { RevealPercent = percent };
      await File.WriteAllTextAsync(temporary, WallpaperPresentationStorage.Serialize(next), cancellationToken);
      _wallpaperHost.SetReveal(percent);
      try { File.Move(temporary, path, overwrite: true); }
      catch { _wallpaperHost.SetReveal(previous); throw; }
      _savedPresentation = next;
    }
    finally { File.Delete(temporary); }
  }

  private WallpaperPresentation ReadNativePresentation()
  {
    var path = Path.Combine(_nativeDataRoot, "preferences.json");
    try
    {
      if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        return WallpaperPresentation.Default;
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (stream.Length is < 1 or > 2048) return WallpaperPresentation.Default;
      using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
      using var json = JsonDocument.Parse(reader.ReadToEnd());
      return WallpaperPresentationStorage.Read(json.RootElement);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
      InvalidOperationException or KeyNotFoundException) { return WallpaperPresentation.Default; }
  }

  private void SavePresentation(WallpaperPresentation presentation)
  {
    presentation.Validate();
    EnsureNativeDataDirectory();
    var path = Path.Combine(_nativeDataRoot, "preferences.json");
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      File.WriteAllText(temporary, WallpaperPresentationStorage.Serialize(presentation));
      File.Move(temporary, path, overwrite: true);
    }
    finally { File.Delete(temporary); }
  }

  private void EnsureNativeDataDirectory()
  {
    for (var path = Path.Combine(_nativeDataRoot, "preferences.json"); path is not null; path = Path.GetDirectoryName(path))
      if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("壁纸缓存路径包含重定向，请使用普通目录。");
    Directory.CreateDirectory(_nativeDataRoot);
  }

  public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    _applyCancellation?.Cancel();
    if (paused) _wallpaperHost.Pause(); else _wallpaperHost.Resume();
    return Task.CompletedTask;
  }

  public Task RemoveWallpaperAsync(CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    _applyCancellation?.Cancel();
    _wallpaperHost.Remove();
    _appliedTheme = null;
    _appliedMediaPath = null;
    _appliedHistory.Clear();
    _renderedHistory.Clear();
    lock (_mediaProtectionLock) _committedMediaPaths = Array.Empty<string>();
    _storeGeneration = null;
    _preferenceError = null;
    return Task.CompletedTask;
  }

  public Task RestoreOriginalAsync(CancellationToken cancellationToken = default)
  {
    // Keep the reset and its tiny preferences write in the same UI turn. An
    // older async reset must not overwrite a subsequently applied wallpaper.
    RemoveWallpaperAsync(cancellationToken).GetAwaiter().GetResult();
    _savedPresentation = WallpaperPresentation.Default;
    _wallpaperHost.SetReveal(_savedPresentation.RevealPercent);
    SavePresentation(_savedPresentation);
    return Task.CompletedTask;
  }

  public DreamSkinStatus GetStatus()
  {
    var current = _appliedHistory.TryGetValue(_wallpaperHost.ActiveGeneration, out var saved)
      ? saved : (_appliedTheme, _appliedMediaPath);
    return new DreamSkinStatus(_wallpaperHost.IsActive,
      _clientRunningProbe(), _wallpaperHost.IsPaused,
      current.Item1?.Name, current.Item2, current.Item1?.Kind, _wallpaperHost.RevealPercent,
      RuntimeError: _wallpaperHost.LastError ?? _preferenceError,
      AutomaticPauseReason: _wallpaperHost.AutomaticPauseReason);
  }

  private async Task<ProcessResult> RunManagerCommandAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var result = await _execute(_runtime.ManagerCommandScript, arguments.ToArray(), cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    return result;
  }

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true; _applyCancellation?.Cancel();
    try { ShutdownMediaPreparationAsync().GetAwaiter().GetResult(); }
    catch (Exception error) { Program.AppendErrorLog(error); }
    _preparationLifetime.Dispose(); _wallpaperHost.Dispose();
  }

  private static SavedTheme ParseSavedTheme(JsonElement element) => new(
    RequireJsonString(element, "themeId", "id"), RequireJsonString(element, "name"),
    ParseWallpaperKind(RequireJsonString(element, "mediaType")));

  private static WallpaperEngineItem ParseWallpaperEngineItem(JsonElement element)
  {
    if (!element.TryGetProperty("length", out var lengthElement) || !lengthElement.TryGetInt64(out var length) || length < 1)
      throw new InvalidOperationException("Wallpaper Engine 条目缺少有效的媒体大小。");
    return new WallpaperEngineItem(RequireJsonString(element, "workshopId"), RequireJsonString(element, "name"),
      RequireJsonString(element, "workshopRoot"), RequireJsonString(element, "projectDirectory"),
      RequireJsonString(element, "relativePath"), RequireJsonString(element, "mediaPath"),
      ParseWallpaperKind(RequireJsonString(element, "mediaType")), length);
  }

  private static string RequireJsonString(JsonElement element, string property, string? fallbackProperty = null)
  {
    if (element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
      return value.GetString()!;
    if (fallbackProperty is not null && element.TryGetProperty(fallbackProperty, out value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString()!;
    throw new InvalidOperationException($"主题响应缺少有效字段：{property}。");
  }

  private static WallpaperKind ParseWallpaperKind(string mediaType) => mediaType switch
  {
    "video" => WallpaperKind.Video,
    "scene" => WallpaperKind.Scene,
    "image" => WallpaperKind.Image,
    _ => throw new InvalidOperationException($"主题响应包含未知媒体类型：{mediaType}。"),
  };

  private static bool IsAnyProcessRunning(string name)
  {
    var processes = Process.GetProcessesByName(name);
    try { return processes.Any(process => !process.HasExited); }
    finally { foreach (var process in processes) process.Dispose(); }
  }
}
