namespace CodexDreamSkin.Manager;

// Library membership is metadata only. None of these operations deletes,
// moves, or overwrites a wallpaper or a Wallpaper Engine project.
internal static class WallpaperLibraryState
{
  public const string AllGroupId = "all";
  public const string UngroupedGroupId = "ungrouped";
  // A colon was never allowed in custom IDs, so an older custom group cannot
  // collide with this view even if it was named "收藏" or had ID "favorites".
  public const string FavoritesGroupId = "builtin:favorites";
  public const string WallpaperEngineGroupId = "wallpaper-engine";
  private static readonly string[] BuiltInGroupIds = { AllGroupId, FavoritesGroupId, UngroupedGroupId };
  public const int CurrentSchemaVersion = 1;
  public const int MaximumGroups = 128;
  public const int MaximumItems = 10000;
  public const int MaximumGroupNameLength = 60;
  private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

  public static string KeyFor(WallpaperItem item)
  {
    ArgumentNullException.ThrowIfNull(item);
    return NormalizePath(item.Path);
  }

  public static bool Normalize(AppSettings settings)
  {
    ArgumentNullException.ThrowIfNull(settings);
    if (settings.LibrarySchemaVersion < 0 || settings.LibrarySchemaVersion > CurrentSchemaVersion)
      throw new InvalidDataException("壁纸分组设置来自不受支持的版本。");
    var changed = false;
    if (settings.AppearanceThemeId != "classic")
    {
      settings.AppearanceThemeId = "classic";
      changed = true;
    }
    if (settings.UndoHistoryLimit is < 1 or > 100)
    {
      settings.UndoHistoryLimit = 20;
      changed = true;
    }
    if (settings.AutoGenerateVideoSeconds is not (5 or 10 or 15 or 30))
    {
      settings.AutoGenerateVideoSeconds = 10;
      changed = true;
    }
    if (settings.WallpaperCardWidth is not (180 or 226 or 300))
    {
      settings.WallpaperCardWidth = 226;
      changed = true;
    }
    if (string.IsNullOrWhiteSpace(settings.LibraryPath))
    {
      settings.LibraryPath = SettingsStore.DefaultLibraryPath;
      changed = true;
    }
    if (settings.LibraryPath.Length > 4096 || !Path.IsPathFullyQualified(settings.LibraryPath))
      throw new InvalidDataException("壁纸库目录格式无效。");
    if (settings.WallpaperEngineImports is null) { settings.WallpaperEngineImports = new(); changed = true; }
    if (settings.LibraryGroups is null) { settings.LibraryGroups = new(); changed = true; }
    if (settings.LibraryGroupOrder is null) { settings.LibraryGroupOrder = new(); changed = true; }
    if (settings.BuiltInGroupNames is null) { settings.BuiltInGroupNames = new(StringComparer.Ordinal); changed = true; }
    if (settings.ExcludedWallpaperKeys is null) { settings.ExcludedWallpaperKeys = new(); changed = true; }
    if (settings.FavoriteWallpaperKeys is null) { settings.FavoriteWallpaperKeys = new(); changed = true; }
    CheckLimit(settings.FavoriteWallpaperKeys.Count, MaximumItems);
    changed |= NormalizePaths(settings.FavoriteWallpaperKeys);
    if (settings.CacheLimitGiB is < 1 or > 1024) { settings.CacheLimitGiB = 10; changed = true; }
    if (settings.GenerationIdleSeconds is < 15 or > 3600) { settings.GenerationIdleSeconds = 60; changed = true; }
    if (settings.LocalWallpaperPaths is null) { settings.LocalWallpaperPaths = new(); changed = true; }
    if (settings.LocalWallpaperNames is null) { settings.LocalWallpaperNames = new(StringComparer.OrdinalIgnoreCase); changed = true; }
    CheckLimit(settings.LocalWallpaperNames.Count, MaximumItems);
    var localNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var pair in settings.LocalWallpaperNames)
    {
      if (!TryNormalizePath(pair.Key, out var path) || string.IsNullOrWhiteSpace(pair.Value) ||
          pair.Value.Length > 160 || pair.Value.Any(char.IsControl) || !localNames.TryAdd(path, pair.Value))
        throw new InvalidDataException("本地壁纸名称记录无效。");
    }
    settings.LocalWallpaperNames = localNames;
    CheckLimit(settings.WallpaperEngineImports.Count, MaximumItems);
    CheckLimit(settings.LibraryGroups.Count, MaximumGroups);
    CheckLimit(settings.ExcludedWallpaperKeys.Count, MaximumItems);
    CheckLimit(settings.LocalWallpaperPaths.Count, MaximumItems);
    CheckLimit(settings.LibraryGroupOrder.Count, MaximumGroups + BuiltInGroupIds.Length);
    CheckLimit(settings.BuiltInGroupNames.Count, BuiltInGroupIds.Length);
    foreach (var reference in settings.WallpaperEngineImports)
    {
      if (reference is null || reference.WorkshopId is null || reference.WorkshopRoot is null ||
          reference.RelativePath is null || reference.Name is null || reference.WorkshopId.Length > 128 ||
          reference.WorkshopRoot.Length > 4096 || reference.RelativePath.Length > 4096 || reference.Name.Length > 4096)
        throw new InvalidDataException("Wallpaper Engine 导入记录格式无效。");
    }
    changed |= NormalizePaths(settings.ExcludedWallpaperKeys);
    changed |= NormalizePaths(settings.LocalWallpaperPaths);
    var ids = new HashSet<string>(StringComparer.Ordinal);
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var membershipCount = 0;
    foreach (var group in settings.LibraryGroups)
    {
      if (group is null || !ValidGroupId(group.Id) || !ids.Add(group.Id))
        throw new InvalidDataException("壁纸分组标识无效或重复。");
      var name = ValidateName(group.Name);
      if (!names.Add(name)) throw new InvalidDataException("壁纸分组名称重复。");
      if (group.Name != name) { group.Name = name; changed = true; }
      if (group.WallpaperKeys is null) { group.WallpaperKeys = new(); changed = true; }
      CheckLimit(group.WallpaperKeys.Count, MaximumItems);
      membershipCount += group.WallpaperKeys.Count;
      CheckLimit(membershipCount, 100000);
      changed |= NormalizePaths(group.WallpaperKeys);
    }
    if (settings.LibrarySchemaVersion == 0)
    {
      var importedKeys = settings.WallpaperEngineImports
        .Select(reference => TryKeyForReference(reference, out var key) ? key : null)
        .OfType<string>().Distinct(KeyComparer)
        .Except(settings.ExcludedWallpaperKeys, KeyComparer).ToArray();
      if (importedKeys.Length > 0)
      {
        var group = settings.LibraryGroups.FirstOrDefault(group => group.Id == WallpaperEngineGroupId) ??
          settings.LibraryGroups.FirstOrDefault(group =>
            group.Name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase));
        if (group is null)
        {
          CheckLimit(settings.LibraryGroups.Count + 1, MaximumGroups);
          group = new WallpaperLibraryGroup { Id = WallpaperEngineGroupId, Name = "Wallpaper Engine" };
          settings.LibraryGroups.Add(group);
        }
        foreach (var key in importedKeys)
          if (!group.WallpaperKeys.Contains(key, KeyComparer)) group.WallpaperKeys.Add(key);
        CheckLimit(group.WallpaperKeys.Count, MaximumItems);
      }
      changed = true;
    }
    changed |= NormalizeGroupPresentation(settings);
    changed |= NormalizePlaylists(settings);
    if (settings.LibrarySchemaVersion != CurrentSchemaVersion)
    {
      settings.LibrarySchemaVersion = CurrentSchemaVersion;
      changed = true;
    }
    return changed;
  }

  public static IReadOnlyList<WallpaperLibraryGroupInfo> GetOrderedGroups(AppSettings settings)
  {
    Normalize(settings);
    return settings.LibraryGroupOrder.Select(id => new WallpaperLibraryGroupInfo(
      id, DisplayNameCore(settings, id), IsBuiltInGroup(id))).ToArray();
  }

  private static bool NormalizePlaylists(AppSettings settings)
  {
    if (settings.GroupPlaylists is null)
    {
      settings.GroupPlaylists = new(StringComparer.Ordinal);
      return true;
    }
    CheckLimit(settings.GroupPlaylists.Count, MaximumGroups + 4);
    var changed = false;
    var membershipCount = 0;
    foreach (var entry in settings.GroupPlaylists.ToArray())
    {
      if (!settings.LibraryGroupOrder.Contains(entry.Key, StringComparer.Ordinal))
      {
        settings.GroupPlaylists.Remove(entry.Key);
        changed = true;
        continue;
      }
      var playlist = entry.Value;
      if (playlist is null || !Enum.IsDefined(playlist.Mode) ||
          !WallpaperGroupPlaylist.ValidIntervals(playlist.IntervalSeconds, playlist.LoopIntervalSeconds, playlist.ShuffleIntervalSeconds))
        throw new InvalidDataException("分组播放设置无效。");
      if (playlist.Durations is { } intervals)
      {
        CheckLimit(intervals.Count, MaximumItems);
        var normalized = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, seconds) in intervals)
        {
          var path = NormalizePath(key);
          if (seconds is < WallpaperGroupPlaylist.MinimumSeconds or > WallpaperGroupPlaylist.MaximumSeconds ||
              !normalized.TryAdd(path, seconds)) throw new InvalidDataException("单张播放时长设置无效。");
          changed |= path != key;
        }
        playlist.Durations = normalized;
        membershipCount += intervals.Count;
        CheckLimit(membershipCount, 100000);
      }
      if (playlist.Members is not { } members) continue;
      CheckLimit(members.Count, MaximumItems);
      membershipCount += members.Count;
      CheckLimit(membershipCount, 100000);
      changed |= NormalizePaths(members);
    }
    return changed;
  }

  public static string DisplayName(AppSettings settings, string groupId)
  {
    Normalize(settings);
    return DisplayNameCore(settings, groupId);
  }

  public static bool IsBuiltInGroup(string groupId) => groupId is AllGroupId or FavoritesGroupId or UngroupedGroupId;

  public static bool ReorderGroup(AppSettings settings, string sourceId, string targetId, bool after)
  {
    Normalize(settings);
    if (!settings.LibraryGroupOrder.Contains(sourceId, StringComparer.Ordinal) ||
        !settings.LibraryGroupOrder.Contains(targetId, StringComparer.Ordinal))
      throw new ArgumentException("所选分组已不存在，请重新选择分组。");
    if (sourceId == targetId) return false;
    var next = new List<string>(settings.LibraryGroupOrder);
    next.Remove(sourceId);
    next.Insert(next.IndexOf(targetId) + (after ? 1 : 0), sourceId);
    if (next.SequenceEqual(settings.LibraryGroupOrder, StringComparer.Ordinal)) return false;
    settings.LibraryGroupOrder = next;
    return true;
  }

  public static IReadOnlyList<WallpaperItem> Filter(
    AppSettings settings, IEnumerable<WallpaperItem> items, string groupId)
  {
    Normalize(settings);
    ArgumentNullException.ThrowIfNull(items);
    var excluded = new HashSet<string>(settings.ExcludedWallpaperKeys, KeyComparer);
    var seen = new HashSet<string>(KeyComparer);
    var includes = GroupMembership(settings, groupId);
    var result = new List<WallpaperItem>();
    foreach (var item in items)
    {
      if (item is null || !TryNormalizePath(item.Path, out var key) || excluded.Contains(key) || !seen.Add(key))
        continue;
      if (!includes(key)) continue;
      result.Add(item);
      CheckLimit(result.Count, MaximumItems);
    }
    return result;
  }

  // Use exactly the same membership test on an already validated, sorted
  // library index. The caller supplies normalized settings and canonical keys.
  internal static Func<string, bool> GroupMembership(AppSettings settings, string groupId)
  {
    if (groupId == AllGroupId) return static _ => true;
    IEnumerable<string> keys = groupId switch
    {
      FavoritesGroupId => settings.FavoriteWallpaperKeys,
      UngroupedGroupId => settings.LibraryGroups.SelectMany(group => group.WallpaperKeys),
      _ => FindGroup(settings, groupId).WallpaperKeys,
    };
    var members = keys.ToHashSet(KeyComparer);
    return groupId == UngroupedGroupId ? key => !members.Contains(key) : members.Contains;
  }

  // A missing file can hide an intentionally unchecked member of a named
  // group. A check in the remaining rows must not silently opt that file in.
  internal static bool CoversDeclaredGroup(AppSettings settings, string groupId, IReadOnlySet<string> selected)
  {
    if (groupId is AllGroupId or UngroupedGroupId) return true;
    var declared = groupId == FavoritesGroupId ? settings.FavoriteWallpaperKeys :
      settings.LibraryGroups.FirstOrDefault(g => g.Id == groupId)?.WallpaperKeys;
    if (declared is null) return false;
    var excluded = settings.ExcludedWallpaperKeys.ToHashSet(KeyComparer);
    return declared.All(key => selected.Contains(key) || excluded.Contains(key));
  }

  public static WallpaperLibraryGroup CreateGroup(AppSettings settings, string name)
  {
    Normalize(settings);
    name = ValidateName(name);
    EnsureUniqueName(settings, name, null);
    CheckLimit(settings.LibraryGroups.Count + 1, MaximumGroups);
    var group = new WallpaperLibraryGroup { Id = Guid.NewGuid().ToString("N"), Name = name };
    settings.LibraryGroups.Add(group);
    settings.LibraryGroupOrder.Add(group.Id);
    return group;
  }

  public static void RenameGroup(AppSettings settings, string groupId, string name)
  {
    Normalize(settings);
    name = ValidateName(name);
    EnsureUniqueName(settings, name, groupId);
    if (IsBuiltInGroup(groupId)) settings.BuiltInGroupNames[groupId] = name;
    else
    {
      var group = FindGroup(settings, groupId);
      if (settings.WallpaperEngineAutoGroupId is null && group.Name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase))
        settings.WallpaperEngineAutoGroupId = group.Id;
      group.Name = name;
    }
  }

  public static bool DeleteGroup(AppSettings settings, string groupId)
  {
    Normalize(settings);
    EnsureCustomGroup(groupId);
    var changed = settings.LibraryGroups.RemoveAll(group => group.Id == groupId) > 0;
    settings.LibraryGroupOrder.RemoveAll(id => id == groupId);
    return changed;
  }

  public static bool AddToGroup(AppSettings settings, string groupId, WallpaperItem item) =>
    AddToGroup(settings, groupId, new[] { item });

  public static bool AddToGroup(AppSettings settings, string groupId, IEnumerable<WallpaperItem> items)
  {
    Normalize(settings);
    var batch = PrepareItems(items);
    if (groupId == FavoritesGroupId)
    {
      var saved = new HashSet<string>(settings.FavoriteWallpaperKeys, KeyComparer);
      var additions = batch.Select(KeyFor).Where(saved.Add).ToList();
      CheckLimit(saved.Count, MaximumItems);
      settings.FavoriteWallpaperKeys.AddRange(additions);
      return additions.Count > 0;
    }
    var group = FindGroup(settings, groupId);
    var known = new HashSet<string>(group.WallpaperKeys, KeyComparer);
    var newKeys = batch.Select(KeyFor).Where(known.Add).ToList();
    var finalCount = known.Count;
    CheckLimit(finalCount, MaximumItems);
    CheckLimit(settings.LibraryGroups.Sum(candidate => candidate.WallpaperKeys.Count) +
      finalCount - group.WallpaperKeys.Count, 100000);
    var changed = RestoreToLibrary(settings, batch);
    group.WallpaperKeys.AddRange(newKeys);
    return changed || newKeys.Count > 0;
  }

  public static bool RemoveFromGroup(AppSettings settings, string groupId, WallpaperItem item) =>
    RemoveFromGroup(settings, groupId, new[] { item });

  public static bool RemoveFromGroup(AppSettings settings, string groupId, IEnumerable<WallpaperItem> items)
  {
    Normalize(settings);
    var keys = new HashSet<string>(PrepareItems(items).Select(KeyFor), KeyComparer);
    var members = groupId == FavoritesGroupId ? settings.FavoriteWallpaperKeys : FindGroup(settings, groupId).WallpaperKeys;
    return members.RemoveAll(keys.Contains) > 0;
  }

  public static bool RemoveFromLibrary(AppSettings settings, WallpaperItem item) =>
    RemoveFromLibrary(settings, new[] { item });

  public static bool RemoveFromLibrary(AppSettings settings, IEnumerable<WallpaperItem> items)
  {
    Normalize(settings);
    var keys = new HashSet<string>(PrepareItems(items).Select(KeyFor), KeyComparer);
    CheckLimit(settings.ExcludedWallpaperKeys.Union(keys, KeyComparer).Count(), MaximumItems);
    var changed = false;
    foreach (var key in keys)
    {
      if (settings.ExcludedWallpaperKeys.Contains(key, KeyComparer)) continue;
      settings.ExcludedWallpaperKeys.Add(key);
      changed = true;
    }
    changed |= settings.LocalWallpaperPaths.RemoveAll(path => keys.Contains(path)) > 0;
    foreach (var key in keys) changed |= settings.LocalWallpaperNames.Remove(key);
    changed |= settings.WallpaperEngineImports.RemoveAll(reference =>
      TryKeyForReference(reference, out var key) && keys.Contains(key)) > 0;
    foreach (var group in settings.LibraryGroups)
      changed |= group.WallpaperKeys.RemoveAll(keys.Contains) > 0;
    return changed;
  }

  public static bool RestoreToLibrary(AppSettings settings, WallpaperItem item) =>
    RestoreToLibrary(settings, new[] { item });

  public static bool RestoreToLibrary(AppSettings settings, IEnumerable<WallpaperItem> items)
  {
    Normalize(settings);
    var batch = PrepareItems(items);
    var localKeys = new HashSet<string>(settings.LocalWallpaperPaths, KeyComparer);
    CheckLimit(localKeys.Count + batch.Count(item => item.Source != WallpaperSource.WallpaperEngine &&
      !localKeys.Contains(KeyFor(item))), MaximumItems);
    var importedKeys = new Dictionary<string, WallpaperEngineReference>(KeyComparer);
    foreach (var imported in settings.WallpaperEngineImports)
      if (TryKeyForReference(imported, out var path)) importedKeys.TryAdd(path, imported);
    var additionalImports = batch.Count(item => item.Source == WallpaperSource.WallpaperEngine &&
      !importedKeys.ContainsKey(KeyFor(item)));
    CheckLimit(settings.WallpaperEngineImports.Count + additionalImports, MaximumItems);
    var restored = batch.Select(KeyFor).ToHashSet(KeyComparer);
    var changed = settings.ExcludedWallpaperKeys.RemoveAll(restored.Contains) > 0;
    foreach (var item in batch)
    {
      var key = KeyFor(item);
      if (item.Source == WallpaperSource.WallpaperEngine)
      {
        var reference = item.WallpaperEngineReference!;
        if (importedKeys.TryGetValue(key, out var existing))
        {
          if (reference.ProjectType is { } type && existing.ProjectType != type)
          { existing.ProjectType = type; changed = true; }
          if (WorkshopMediaFiles.HasVideo(reference) && existing.RenderedVideoSha256 != reference.RenderedVideoSha256)
          {
            existing.RenderedVideoPath = reference.RenderedVideoPath;
            existing.RenderedVideoSha256 = reference.RenderedVideoSha256;
            changed = true;
          }
          if (RenderedSceneFiles.HasReference(reference))
          {
            existing.RenderedImagePath = reference.RenderedImagePath;
            existing.RenderedImageSha256 = reference.RenderedImageSha256;
            existing.RenderedWidth = reference.RenderedWidth;
            existing.RenderedHeight = reference.RenderedHeight;
            changed = true;
          }
          continue;
        }
        settings.WallpaperEngineImports.Add(new WallpaperEngineReference
        {
          WorkshopId = reference.WorkshopId, WorkshopRoot = reference.WorkshopRoot,
          RelativePath = reference.RelativePath, Name = reference.Name, ProjectType = reference.ProjectType,
          RenderedImagePath = reference.RenderedImagePath, RenderedImageSha256 = reference.RenderedImageSha256,
          RenderedWidth = reference.RenderedWidth, RenderedHeight = reference.RenderedHeight,
          RenderedVideoPath = reference.RenderedVideoPath, RenderedVideoSha256 = reference.RenderedVideoSha256,
          ExtensionData = reference.ExtensionData is null ? null : new(reference.ExtensionData),
        });
        changed = true;
      }
      else if (!localKeys.Contains(key))
      {
        settings.LocalWallpaperPaths.Add(key);
        changed = true;
      }
    }
    return changed;
  }

  // Missing/offline paths stay in settings and return when available again.
  public static IReadOnlyList<WallpaperItem> ResolveLocalReferences(AppSettings settings, string? search = null)
  {
    Normalize(settings);
    var items = new List<WallpaperItem>();
    var query = search?.Trim();
    foreach (var path in settings.LocalWallpaperPaths)
    {
      if (!WallpaperCatalog.IsSupported(path)) continue;
      var name = settings.LocalWallpaperNames.GetValueOrDefault(path, Path.GetFileNameWithoutExtension(path));
      if (!string.IsNullOrWhiteSpace(query) &&
          !name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
          !path.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
      try
      {
        SettingsStore.EnsureNoReparsePoints(path);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.System)) != 0) continue;
        items.Add(new WallpaperItem(info.FullName, name, info.Extension.ToUpperInvariant(),
          WallpaperCatalog.GetKind(path), info.Length, info.LastWriteTime));
      }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
    return items;
  }

  private static WallpaperItem[] PrepareItems(IEnumerable<WallpaperItem> items)
  {
    ArgumentNullException.ThrowIfNull(items);
    var batch = items.Take(MaximumItems + 1).ToArray();
    CheckLimit(batch.Length, MaximumItems);
    foreach (var item in batch)
    {
      var key = KeyFor(item);
      if (item.Source == WallpaperSource.WallpaperEngine &&
          (!TryKeyForReference(item.WallpaperEngineReference, out var referenceKey) ||
           !KeyComparer.Equals(key, referenceKey)))
        throw new ArgumentException("Wallpaper Engine 壁纸引用与文件不匹配。");
    }
    return batch.DistinctBy(KeyFor, KeyComparer).ToArray();
  }

  private static bool NormalizePaths(List<string> values)
  {
    var normalized = values.Select(NormalizePath).Distinct(KeyComparer).ToList();
    if (values.SequenceEqual(normalized, StringComparer.Ordinal)) return false;
    values.Clear();
    values.AddRange(normalized);
    return true;
  }

  private static string NormalizePath(string path)
  {
    if (!TryNormalizePath(path, out var normalized))
      throw new ArgumentException("壁纸引用必须是有效的绝对文件路径。");
    return normalized;
  }

  private static bool TryNormalizePath(string? path, out string normalized)
  {
    normalized = string.Empty;
    try
    {
      if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl) ||
          path.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*' }) >= 0 ||
          !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
          path.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
      var full = Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
      if (full.Length > 4096 || full.EndsWith(Path.DirectorySeparatorChar) || full[2..].Contains(':') ||
          full.Split(Path.DirectorySeparatorChar).Any(part => part.Length > 0 && (part.EndsWith(' ') || part.EndsWith('.'))))
        return false;
      normalized = full;
      return true;
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    { return false; }
  }

  internal static bool TryKeyForReference(WallpaperEngineReference? reference, out string key)
  {
    key = string.Empty;
    if (reference is null || string.IsNullOrWhiteSpace(reference.WorkshopRoot) ||
        string.IsNullOrWhiteSpace(reference.WorkshopId) || reference.WorkshopId.Length > 20 ||
        !reference.WorkshopId.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(reference.RelativePath) ||
        !Path.IsPathFullyQualified(reference.WorkshopRoot) || Path.IsPathRooted(reference.RelativePath)) return false;
    try
    {
      var project = Path.GetFullPath(Path.Combine(reference.WorkshopRoot, reference.WorkshopId));
      if (!TryNormalizePath(Path.Combine(project, reference.RelativePath), out key)) return false;
      var prefix = project.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
      key = string.Empty;
      return false;
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    { return false; }
  }

  private static WallpaperLibraryGroup FindGroup(AppSettings settings, string groupId)
  {
    EnsureCustomGroup(groupId);
    return settings.LibraryGroups.FirstOrDefault(group => group.Id == groupId)
      ?? throw new ArgumentException("所选分组已不存在，请重新选择分组。");
  }

  private static void EnsureCustomGroup(string groupId)
  {
    if (!ValidGroupId(groupId)) throw new ArgumentException("此项是系统视图，不能作为自定义分组修改。");
  }

  private static bool ValidGroupId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 80 &&
    id is not AllGroupId and not UngroupedGroupId &&
    id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

  private static string ValidateName(string? name)
  {
    name = name?.Trim();
    if (string.IsNullOrEmpty(name) || name.Length > MaximumGroupNameLength || name.Any(char.IsControl))
      throw new ArgumentException($"分组名称须为 1–{MaximumGroupNameLength} 个字符，不能包含换行或控制字符。");
    return name;
  }

  private static void EnsureUniqueName(AppSettings settings, string name, string? exceptId)
  {
    if (settings.LibraryGroups.Any(group => group.Id != exceptId &&
        group.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
        BuiltInGroupIds.Any(id => id != exceptId &&
          DisplayNameCore(settings, id).Equals(name, StringComparison.OrdinalIgnoreCase)))
      throw new ArgumentException("已有同名分组，请使用其他名称。");
  }

  private static string DisplayNameCore(AppSettings settings, string groupId) => groupId switch
  {
    AllGroupId => settings.BuiltInGroupNames.GetValueOrDefault(AllGroupId, "全部壁纸"),
    FavoritesGroupId => settings.BuiltInGroupNames.GetValueOrDefault(FavoritesGroupId, "收藏"),
    UngroupedGroupId => settings.BuiltInGroupNames.GetValueOrDefault(UngroupedGroupId, "未分组"),
    _ => FindGroup(settings, groupId).Name,
  };

  private static bool NormalizeGroupPresentation(AppSettings settings)
  {
    var changed = false;
    var names = new HashSet<string>(settings.LibraryGroups.Select(group => group.Name), StringComparer.OrdinalIgnoreCase);
    foreach (var entry in settings.BuiltInGroupNames.ToArray())
    {
      if (!IsBuiltInGroup(entry.Key)) throw new InvalidDataException("系统分组名称包含未知标识。");
      var name = ValidateName(entry.Value);
      if (!names.Add(name)) throw new InvalidDataException("壁纸分组名称重复。");
      if (entry.Value != name) { settings.BuiltInGroupNames[entry.Key] = name; changed = true; }
    }
    // Preserve user labels during upgrades. Only disambiguate an implicit
    // system name when it collides with a name the user already chose.
    foreach (var id in BuiltInGroupIds)
    {
      if (settings.BuiltInGroupNames.ContainsKey(id)) continue;
      var name = DisplayNameCore(settings, id);
      if (names.Add(name)) continue;
      var suffix = 1;
      string unique;
      do { unique = $"{name}（系统 {suffix++}）"; } while (!names.Add(unique));
      settings.BuiltInGroupNames[id] = unique;
      changed = true;
    }
    var available = BuiltInGroupIds
      .Concat(settings.LibraryGroups.Select(group => group.Id)).ToArray();
    var validIds = new HashSet<string>(available, StringComparer.Ordinal);
    if (settings.LibraryGroupOrder.Any(id => id is null || id.Length > 80))
      throw new InvalidDataException("分组排序包含无效标识。");
    var order = settings.LibraryGroupOrder.Where(validIds.Contains).Distinct(StringComparer.Ordinal)
      .Concat(available).Distinct(StringComparer.Ordinal).ToList();
    if (!settings.LibraryGroupOrder.Contains(FavoritesGroupId))
    {
      order.Remove(FavoritesGroupId);
      order.Insert(order.IndexOf(AllGroupId) + 1, FavoritesGroupId);
    }
    if (!settings.LibraryGroupOrder.SequenceEqual(order, StringComparer.Ordinal))
    {
      settings.LibraryGroupOrder = order;
      changed = true;
    }
    return changed;
  }

  private static void CheckLimit(int count, int maximum)
  {
    if (count > maximum) throw new InvalidDataException("壁纸库设置超过支持的数量限制，原文件未修改。");
  }
}
