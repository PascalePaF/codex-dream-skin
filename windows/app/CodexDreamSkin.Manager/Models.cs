using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

internal enum WallpaperKind
{
  Image,
  Video,
  Scene,
}

internal enum WallpaperSource
{
  Library,
  WallpaperEngine,
  RenderedScene,
}

internal sealed class WallpaperEngineReference
{
  public string WorkshopId { get; set; } = string.Empty;
  public string WorkshopRoot { get; set; } = string.Empty;
  public string RelativePath { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
  public WorkshopProjectType? ProjectType { get; set; }
  public string? RenderedImagePath { get; set; }
  public string? RenderedImageSha256 { get; set; }
  public int RenderedWidth { get; set; }
  public int RenderedHeight { get; set; }
  public string? RenderedVideoPath { get; set; }
  public string? RenderedVideoSha256 { get; set; }
  [JsonExtensionData]
  public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal sealed record WallpaperItem(
  string Path,
  string Name,
  string Extension,
  WallpaperKind Kind,
  long Length,
  DateTime LastWriteTime,
  WallpaperSource Source = WallpaperSource.Library,
  WallpaperEngineReference? WallpaperEngineReference = null)
{
  internal WorkshopProjectType? ProjectType { get; init; }
  internal string? ProjectCoverPath { get; init; }
  [JsonIgnore] internal WorkshopOriginalStream? OriginalStream { get; init; }
  // Only a resolved playback source can carry this marker. Never promote a
  // Workshop preview into the library's full-resolution render reference.
  [JsonIgnore] internal bool TemporaryWorkshopCover { get; init; }
  public string TypeLabel => ProjectType switch
  {
    WorkshopProjectType.Web when !string.IsNullOrEmpty(WallpaperEngineReference?.RenderedVideoPath) => "网页壁纸 · 封面与视频",
    { } type => WorkshopProjectedCover.Label(type) + " · 工坊封面",
    _ when Kind == WallpaperKind.Video => "动态壁纸",
    _ when Kind == WallpaperKind.Scene => "场景壁纸",
    _ => "静态壁纸",
  };
  public string SourceLabel => Source == WallpaperSource.WallpaperEngine
    ? $"Wallpaper Engine · {TypeLabel}"
    : TypeLabel;
  public string SizeLabel => Length >= 1024L * 1024L
    ? $"{Length / 1024d / 1024d:0.#} MB"
    : $"{Math.Max(1, Length / 1024d):0} KB";
}

internal sealed record SavedTheme(string Id, string Name, WallpaperKind Kind)
{
  public string TypeLabel => Kind switch
  {
    WallpaperKind.Video => "动态壁纸",
    WallpaperKind.Scene => "场景壁纸",
    _ => "静态壁纸",
  };

  public override string ToString() => $"{Name} · {TypeLabel}";
}

internal sealed record WallpaperEngineItem(
  string WorkshopId,
  string Name,
  string WorkshopRoot,
  string ProjectDirectory,
  string RelativePath,
  string MediaPath,
  WallpaperKind Kind,
  long Length,
  WorkshopProjectType? ProjectType = null)
{
  public string TypeLabel => ProjectType is { } type ? WorkshopProjectedCover.Label(type) + " · 工坊封面" : Kind switch
  {
    WallpaperKind.Video => "动态壁纸",
    WallpaperKind.Scene => "场景壁纸",
    _ => "静态壁纸",
  };

  public string SizeLabel => Length >= 1024L * 1024L
    ? $"{Length / 1024d / 1024d:0.#} MB"
    : $"{Math.Max(1, Length / 1024d):0} KB";

  public override string ToString() => ProjectType is null ? $"{Name} · {TypeLabel} · {SizeLabel}" : $"{Name} · {TypeLabel}";
}

internal sealed record DreamSkinStatus(
  bool WatcherRunning,
  bool CodexRunning,
  bool Paused,
  string? ActiveTheme,
  string? MediaPath,
  WallpaperKind? MediaKind,
  int RevealPercent,
  int? PanelTransparencyPercent = null,
  string? RuntimeError = null,
  string? AutomaticPauseReason = null)
{
  public string Summary => Paused
    ? CodexRunning
      ? "Codex 已打开 · 整窗壁纸已暂停"
      : "Codex 未打开 · 整窗壁纸已暂停"
    : WatcherRunning
      ? CodexRunning
        ? "Codex 已打开 · 整窗壁纸运行中"
        : "Codex 未打开 · 整窗壁纸未应用"
      : CodexRunning
        ? "Codex 已打开 · 整窗壁纸未应用"
        : "Codex 未打开 · 整窗壁纸未应用";

  public string CurrentWallpaperLabel => !string.IsNullOrWhiteSpace(ActiveTheme)
    ? ActiveTheme
    : !string.IsNullOrWhiteSpace(MediaPath)
      ? Path.GetFileNameWithoutExtension(MediaPath)
      : "未设置";
}

internal sealed class AppSettings
{
  public CodexStatusbarPreferences CodexStatusbar { get; set; } = new();
  // Only a new profile has a pending choice. Existing profiles, including explicit opt-outs,
  // predate this property and must never be prompted just because the app was updated.
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool StatusbarPromptPending { get; set; }
  public string LibraryPath { get; set; } = SettingsStore.DefaultLibraryPath;
  public bool StartWithWindows { get; set; }
  public bool MinimizeToTrayOnClose { get; set; } = true;
  public bool IsLightTheme { get; set; }
  public string AppearanceThemeId { get; set; } = "classic";
  public int UndoHistoryLimit { get; set; } = 20;
  public bool SaveParametersOnApply { get; set; } = true;
  public int WallpaperCardWidth { get; set; } = 226;
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public LibrarySortOrder LibrarySort { get; set; }
  public bool AutoGroupWallpaperEngine { get; set; } = true;
  public string? WallpaperEngineAutoGroupId { get; set; }
  public bool AutoGenerateEnabled { get; set; } = true;
  public bool AllowTemporarySceneCover { get; set; }
  public bool AutoGenerateVideo { get; set; } = true;
  public bool RecordWebWallpapers { get; set; } = true;
  public int AutoGenerateVideoSeconds { get; set; } = 10;
  public int CacheLimitGiB { get; set; } = 10;
  public bool AutoCheckUpdates { get; set; } = true;
  public bool AutoDownloadUpdates { get; set; } = true;
  public bool GenerateOnlyOnAcPower { get; set; }
  public bool GenerateOnlyWhenIdle { get; set; }
  public bool PauseGenerationWhenFullscreen { get; set; }
  public bool ShowManagerResourceUsage { get; set; } = true;
  public bool LowGpuPlayback { get; set; }
  public bool MatchDesktopColors { get; set; }
  public bool AdaptivePlayback { get; set; }
  public int GenerationIdleSeconds { get; set; } = 60;
  public Dictionary<string, WallpaperGroupPlaylist> GroupPlaylists { get; set; } = new(StringComparer.Ordinal);
  public WallpaperSchedule? WallpaperSchedule { get; set; }
  public List<string> FavoriteWallpaperKeys { get; set; } = new();
  public List<WallpaperEngineReference> WallpaperEngineImports { get; set; } = new();
  public double SidebarFraction { get; set; } = 0.18;
  public double LibraryFraction { get; set; } = 54d / 82d;
  public ManagerWindowPlacement? WindowPlacement { get; set; }
  public int LibrarySchemaVersion { get; set; }
  public List<WallpaperLibraryGroup> LibraryGroups { get; set; } = new();
  public List<string> LibraryGroupOrder { get; set; } = new();
  public Dictionary<string, string> BuiltInGroupNames { get; set; } = new(StringComparer.Ordinal);
  public List<string> ExcludedWallpaperKeys { get; set; } = new();
  public List<string> LocalWallpaperPaths { get; set; } = new();
  public Dictionary<string, string> LocalWallpaperNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
  [JsonExtensionData]
  public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal sealed class WallpaperLibraryGroup
{
  public string Id { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
  public List<string> WallpaperKeys { get; set; } = new();
  [JsonExtensionData]
  public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal sealed record WallpaperLibraryGroupInfo(string Id, string Name, bool IsBuiltIn);

internal sealed class SettingsStore
{
  internal const int MaximumSettingsBytes = 8 * 1024 * 1024;
  private static readonly object StorageLock = new();
  private bool _hasBaseline;
  private byte[]? _baselineHash;
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 32,
  };

  public static string DefaultLibraryPath => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
    "Codex壁纸库");

  public SettingsStore(string? settingsPath = null)
  {
    SettingsPath = Path.GetFullPath(settingsPath ?? Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "CodexDreamSkin",
      "manager-settings.json"));
  }

  public string SettingsPath { get; }

  public AppSettings Load()
  {
    lock (StorageLock)
    {
      var bytes = ReadExisting();
      var settings = bytes is null ? new AppSettings { StatusbarPromptPending = true } : Deserialize(bytes);
      WallpaperLibraryState.Normalize(settings);
      RememberBaseline(bytes);
      return settings;
    }
  }

  public void Save(AppSettings settings)
  {
    ArgumentNullException.ThrowIfNull(settings);
    lock (StorageLock)
    {
      // Read and validate the destination even when the caller did not Load().
      // A corrupt settings file must never be replaced by an empty/default library.
      var original = ReadExisting();
      var previous = original is null ? null : Deserialize(original);
      if ((!_hasBaseline && original is not null) ||
          (_hasBaseline && !MatchesBaseline(original)))
        throw new IOException("壁纸库设置尚未读取或已被其他程序修改，请重新打开管理器后再保存。");
      WallpaperLibraryState.Normalize(settings);
      settings.WallpaperSchedule?.Validate();
      if (previous is not null) PreserveUnknownFields(previous, settings);
      var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
      if (bytes.Length > MaximumSettingsBytes)
        throw new InvalidDataException("壁纸库设置过大，未保存任何修改。");
      _ = Deserialize(bytes);

      var directory = Path.GetDirectoryName(SettingsPath)!;
      EnsureNoReparsePoints(directory);
      Directory.CreateDirectory(directory);
      EnsureNoReparsePoints(directory);
      var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
          FileShare.None, 4096, FileOptions.WriteThrough))
        {
          stream.Write(bytes);
          stream.Flush(flushToDisk: true);
        }
        var current = ReadExisting();
        if ((original is null) != (current is null) ||
            (original is not null && !original.AsSpan().SequenceEqual(current)))
          throw new IOException("壁纸库设置已被其他程序更改，请重新打开管理器后再保存。");
        EnsureNoReparsePoints(temporary);
        // Both files are in the same directory: rename is atomic and a failed
        // replacement leaves the previous settings intact.
        File.Move(temporary, SettingsPath, overwrite: original is not null);
        RememberBaseline(bytes);
      }
      finally
      {
        if (File.Exists(temporary))
        {
          EnsureNoReparsePoints(temporary);
          File.Delete(temporary);
        }
      }
    }
  }

  internal void VerifyCacheBaseline()
  {
    lock (StorageLock)
      if (!_hasBaseline || !MatchesBaseline(ReadExisting()))
        throw new IOException("壁纸库已在其他位置更改，请重新打开管理器后再检查缓存。");
  }

  private void RememberBaseline(byte[]? bytes)
  {
    _baselineHash = bytes is null ? null : SHA256.HashData(bytes);
    _hasBaseline = true;
  }

  private bool MatchesBaseline(byte[]? bytes) => bytes is null
    ? _baselineHash is null
    : _baselineHash is not null && SHA256.HashData(bytes).AsSpan().SequenceEqual(_baselineHash);

  private byte[]? ReadExisting()
  {
    EnsureNoReparsePoints(SettingsPath);
    try
    {
      using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (stream.Length is <= 0 or > MaximumSettingsBytes)
        throw new InvalidDataException("壁纸库设置为空或超出大小限制，已保留原文件。");
      var bytes = new byte[(int)stream.Length];
      stream.ReadExactly(bytes);
      if (stream.ReadByte() != -1)
        throw new IOException("读取期间壁纸库设置发生变化，请重试。");
      return bytes;
    }
    catch (FileNotFoundException) { return null; }
    catch (DirectoryNotFoundException) { return null; }
  }

  private static AppSettings Deserialize(byte[] bytes)
  {
    try
    {
      // Older PowerShell/manual settings may include a UTF-8 BOM. Keep the
      // original bytes for conflict detection but omit it while parsing JSON.
      var jsonBytes = bytes.AsMemory();
      if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
        jsonBytes = jsonBytes[3..];
      using var document = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions { MaxDepth = 32 });
      if (document.RootElement.ValueKind != JsonValueKind.Object)
        throw new JsonException("Expected a settings object.");
      ValidateUniqueProperties(document.RootElement);
      var settings = JsonSerializer.Deserialize<AppSettings>(jsonBytes.Span, JsonOptions)
        ?? throw new JsonException("Expected a settings object.");
      // A32/A33 stored the optional overlay as a boolean. Consume either choice
      // here so PreserveUnknownFields cannot bring it back on the next save.
      if (settings.ExtensionData is { } extra && extra.Remove("ThemedConversationScroll", out var legacyScroll) &&
          legacyScroll.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new JsonException("Expected a boolean for the legacy sidebar preference.");
      WallpaperLibraryState.Normalize(settings);
      settings.WallpaperSchedule?.Validate();
      return settings;
    }
    catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
    {
      throw new InvalidDataException("壁纸库设置损坏或格式不受支持，已保留原文件；请恢复有效的设置备份。", exception);
    }
  }

  private static void ValidateUniqueProperties(JsonElement element)
  {
    if (element.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var property in element.EnumerateObject())
      {
        if (!names.Add(property.Name)) throw new JsonException("Duplicate settings property.");
        ValidateUniqueProperties(property.Value);
      }
    }
    else if (element.ValueKind == JsonValueKind.Array)
      foreach (var value in element.EnumerateArray()) ValidateUniqueProperties(value);
  }

  private static void PreserveUnknownFields(AppSettings previous, AppSettings next)
  {
    next.ExtensionData = MergeUnknown(previous.ExtensionData, next.ExtensionData);
    if (previous.WallpaperSchedule is { } oldSchedule && next.WallpaperSchedule is { } schedule)
    {
      schedule.ExtensionData = MergeUnknown(oldSchedule.ExtensionData, schedule.ExtensionData);
      foreach (var entry in schedule.Entries)
      {
        var old = oldSchedule.Entries.FirstOrDefault(candidate => candidate.Id == entry.Id);
        if (old is not null) entry.ExtensionData = MergeUnknown(old.ExtensionData, entry.ExtensionData);
      }
    }
    foreach (var group in next.LibraryGroups)
    {
      var old = previous.LibraryGroups.FirstOrDefault(candidate => candidate.Id == group.Id);
      if (old is not null) group.ExtensionData = MergeUnknown(old.ExtensionData, group.ExtensionData);
    }
    if (!previous.WallpaperEngineImports.Any(reference => reference.ExtensionData is { Count: > 0 })) return;
    var originals = new Dictionary<WallpaperEngineReference, WallpaperEngineReference>(WorkshopIdentity.Instance);
    foreach (var old in previous.WallpaperEngineImports) originals.TryAdd(old, old);
    foreach (var reference in next.WallpaperEngineImports)
      if (originals.TryGetValue(reference, out var original))
        reference.ExtensionData = MergeUnknown(original.ExtensionData, reference.ExtensionData);
  }

  private sealed class WorkshopIdentity : IEqualityComparer<WallpaperEngineReference>
  {
    public static readonly WorkshopIdentity Instance = new();
    public bool Equals(WallpaperEngineReference? x, WallpaperEngineReference? y) =>
      ReferenceEquals(x, y) || (x is not null && y is not null &&
        string.Equals(x.WorkshopId, y.WorkshopId, StringComparison.Ordinal) &&
        string.Equals(x.WorkshopRoot, y.WorkshopRoot, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase));

    public int GetHashCode(WallpaperEngineReference value)
    {
      var hash = new HashCode();
      hash.Add(value.WorkshopId, StringComparer.Ordinal);
      hash.Add(value.WorkshopRoot, StringComparer.OrdinalIgnoreCase);
      hash.Add(value.RelativePath, StringComparer.OrdinalIgnoreCase);
      return hash.ToHashCode();
    }
  }

  private static Dictionary<string, JsonElement>? MergeUnknown(
    Dictionary<string, JsonElement>? previous, Dictionary<string, JsonElement>? next)
  {
    if (previous is null || previous.Count == 0) return next;
    next ??= new(StringComparer.Ordinal);
    // This version cannot edit fields it does not understand. Copy these
    // values even when callers construct a fresh model after a successful Load().
    foreach (var entry in previous) next[entry.Key] = entry.Value.Clone();
    return next;
  }

  internal static void EnsureNoReparsePoints(string path)
  {
    for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current);
         current = Path.GetDirectoryName(current))
    {
      try
      {
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
          throw new IOException("壁纸库设置或引用路径不能经过链接或重定向目录。");
      }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
    }
  }
}
