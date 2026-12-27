using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodexDreamSkin.Manager;

// This is a transfer format, not a serialization of AppSettings or a backup.
// A file can refer only to numeric slots in Items. Neither incoming paths nor
// group IDs can become file names, source roots, launch options or commands.
internal static partial class WallpaperMigration
{
  internal sealed record Package(string Format, int Version, int Omitted, Item[] Items, Group[] Groups, Display Statusbar);
  internal sealed record Item(Identity Identity, WallpaperPresentation? Parameters);
  internal sealed record Identity(string? WorkshopId, long Size, string? Sha256);
  internal sealed record Group(string Role, string Name, int[] Members, Playlist? Playback);
  internal sealed record Playlist(PlaylistMode Mode, int Interval, int[]? Members, Duration[] Durations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LoopInterval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ShuffleInterval = null);
  internal sealed record Duration(int Slot, int Seconds);

  // Keep activation, legacy switches, session data and network policy local.
  internal sealed record Display(bool Transparent, bool FirstToken, bool FirstText, bool Total, bool Cache, Style Session, Style Context)
  {
    internal static Display From(CodexStatusbarPreferences options) =>
      new(options.TransparentBackground, options.FirstToken, options.FirstText, options.Total, options.Cache,
        Style.From(options.Appearance.Session), Style.From(options.Appearance.Context));
    internal CodexStatusbarPreferences Apply(CodexStatusbarPreferences options) => options with
    {
      TransparentBackground = Transparent, FirstToken = FirstToken, FirstText = FirstText, Total = Total, Cache = Cache,
      Appearance = new StatusbarAppearance { Session = Session.ToStyle(), Context = Context.ToStyle() }
    };
  }

  internal sealed record Style(string Icon, string? IconColor, string? TextColor, string? DetailTextColor, string? DetailAccentColor)
  {
    internal static Style From(StatusbarMetricStyle style) =>
      new(style.Icon, style.IconColor, style.TextColor, style.DetailTextColor, style.DetailAccentColor);
    internal StatusbarMetricStyle ToStyle() => new()
      { Icon = Icon, IconColor = IconColor, TextColor = TextColor, DetailTextColor = DetailTextColor, DetailAccentColor = DetailAccentColor };
  }

