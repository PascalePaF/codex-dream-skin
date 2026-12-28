using System.Globalization;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// Numeric values are part of transfers and update handoffs.
// The order in the two pickers is independent of these identifiers.
internal enum PlaylistMode { Loop = 0, Sequential = 1, Shuffle = 2, RepeatOne = 3, ReverseLoop = 4, ReverseOnce = 5 }

internal static class PlaylistTraversal
{
  internal static bool IsReverse(this PlaylistMode mode) => mode is PlaylistMode.ReverseLoop or PlaylistMode.ReverseOnce;
  internal static bool IsOrdered(this PlaylistMode mode) => mode is PlaylistMode.Loop or PlaylistMode.Sequential || mode.IsReverse();
  internal static bool CyclesGroup(this PlaylistMode mode) => mode is PlaylistMode.Loop or PlaylistMode.ReverseLoop or PlaylistMode.Shuffle;

  // A40 rejects the entire local file for any unknown enum value. On disk
  // separate direction from the existing mode without changing values 0–3.
  internal static PlaylistMode ForwardEquivalent(this PlaylistMode mode) => mode switch
  {
    PlaylistMode.ReverseLoop => PlaylistMode.Loop,
    PlaylistMode.ReverseOnce => PlaylistMode.Sequential,
    _ => mode
  };

  internal static PlaylistMode FromStorage(PlaylistMode stored, bool reverse) => (stored, reverse) switch
  {
    (PlaylistMode.Loop, true) => PlaylistMode.ReverseLoop,
    (PlaylistMode.Sequential, true) => PlaylistMode.ReverseOnce,
    (_, false) when !stored.IsReverse() => stored,
    _ => throw new InvalidDataException("分组播放方向无效。")
  };
}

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
  [JsonPropertyName("Mode")]
  public PlaylistMode StoredMode { get; set; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool Reverse { get; set; }
  internal PlaylistMode Mode
  {
    get => PlaylistTraversal.FromStorage(StoredMode, Reverse);
    set { StoredMode = value.ForwardEquivalent(); Reverse = value.IsReverse(); }
  }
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
    if (mode == PlaylistMode.ReverseLoop) return keys[^1];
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

  // Members stay in the submitted library sort. Only a fresh lap or a
  // decoder rollback needs a traversal. Resume already receives the queue
  // in playback order, including when an update interrupted a reverse lap.
  private IEnumerable<string> Traverse(IReadOnlyList<string> keys, string? start)
  {
    var step = mode.IsReverse() ? -1 : 1;
    for (var i = step < 0 ? keys.Count - 1 : 0; i >= 0 && i < keys.Count; i += step)
    {
      if (start is not null && !StringComparer.OrdinalIgnoreCase.Equals(start, keys[i])) continue;
      start = null;
      yield return keys[i];
    }
  }

  internal void ResumeAtSurvivor(string current, IReadOnlyList<string> keys) =>
    Resume(current, mode == PlaylistMode.Shuffle ? Array.Empty<string>() : Traverse(keys, current).Skip(1));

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
    if (_started && !mode.CyclesGroup()) return null;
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
      // Keep later slots even when the same video failed in the previous
      // lap. Exclusions only apply to the first successful switch.
      foreach (var key in Traverse(keys, start))
        if (_remaining.Count > 0 || Available(key)) _remaining.Enqueue(key);
    }
    if (!_remaining.TryDequeue(out var candidate)) return null;
    return _last = candidate;
  }
}
