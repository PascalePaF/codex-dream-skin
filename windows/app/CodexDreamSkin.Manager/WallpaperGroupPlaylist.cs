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
internal sealed class PlaylistOrder(PlaylistMode mode, string? startKey, Random random, string? previous = null)
{
  private readonly Queue<string> _remaining = new();
  private string? _last = previous;
  private bool _started;

  internal string[] RemainingKeys => _remaining.ToArray();

  // Both slots must already be in this traversal. Never draw a shuffle
  // or cross a lap boundary to obtain an availability probe.
  internal string[]? PeekQueuedPair() => _remaining.Count >= 2 ? _remaining.Take(2).ToArray() : null;

  // Observe only decisions already made by Next. Drawing a new shuffled
  // lap here would also change manual Apply and update handoff behaviour.
  internal string? PeekNext(IReadOnlyList<string> keys)
  {
    if (!_started || keys.Count < 2 || mode == PlaylistMode.RepeatOne) return null;
    if (_remaining.TryPeek(out var head))
    {
      if (keys.Contains(head, StringComparer.OrdinalIgnoreCase)) return head;
      // A disappearance during a lap is the only case that needs a set.
      var eligible = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
      foreach (var key in _remaining)
        if (eligible.Contains(key)) return key;
    }
    if (mode == PlaylistMode.Loop) return keys[0];
    // Only a two-item shuffle has a known first pick before the next draw.
    if (mode == PlaylistMode.Shuffle && keys.Count == 2)
    {
      if (StringComparer.OrdinalIgnoreCase.Equals(keys[0], _last)) return keys[1];
      if (StringComparer.OrdinalIgnoreCase.Equals(keys[1], _last)) return keys[0];
    }
    return null;
  }

  internal void Resume(string current, IEnumerable<string> remaining)
  {
    _remaining.Clear();
    _started = true;
    _last = current;
    foreach (var key in remaining) _remaining.Enqueue(key);
  }

  public string? Next(IReadOnlyList<string> keys) => TakeNext(keys, null, _last);

  internal string? NextAfterFailure(IReadOnlyList<string> keys, IReadOnlySet<string> failed, string? visible) =>
    TakeNext(keys, failed, visible);

  private string? TakeNext(IReadOnlyList<string> keys, IReadOnlySet<string>? failed, string? visible)
  {
    if (keys.Count == 0) return null;
    var eligible = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    bool Available(string key) => failed is null ||
      (!failed.Contains(key) && !StringComparer.OrdinalIgnoreCase.Equals(key, visible));
    if (failed != null && (mode == PlaylistMode.RepeatOne || !keys.Any(Available))) return null;
    // A restored queue already has its own cursor. Never seek again after
    // a lap, a deferred switch or an update handoff.
    var first = !_started;
    if (first && startKey is not null && !eligible.Contains(startKey)) return null;
    if (mode == PlaylistMode.RepeatOne)
    {
      if (first) { _last = startKey ?? keys[0]; _started = true; }
      return _last is not null && eligible.Contains(_last) ? _last : null;
    }
    // The first candidate in a new shuffle can fail before the previous
    // wallpaper leaves the screen. Move that visible item behind the next
    // working choice instead of counting it as another successful switch.
    if (failed != null && mode == PlaylistMode.Shuffle && _remaining.TryPeek(out var head) &&
        StringComparer.OrdinalIgnoreCase.Equals(head, visible) && _remaining.Count > 1)
      _remaining.Enqueue(_remaining.Dequeue());
    while (_remaining.TryDequeue(out var next))
      if (eligible.Contains(next) && Available(next)) return _last = next;
    if (_started && mode == PlaylistMode.Sequential) return null;
    _started = true;
    var start = first ? startKey : null;
    if (mode == PlaylistMode.Shuffle)
    {
      var ordered = keys.ToArray();
      random.Shuffle(ordered);
      if (start is not null)
      {
        var index = Array.FindIndex(ordered, key => StringComparer.OrdinalIgnoreCase.Equals(key, start));
        (ordered[0], ordered[index]) = (ordered[index], ordered[0]);
      }
      else if (failed != null)
      {
        // Restrict only the first switch. The rest of this new lap must
        // include a previously failed video so it can recover normally.
        var index = Array.FindIndex(ordered, Available);
        (ordered[0], ordered[index]) = (ordered[index], ordered[0]);
      }
      else if (ordered.Length > 1 && StringComparer.OrdinalIgnoreCase.Equals(ordered[0], _last))
      {
        var index = random.Next(1, ordered.Length);
        (ordered[0], ordered[index]) = (ordered[index], ordered[0]);
      }
      foreach (var key in ordered) _remaining.Enqueue(key);
    }
    else
    {
      // Sequential ends at the last checked member. Loop picks up at the
      // beginning on the next traversal, without repeating the selected tail.
      var index = 0;
      if (start is not null)
        while (!StringComparer.OrdinalIgnoreCase.Equals(keys[index], start)) index++;
      if (failed != null)
        while (index < keys.Count && !Available(keys[index])) index++;
      for (; index < keys.Count; index++) _remaining.Enqueue(keys[index]);
    }
    return _last = _remaining.Dequeue();
  }
}