  private const int MaxItems = WallpaperLibraryState.MaximumItems, MaxGroups = WallpaperLibraryState.MaximumGroups + 3;
  private const int MaxBytes = 8 * 1024 * 1024, MaxDepth = 12;
  private const string Format = "codex-dream-skin.transfer", Custom = "custom", Engine = "workshop";
  private static readonly JsonSerializerOptions Options = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = MaxDepth,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers =
    {
      info =>
      {
        foreach (var field in info.Properties)
        {
          // Fail closed if a future presentation gains a source path, handle
          // or other non-numeric payload. It needs a new transfer schema.
          if (info.Type == typeof(WallpaperPresentation) && !field.PropertyType.IsEnum &&
              field.PropertyType != typeof(bool) && field.PropertyType != typeof(int) && field.PropertyType != typeof(double))
            throw Invalid();
          // Older transfers omit crop and have only the group interval.
          field.IsRequired = !WallpaperPresentationStorage.IsOptionalCropField(info.Type, field.Name) &&
            !(info.Type == typeof(Playlist) && (field.Name is "loopInterval" or "shuffleInterval"));
        }
      }
    }}
  };

  internal static byte[] Encode(Package file)
  {
    file = ValidateAndNormalize(file);
    var bytes = JsonSerializer.SerializeToUtf8Bytes(file, Options);
    if (bytes.Length > MaxBytes) throw new InvalidDataException("迁移文件超出 8 MiB 上限。");
    return bytes;
  }

  internal static Package Parse(byte[] bytes)
  {
    if (bytes.Length is 0 or > MaxBytes) throw Invalid();
    try
    {
      // Reject duplicate keys (including escaped aliases), excessive fan-out
      // and long tokens before allocating arrays or constructing the model.
      var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxDepth });
      var objects = new Stack<HashSet<string>>();
      var counts = new int[MaxDepth + 1];
      var total = 0;
      while (reader.Read())
      {
        if (++total > 1_600_000 || reader.ValueSpan.Length > 512 ||
            reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray) && ++counts[reader.CurrentDepth] > MaxItems)
          throw Invalid();
        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
        {
          counts[reader.CurrentDepth + 1] = 0;
          if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
        }
        else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
        else if (reader.TokenType == JsonTokenType.PropertyName && !objects.Peek().Add(reader.GetString()!)) throw Invalid();
      }
      var value = JsonSerializer.Deserialize<Package>(bytes, Options) ?? throw Invalid();
      return ValidateAndNormalize(value);
    }
    catch (Exception error) when (error is JsonException or ArgumentException or FormatException or OverflowException)
    { throw Invalid(); }
  }

  private static InvalidDataException Invalid() => new("配置文件不完整、格式不受支持或内容超出允许范围。");

  private static Package ValidateAndNormalize(Package file)
  {
    if (file.Format != Format || file.Version != 1 || file.Omitted is < 0 or > 250_000 ||
        file.Items is not { Length: <= MaxItems } || file.Groups is not { Length: >= 3 and <= MaxGroups } ||
        file.Statusbar is not { Session: { } session, Context: { } context } ||
        Style.From(session.ToStyle()) != session || Style.From(context.ToStyle()) != context) throw Invalid();
    var unique = new HashSet<Identity>();
    foreach (var item in file.Items)
    {
      if (item?.Identity is not { } id || !unique.Add(id)) throw Invalid();
      if (id.WorkshopId is not null)
      {
        if (!ValidWorkshop(id.WorkshopId) || id.Sha256 is not null || id.Size != 0) throw Invalid();
      }
      else if (id.Size <= 0 || id.Sha256 is not { Length: 64 } digest ||
        !digest.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterLower(c))) throw Invalid();
      item.Parameters?.Validate();
    }
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var roles = new HashSet<string>(StringComparer.Ordinal);
    int memberships = 0, favorites = 0, playlistSlots = 0;
    foreach (var group in file.Groups)
    {
      if (group is null || !ValidName(group.Name) || !names.Add(group.Name) ||
          group.Role != Custom && ((!WallpaperLibraryState.IsBuiltInGroup(group.Role) && group.Role != Engine) || !roles.Add(group.Role)))
        throw Invalid();
      if (group.Role == WallpaperLibraryState.FavoritesGroupId) Slots(group.Members, ref favorites);
      else Slots(group.Members, ref memberships);
      if (group.Role is WallpaperLibraryState.AllGroupId or WallpaperLibraryState.UngroupedGroupId && group.Members.Length != 0)
        throw Invalid();
      if (group.Playback is not { } playlist) continue;
      if (!Enum.IsDefined(playlist.Mode) || playlist.Durations is not { Length: <= MaxItems } ||
          !WallpaperGroupPlaylist.ValidIntervals(playlist.Interval, playlist.LoopInterval, playlist.ShuffleInterval))
        throw Invalid();
      if (playlist.Members is not null) Slots(playlist.Members, ref playlistSlots);
      if (playlist.Durations.Any(d => d is null || !InRange(d.Seconds))) throw Invalid();
      Slots(playlist.Durations.Select(d => d.Slot).ToArray(), ref playlistSlots);
    }
    if (roles.Count(WallpaperLibraryState.IsBuiltInGroup) != 3) throw Invalid();

    // Validate even unused overrides before collapsing A14/A15 transfers.
    // Keep the caller's snapshot intact for comparison and stale-preview checks.
    if (!file.Groups.Any(g => g.Playback?.LoopInterval is not null || g.Playback?.ShuffleInterval is not null)) return file;
    return file with { Groups = file.Groups.Select(group => group.Playback is not { } p ? group :
      group with { Playback = p with {
        Interval = WallpaperGroupPlaylist.ResolveInterval(p.Mode, p.Interval, p.LoopInterval, p.ShuffleInterval),
        LoopInterval = null, ShuffleInterval = null
      } }).ToArray() };

    void Slots(int[] slots, ref int count)
    {
      if (slots is not { Length: <= MaxItems } || (count += slots.Length) > 100_000 ||
          slots.Any(slot => slot < 0 || slot >= file.Items.Length) || slots.Distinct().Count() != slots.Length)
        throw Invalid();
    }
    static bool InRange(int seconds) => seconds is >= WallpaperGroupPlaylist.MinimumSeconds and <= WallpaperGroupPlaylist.MaximumSeconds;
  }

  private static bool ValidWorkshop(string? id) => id is { Length: >= 1 and <= 20 } &&
    id[0] != '0' && id.All(char.IsAsciiDigit) && ulong.TryParse(id, out _);
  private static bool ValidName(string? name) =>
    name is { Length: > 0 and <= WallpaperLibraryState.MaximumGroupNameLength } && name.Trim() == name &&
    !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '\u202A' or '\u202B' or '\u202D' or '\u202E') &&
    !new[] { "sk-", "ghp_", "github_pat_", "Bearer " }.Any(part =>
      name.StartsWith(part, StringComparison.OrdinalIgnoreCase) ||
      name.Contains(part, StringComparison.OrdinalIgnoreCase) && name.Length >= 20);

  internal const string Suffix = ".dreamskin.json";
  internal static string LocalPath(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || !Path.IsPathFullyQualified(path) ||
        !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':') || path.Any(char.IsControl)) throw Invalid();
    var full = Path.GetFullPath(path);
    SettingsStore.EnsureNoReparsePoints(full);
    return full;
  }

  internal static Package Read(string path)
  {
    path = LocalPath(path);
    if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw Invalid();
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is <= 0 or > MaxBytes) throw Invalid();
    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
    return Parse(bytes);
  }

  internal static void Write(string path, Package package, CancellationToken token)
  {
    path = LocalPath(path);
    if (!path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请使用 .dreamskin.json 文件名。");
    if (File.Exists(path)) throw new InvalidDataException("已有同名文件，请更换文件名。");
    var bytes = Encode(package);
    var temporary = LocalPath(Path.Combine(Path.GetDirectoryName(path)!, $".migration-{Guid.NewGuid():N}.tmp"));
    var created = false;
    try
    {
      using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      { created = true; stream.Write(bytes); stream.Flush(flushToDisk: true); }
      token.ThrowIfCancellationRequested();
      File.Move(LocalPath(temporary), LocalPath(path));
      created = false;
    }
    finally { if (created) File.Delete(LocalPath(temporary)); }
  }
}
