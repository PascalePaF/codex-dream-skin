using System.Security.Cryptography;
using static CodexDreamSkin.Manager.WallpaperLibraryState;

namespace CodexDreamSkin.Manager;

internal static partial class WallpaperMigration
{
  private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

  private static async Task<Identity?> IdentifyAsync(WallpaperItem item, HashSet<long>? sizes, CancellationToken token)
  {
    if (item.WallpaperEngineReference is { } reference)
      return ValidWorkshop(reference.WorkshopId) ? new(reference.WorkshopId, 0, null) : null;
    if (item.Source == WallpaperSource.WallpaperEngine) return null;
    try
    {
      // Only paths from the manager's own catalog are eligible. A matching
      // name, timestamp or prefix never establishes identity.
      var path = LocalPath(item.Path);
      var size = new FileInfo(path).Length;
      if (size == 0 || sizes is not null && !sizes.Contains(size)) return null;
      await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
      if (input.Length != size) return null;
      var hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
      return new(null, size, Convert.ToHexString(hash));
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
    { return null; }
  }

  private static string? EngineId(AppSettings settings) =>
    settings.LibraryGroups.FirstOrDefault(g => g.Id == settings.WallpaperEngineAutoGroupId)?.Id ??
    settings.LibraryGroups.FirstOrDefault(g => g.Id == WallpaperEngineGroupId)?.Id ??
    settings.LibraryGroups.FirstOrDefault(g => g.Name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase))?.Id;

  internal static async Task<Package> ExportAsync(AppSettings settings, IReadOnlyDictionary<string, WallpaperPresentation> profiles,
    IReadOnlyList<WallpaperItem> library, CancellationToken token)
  {
    var groups = GetOrderedGroups(settings);
    if (groups.Any(group => !ValidName(group.Name)))
      throw new InvalidDataException("分组名含路径、特殊符号或疑似凭据。请检查名称后再导出。");

    var referenced = new HashSet<string>(profiles.Keys, Paths);
    referenced.UnionWith(settings.FavoriteWallpaperKeys);
    foreach (var group in settings.LibraryGroups) referenced.UnionWith(group.WallpaperKeys);
    foreach (var playlist in settings.GroupPlaylists.Values)
    {
      if (playlist.Members is not null) referenced.UnionWith(playlist.Members);
      if (playlist.Durations is not null) referenced.UnionWith(playlist.Durations.Keys);
    }

    var identities = new Dictionary<Identity, string?>();
    foreach (var item in library)
    {
      token.ThrowIfCancellationRequested();
      var key = KeyFor(item);
      if (!referenced.Contains(key)) continue;
      var id = await IdentifyAsync(item, null, token).ConfigureAwait(false);
      if (id is null) continue;
      if (!identities.TryAdd(id, key) && !Paths.Equals(identities[id], key)) identities[id] = null;
    }
    var items = new List<Item>();
    var slots = new Dictionary<string, int>(Paths);
    foreach (var (identity, key) in identities)
    {
      if (key is null) continue; // Two independent references with identical content are ambiguous.
      if (slots.Count >= MaxItems) throw new InvalidDataException("迁移的壁纸超过 10,000 张上限。");
      slots.Add(key, slots.Count);
      items.Add(new(identity, profiles.GetValueOrDefault(key)));
    }
    int[] Indices(IEnumerable<string> keys) => keys.Where(slots.ContainsKey).Select(key => slots[key]).ToArray();
    Playlist? ExportPlaylist(string id)
    {
      if (!settings.GroupPlaylists.TryGetValue(id, out var current)) return null;
      return new(current.Mode, current.IntervalSeconds, current.Members is null ? null : Indices(current.Members),
        current.Durations?.Where(pair => slots.ContainsKey(pair.Key)).Select(pair => new Duration(slots[pair.Key], pair.Value)).ToArray()
        ?? Array.Empty<Duration>(), current.LoopIntervalSeconds, current.ShuffleIntervalSeconds);
    }
    var engine = EngineId(settings);
    var output = groups.Select(group =>
    {
      var role = group.IsBuiltIn ? group.Id : group.Id == engine ? Engine : Custom;
      var members = group.Id == FavoritesGroupId ? Indices(settings.FavoriteWallpaperKeys) :
        group.IsBuiltIn ? Array.Empty<int>() : Indices(settings.LibraryGroups.Single(entry => entry.Id == group.Id).WallpaperKeys);
      return new Group(role, group.Name, members, ExportPlaylist(group.Id));
    }).ToArray();
    return new(Format, 1, referenced.Count - slots.Count, items.ToArray(), output, Display.From(settings.CodexStatusbar ?? new()));
  }

