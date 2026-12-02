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

  public DreamSkinService(RuntimeProvisioner runtime,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? execute = null,
    IWallpaperHost? wallpaperHost = null, string? nativeDataRoot = null, Func<bool>? clientRunningProbe = null)
  {
    _runtime = runtime;
    _nativeDataRoot = Path.GetFullPath(nativeDataRoot ?? Path.Combine(AppContext.BaseDirectory, "native-wallpaper-cache"));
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
        await ApplyWallpaperEngineSceneFallbackAsync(item.Path,
          new InvalidOperationException("整窗模式使用场景的静态预览。"), applying.Token, presentation);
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
      throw new InvalidOperationException("整窗模式暂不支持场景动画，请选择场景的静态预览图。");
    if (!Path.IsPathFullyQualified(mediaPath) || !File.Exists(mediaPath))
      throw new InvalidOperationException("壁纸文件已经移动或不可读取。");
    ReportApplyProgress(48, "正在准备画面…");
    // Retire a previous renderer skin without closing its client. Native
    // wallpaper uses the ordinary window and never resumes that watcher.
    var pause = await RunManagerCommandAsync(new[] { "-Action", "Pause" }, cancellationToken);
    pause.ThrowIfFailed("停用旧壁纸层");
    ReportApplyProgress(65, "正在加载画面…");
    await _wallpaperHost.ApplyAsync(mediaPath, theme.Kind, clients, cancellationToken, presentation);
    ReportApplyProgress(94, "正在完成应用…");
    _appliedTheme = theme;
    _appliedMediaPath = mediaPath;
    _appliedHistory[_wallpaperHost.ActiveGeneration] = (theme, mediaPath);
    _storeGeneration = _wallpaperHost.ActiveGeneration;
    foreach (var generation in _appliedHistory.Keys.Where(key => key != _wallpaperHost.ActiveGeneration &&
      key != _wallpaperHost.FallbackGeneration).ToArray()) _appliedHistory.Remove(generation);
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
    return theme;
  }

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
      throw new InvalidOperationException("整窗模式暂以静态预览显示场景壁纸。");
    _storeGeneration = null;
    var result = await RunManagerCommandAsync(new[] { "-Action", "UseWallpaperEngine", "-Path", mediaPath }, cancellationToken);
    result.ThrowIfFailed("读取 Wallpaper Engine 壁纸");
    return await ApplyPreparedThemeAsync(result.StandardOutput, clients, cancellationToken, presentation);
  }

  public async Task ApplyWallpaperEngineSceneFallbackAsync(string mediaPath, Exception origin,
    CancellationToken cancellationToken = default, WallpaperPresentation? presentation = null)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var previewPath = WallpaperEngineReferenceCatalog.FindScenePreviewPath(mediaPath)
      ?? throw new InvalidOperationException($"{origin.Message}；也未找到可用的静态预览图。", origin);
    var staticPreview = PrepareStaticPreview(previewPath, _runtime.StateRoot);
    try { await ApplyWallpaperAsync(staticPreview, cancellationToken, presentation); }
    finally
    {
      if (!staticPreview.Equals(previewPath, StringComparison.OrdinalIgnoreCase)) File.Delete(staticPreview);
    }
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
    return themes.EnumerateArray().Select(ParseSavedTheme).ToArray();
  }

  public async Task<SavedTheme> SaveCurrentThemeAsync(string name, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("主题名称不能为空。", nameof(name));
    if (_applyCancellation is not null)
      throw new InvalidOperationException("请等待当前应用完成，再保存主题。");
    if (_storeGeneration is null || _storeGeneration != _wallpaperHost.ActiveGeneration)
      throw new InvalidOperationException("请选择要保存的壁纸并点击「应用」，成功后再保存，避免保存到播放失败的壁纸。");
    var result = await RunManagerCommandAsync(new[] { "-Action", "SaveTheme", "-Name", name.Trim() }, cancellationToken);
    result.ThrowIfFailed("保存当前主题");
    using var response = JsonDocument.Parse(result.StandardOutput);
    return ParseSavedTheme(response.RootElement);
  }

  public async Task<SavedTheme> ApplySavedThemeAsync(string themeId, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(themeId)) throw new ArgumentException("主题标识不能为空。", nameof(themeId));
    var clients = await ReadOfficialClientsAsync(cancellationToken);
    _storeGeneration = null;
    var result = await RunManagerCommandAsync(new[] { "-Action", "UseTheme", "-ThemeId", themeId }, cancellationToken);
    result.ThrowIfFailed("读取已保存主题");
    return await ApplyPreparedThemeAsync(result.StandardOutput, clients, cancellationToken);
  }

  public async Task<WallpaperItem> GetSavedThemeWallpaperAsync(SavedTheme theme,
    CancellationToken cancellationToken = default)
  {
    var result = await RunManagerCommandAsync(new[] { "-Action", "ReadTheme", "-ThemeId", theme.Id }, cancellationToken);
    result.ThrowIfFailed("读取已保存主题的预览");
    using var document = JsonDocument.Parse(result.StandardOutput);
    var loaded = ParseSavedTheme(document.RootElement);
    var path = RequireJsonString(document.RootElement, "mediaPath");
    if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !WallpaperCatalog.IsSupported(path))
      throw new InvalidOperationException("该主题没有可以预览的图片或视频。");
    var info = new FileInfo(path);
    return new WallpaperItem(info.FullName, loaded.Name, info.Extension.ToUpperInvariant(), loaded.Kind,
      info.Length, info.LastWriteTime);
  }

  public async Task SetRevealAsync(int percent, CancellationToken cancellationToken = default)
  {
    if (percent is < 0 or > 60) throw new ArgumentOutOfRangeException(nameof(percent));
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

  public void Dispose() { _applyCancellation?.Cancel(); _wallpaperHost.Dispose(); }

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
