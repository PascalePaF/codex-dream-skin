using System.Globalization;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

internal enum PlaylistMode { Loop, Sequential, Shuffle, RepeatOne }

internal sealed class WallpaperGroupPlaylist
{
  public const int MinimumSeconds = 30;
  public const int MaximumSeconds = 7 * 24 * 60 * 60;
  public int IntervalSeconds { get; set; } = 300;
  // A14/A15 only. Keep the raw values available for the old update handoff
  // digest. Editing, playback and transfers use a single group interval.
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? LoopIntervalSeconds { get; set; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? ShuffleIntervalSeconds { get; set; }
  public PlaylistMode Mode { get; set; }
  // Null includes the whole group when Apply is pressed. A running queue
  // keeps its submitted membership. An empty list selects no wallpapers.
  public List<string>? Members { get; set; }
  public Dictionary<string, int>? Durations { get; set; }

  [JsonIgnore]
  internal int EffectiveIntervalSeconds => ResolveInterval(Mode, IntervalSeconds, LoopIntervalSeconds, ShuffleIntervalSeconds);

  internal static int ResolveInterval(PlaylistMode mode, int interval, int? loop, int? shuffle) => mode switch {
    PlaylistMode.Loop => loop ?? interval,
    PlaylistMode.Shuffle => shuffle ?? interval,
    _ => interval
  };

  internal WallpaperGroupPlaylist UnifiedCopy()
  {
    var copy = Copy();
    copy.IntervalSeconds = EffectiveIntervalSeconds;
    copy.LoopIntervalSeconds = copy.ShuffleIntervalSeconds = null;
    return copy;
  }

  internal static bool ValidIntervals(int interval, int? loop, int? shuffle) =>
    interval is >= MinimumSeconds and <= MaximumSeconds &&
    loop is not (< MinimumSeconds or > MaximumSeconds) &&
    shuffle is not (< MinimumSeconds or > MaximumSeconds);

  internal WallpaperGroupPlaylist Copy() => new() {
    IntervalSeconds = IntervalSeconds, Mode = Mode,
    LoopIntervalSeconds = LoopIntervalSeconds, ShuffleIntervalSeconds = ShuffleIntervalSeconds,
    Members = Members?.ToList(),
    Durations = Durations is null ? null : new(Durations, StringComparer.OrdinalIgnoreCase)
  };

  internal bool HasSameOptions(WallpaperGroupPlaylist other)
  {
    if (Mode != other.Mode || IntervalSeconds != other.IntervalSeconds || LoopIntervalSeconds != other.LoopIntervalSeconds ||
        ShuffleIntervalSeconds != other.ShuffleIntervalSeconds || (Members is null) != (other.Members is null)) return false;
    if (Members is not null && !Members.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Members!)) return false;
    return (Durations?.Count ?? 0) == (other.Durations?.Count ?? 0) &&
      (Durations is null || Durations.All(pair => other.Durations?.GetValueOrDefault(pair.Key) == pair.Value));
  }

  public static string FormatInterval(int seconds)
  {
    if (seconds % 86400 == 0) return $"{seconds / 86400} 天";
    if (seconds % 3600 == 0) return $"{seconds / 3600} 小时";
    if (seconds % 60 == 0) return $"{seconds / 60} 分钟";
    return $"{seconds} 秒";
  }
  public static bool TryParseInterval(string? text, out int seconds)
  {
    seconds = 0;
    var value = text?.Trim() ?? "";
    if (value.Length is 0 or > 32) return false;
    var unitStart = 0;
    while (unitStart < value.Length && (char.IsAsciiDigit(value[unitStart]) || value[unitStart] == '.')) unitStart++;
    if (!decimal.TryParse(value.AsSpan(0, unitStart), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var count) ||
        count <= 0 || count > MaximumSeconds) return false;
    var multiplier = value[unitStart..].Trim().ToLowerInvariant() switch {
      "" or "秒" or "s" => 1, "分" or "分钟" or "m" => 60,
      "时" or "小时" or "h" => 3600, "天" or "d" => 86400, _ => 0
    };
    var total = count * multiplier;
    if (total is < MinimumSeconds or > MaximumSeconds || total != decimal.Truncate(total)) return false;
    seconds = (int)total;
    return true;
  }
}

// Each traversal visits a wallpaper at most once. Items removed from the
// group are skipped, and a new loop takes a fresh list of eligible members.
internal sealed class PlaylistOrder(PlaylistMode mode, string? preferredSingle, Random random)
{
  private readonly Queue<string> _remaining = new();
  private string? _last;
  private bool _started;

  internal string[] RemainingKeys => _remaining.ToArray();
  internal void Resume(string current, IEnumerable<string> remaining)
  {
    _remaining.Clear();
    _started = true;
    _last = current;
    foreach (var key in remaining) _remaining.Enqueue(key);
  }

  public string? Next(IReadOnlyList<string> keys)
  {
    if (keys.Count == 0) return null;
    var eligible = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (mode == PlaylistMode.RepeatOne)
    {
      _last ??= preferredSingle is not null && eligible.Contains(preferredSingle) ? preferredSingle : keys[0];
      return eligible.Contains(_last) ? _last : null;
    }
    while (_remaining.TryDequeue(out var next))
      if (eligible.Contains(next)) return _last = next;
    if (_started && mode == PlaylistMode.Sequential) return null;
    _started = true;
    var ordered = keys.ToArray();
    if (mode == PlaylistMode.Shuffle)
    {
      random.Shuffle(ordered);
      if (ordered.Length > 1 && string.Equals(ordered[0], _last, StringComparison.OrdinalIgnoreCase))
        (ordered[0], ordered[1]) = (ordered[1], ordered[0]);
    }
    foreach (var key in ordered) _remaining.Enqueue(key);
    return _last = _remaining.Dequeue();
  }
}