  internal sealed record Match(string?[] Keys, int Missing, int Ambiguous)
  {
    internal bool SameAs(Match other) => Keys.SequenceEqual(other.Keys, Paths) && Missing == other.Missing && Ambiguous == other.Ambiguous;
  }

  internal static async Task<Match> MatchAsync(Package file, IReadOnlyList<WallpaperItem> library, CancellationToken token)
  {
    var sizes = file.Items.Select(item => item.Identity.Size).Where(size => size != 0).ToHashSet();
    var wanted = file.Items.Select(item => item.Identity).ToHashSet();
    var found = new Dictionary<Identity, string?>();
    foreach (var item in library)
    {
      token.ThrowIfCancellationRequested();
      if (sizes.Count == 0 && item.WallpaperEngineReference is null) continue;
      var identity = await IdentifyAsync(item, sizes, token).ConfigureAwait(false);
      if (identity is null || !wanted.Contains(identity)) continue;
      var key = KeyFor(item);
      if (!found.TryAdd(identity, key) && !Paths.Equals(found[identity], key)) found[identity] = null;
    }
    return new(file.Items.Select(i => found.GetValueOrDefault(i.Identity)).ToArray(),
      file.Items.Length - found.Count, found.Values.Count(key => key is null));
  }

  internal sealed record Plan(AppSettings Settings, Dictionary<string, WallpaperPresentation> Profiles, Match Match,
    int NewGroups, int Joined, int Favorites, int Parameters, int Playlists, bool Reordered, bool Renamed, bool StatusChange,
    bool StatusConflict, int Conflicts, string Details)
  {
    internal bool Changes(bool replaceStyle) => NewGroups + Joined + Favorites + Parameters + Playlists > 0 ||
      Reordered || Renamed || StatusChange || replaceStyle && StatusConflict;
  }

