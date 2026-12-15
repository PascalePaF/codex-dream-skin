using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodexDreamSkin.Manager;

// This file holds editing intent only. Wallpaper playback reads committed profiles.
internal sealed class EditorMemory
{
  public const string FileName = "wallpaper-editor.json";
  public const int MaxPresets = 100;
  public Dictionary<string, WallpaperPresentation> Drafts { get; } = new(StringComparer.OrdinalIgnoreCase);
  public Dictionary<string, WallpaperPresentation> Presets { get; } = new(StringComparer.OrdinalIgnoreCase);
  public WallpaperPresentation? CustomDefault { get; set; }
  public string PreviewGroupId { get; set; } = "";
  public Dictionary<string, WallpaperGroupPlaylist> PlaylistTimings { get; } = new(StringComparer.Ordinal);

  // Keep each snapshot independent of mutable playlist rows. Never serialize
  // references to active media, the queue, member checkboxes or window handles.
  // A15 requires both legacy properties on disk, including when null. Preserve
  // that envelope for rollback while storing a single interval from now on.
  internal sealed record Timing(PlaylistMode Mode, int Seconds, int? Loop = null, int? Shuffle = null);
  internal sealed record Snapshot(int SchemaVersion, WallpaperPresentation? CustomDefault,
    Dictionary<string, WallpaperPresentation> Drafts, Dictionary<string, WallpaperPresentation> Presets,
    string PreviewGroupId, Dictionary<string, Timing> PlaylistTimings);
  internal Snapshot Capture() => new(1, CustomDefault, new(Drafts), new(Presets), PreviewGroupId,
    PlaylistTimings.ToDictionary(kv => kv.Key, kv => new Timing(kv.Value.Mode, kv.Value.EffectiveIntervalSeconds), StringComparer.Ordinal));

  private static readonly JsonSerializerOptions Options = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers =
      { info => { foreach (var field in info.Properties) field.IsRequired = true; } } }
  };

  internal static bool ValidName(string? name) =>
    name is { Length: >= 1 and <= 32 } && name == name.Trim() && !name.Any(char.IsControl);
  private static bool ValidGroup(string? id) =>
    id is { Length: >= 1 and <= 128 } && !id.Any(char.IsControl) && !string.IsNullOrWhiteSpace(id);
  private static InvalidDataException Invalid() => new("壁纸草稿和预设文件无效，已保留原文件。");

  internal static EditorMemory Load(byte[]? bytes)
  {
    var memory = new EditorMemory();
    if (bytes is null) return memory;
    try
    {
      // Deserialization alone silently takes the last of two identical keys.
      var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 8 });
      var stack = new Stack<HashSet<string>>();
      while (reader.Read())
      {
        if (reader.TokenType == JsonTokenType.StartObject) stack.Push(new(StringComparer.Ordinal));
        else if (reader.TokenType == JsonTokenType.EndObject) stack.Pop();
        else if (reader.TokenType == JsonTokenType.PropertyName && !stack.Peek().Add(reader.GetString()!)) throw Invalid();
      }
      var state = JsonSerializer.Deserialize<Snapshot>(bytes, Options) ?? throw Invalid();
      if (state.SchemaVersion != 1 || state.Drafts is not { Count: <= WallpaperLibraryState.MaximumItems } ||
          state.Presets is not { Count: <= MaxPresets } || state.PlaylistTimings is null ||
          state.PlaylistTimings.Count > WallpaperLibraryState.MaximumGroups + 3 ||
          (state.PreviewGroupId != "" && !ValidGroup(state.PreviewGroupId))) throw Invalid();
      state.CustomDefault?.Validate();
      memory.CustomDefault = state.CustomDefault;
      memory.PreviewGroupId = state.PreviewGroupId;
      foreach (var (key, value) in state.Drafts)
      {
        if (value is null || !memory.Drafts.TryAdd(WallpaperPresentationProfiles.NormalizeKey(key), value)) throw Invalid();
        value.Validate();
      }
      foreach (var (name, value) in state.Presets)
      {
        if (value is null || !ValidName(name) || !memory.Presets.TryAdd(name, value)) throw Invalid();
        value.Validate();
      }
      foreach (var (id, value) in state.PlaylistTimings)
      {
        if (!ValidGroup(id) || value is null || !Enum.IsDefined(value.Mode) ||
            !WallpaperGroupPlaylist.ValidIntervals(value.Seconds, value.Loop, value.Shuffle)) throw Invalid();
        memory.PlaylistTimings[id] = new WallpaperGroupPlaylist { Mode = value.Mode,
          IntervalSeconds = WallpaperGroupPlaylist.ResolveInterval(value.Mode, value.Seconds, value.Loop, value.Shuffle) };
      }
      return memory;
    }
    catch (Exception error) when (error is JsonException or ArgumentException or FormatException or OverflowException)
    { throw Invalid(); }
  }

  internal static byte[] Encode(Snapshot snapshot)
  {
    if (snapshot.Drafts.Count > WallpaperLibraryState.MaximumItems || snapshot.Presets.Count > MaxPresets ||
        snapshot.PlaylistTimings.Count > WallpaperLibraryState.MaximumGroups + 3)
      throw new InvalidDataException("壁纸草稿或预设数量超过上限，已保留原文件。");
    return JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
  }
}