  // The target is a detached copy of the local settings. No local path is
  // reconstructed from transferred text or looked up by a display name.
  internal static Plan Merge(Package file, Match match, AppSettings target, Dictionary<string, WallpaperPresentation> profiles)
  {
    Validate(file);
    var existing = GetOrderedGroups(target);
    var defaults = GetOrderedGroups(new AppSettings());
    var defaultOrder = defaults.Select(g => g.Id);
    var engineId = EngineId(target);
    var pristine = existing.All(g => g.IsBuiltIn || g.Id == engineId) && existing.Take(3).Select(g => g.Id).SequenceEqual(defaultOrder);
    var conflicts = 0;
    var notes = new List<string>();
    void Conflict(string reason) { conflicts++; if (!notes.Contains(reason) && notes.Count < 10) notes.Add(reason); }
    int importedSettings = 0, created = 0, added = 0, favorites = 0, playlists = 0;
    for (var slot = 0; slot < match.Keys.Length; slot++)
    {
      if (match.Keys[slot] is not { } key || file.Items[slot].Parameters is not { } value) continue;
      if (profiles.TryAdd(key, value)) importedSettings++;
      else if (profiles[key] != value) Conflict("已保存的壁纸参数优先");
    }
    if (profiles.Count > WallpaperPresentationProfiles.MaximumProfiles) throw new InvalidDataException("合并后的壁纸参数过多。");

    var renamed = false;
    var names = new HashSet<string>(target.LibraryGroups.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
    var system = file.Groups.Where(g => IsBuiltInGroup(g.Role)).ToArray();
    // Restore renamed built-ins as one set so exchanging two labels is safe.
    if (existing.Where(g => g.IsBuiltIn).All(g => defaults.Any(d => d.Id == g.Id && d.Name == g.Name)) &&
        !system.Any(g => names.Contains(g.Name)))
    {
      foreach (var group in system.Where(g => existing.Single(e => e.Id == g.Role).Name != g.Name))
      { target.BuiltInGroupNames[group.Role] = group.Name; renamed = true; }
    }
    else if (system.Any(g => existing.Single(e => e.Id == g.Role).Name != g.Name)) Conflict("已保留本机系统分组名称");

    var order = new List<string>();
    var reserved = new HashSet<string>(StringComparer.Ordinal);
    var mapped = new List<(Group Source, string Id)>();
    var builtInNames = GetOrderedGroups(target).Where(g => g.IsBuiltIn).Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (var group in file.Groups)
    {
      string id;
      if (IsBuiltInGroup(group.Role)) id = group.Role;
      else
      {
        var found = group.Role == Engine && engineId is not null
          ? target.LibraryGroups.Single(g => g.Id == engineId)
          : target.LibraryGroups.FirstOrDefault(g => g.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
          if (builtInNames.Contains(group.Name)) { Conflict("与系统分组同名，跳过「" + group.Name + "」"); continue; }
          if (target.LibraryGroups.Count >= MaximumGroups) throw new InvalidDataException("合并后分组数量超过上限。");
          found = new WallpaperLibraryGroup { Id = group.Role == Engine ? WallpaperEngineGroupId : Guid.NewGuid().ToString("N"), Name = group.Name };
          target.LibraryGroups.Add(found); target.LibraryGroupOrder.Add(found.Id); created++;
        }
        else if (found.Name != group.Name) Conflict("已保留本机分组名「" + found.Name + "」");
        id = found.Id;
      }
      if (!reserved.Add(id)) { Conflict("已有重叠分组，跳过「" + group.Name + "」"); continue; }
      order.Add(id); mapped.Add((group, id));
    }
    var reordered = false;
    order.AddRange(target.LibraryGroupOrder.Where(id => !reserved.Contains(id)));
    if (!order.SequenceEqual(target.LibraryGroupOrder))
    {
      if (pristine) { target.LibraryGroupOrder = order; reordered = true; }
      else if (!order.Where(reserved.Contains).SequenceEqual(target.LibraryGroupOrder.Where(reserved.Contains)))
        Conflict("已保留本机分组顺序，新分组追加到末尾");
    }

    List<string> Resolve(int[] slots) => slots.Select(i => match.Keys[i]).OfType<string>().ToList();
    foreach (var (group, id) in mapped)
    {
      var destination = id == FavoritesGroupId ? target.FavoriteWallpaperKeys :
        IsBuiltInGroup(id) ? null : target.LibraryGroups.Single(g => g.Id == id).WallpaperKeys;
      if (destination is not null)
      {
        var present = destination.ToHashSet(Paths);
        var extra = Resolve(group.Members).Where(present.Add).ToArray();
        destination.AddRange(extra);
        if (id == FavoritesGroupId) favorites += extra.Length; else added += extra.Length;
      }
      if (group.Playback is not { } playlist) continue;
      var options = new WallpaperGroupPlaylist
      {
        Mode = playlist.Mode, IntervalSeconds = playlist.Interval,
        LoopIntervalSeconds = playlist.LoopInterval, ShuffleIntervalSeconds = playlist.ShuffleInterval,
        Members = playlist.Members is null ? null : Resolve(playlist.Members),
        Durations = playlist.Durations.Where(d => match.Keys[d.Slot] is not null)
          .ToDictionary(d => match.Keys[d.Slot]!, d => d.Seconds, Paths)
      };
      if (target.GroupPlaylists.TryAdd(id, options)) playlists++;
      else if (!target.GroupPlaylists[id].HasSameOptions(options)) Conflict("保留「" + group.Name + "」的播放配置");
    }
    Normalize(target);
    var current = Display.From(target.CodexStatusbar ?? new());
    bool styleChange = current != file.Statusbar;
    bool protect = styleChange && current != Display.From(new());
    if (protect) Conflict("状态栏外观不同，默认保留本机外观");
    return new(target, profiles, match, created, added, favorites, importedSettings, playlists, reordered, renamed,
      styleChange && !protect, protect, conflicts, string.Join(" · ", notes));
  }
}
