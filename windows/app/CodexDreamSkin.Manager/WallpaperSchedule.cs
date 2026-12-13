using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// Entries store only a digest or an existing group id. They can never supply a
// path to the player. Single-item settings are an explicit, independent snapshot.
internal sealed class WallpaperSchedule
{
  internal const int Limit = 64;
  public int Schema { get; set; } = 1;
  public bool Enabled { get; set; }
  public List<WallpaperScheduleEntry> Entries { get; set; } = new();
  [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }

  internal void Validate()
  {
    if (Schema != 1 || Entries is null || Entries.Count > Limit)
      throw new InvalidDataException($"定时壁纸格式不受支持或超过 {Limit} 项。");
    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var occupied = new Dictionary<int, int>();
    foreach (var entry in Entries)
    {
      if (entry is null || !Guid.TryParseExact(entry.Id, "N", out _) || !ids.Add(entry.Id) ||
          entry.Minute is < 0 or >= 1440 || entry.Days is < 1 or > 127 ||
          string.IsNullOrWhiteSpace(entry.Title) || entry.Title.Length > 4096 ||
          entry.LastDay is < 0 || entry.LastDay > DateOnly.MaxValue.DayNumber)
        throw new InvalidDataException("定时壁纸条目无效。");
      if (entry.GroupId is { } group)
      {
        if (group.Length is 0 or > 80 || (!WallpaperLibraryState.IsBuiltInGroup(group) &&
              !group.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            entry.MediaId is not null || entry.Snapshot is not null ||
            (entry.LastMember is not null && !ManagerUpdateProtocol.IsHash(entry.LastMember)))
          throw new InvalidDataException("定时分组无效。");
      }
      else
      {
        if (entry.LastMember is not null || entry.MediaId is null || !ManagerUpdateProtocol.IsHash(entry.MediaId))
          throw new InvalidDataException("定时壁纸标识无效。");
        _ = entry.Presentation();
      }
      if (!entry.Enabled) continue;
      var days = occupied.GetValueOrDefault(entry.Minute);
      if ((days & entry.Days) != 0) throw new InvalidDataException("已有计划在同一天的这个时刻执行，请调整时间或星期。");
      occupied[entry.Minute] = days | entry.Days;
    }
  }
}

internal sealed class WallpaperScheduleEntry
{
  public string Id { get; set; } = "";
  public string Title { get; set; } = "";
  public int Minute { get; set; } = -1;
  public int Days { get; set; }
  public bool Enabled { get; set; }
  public string? MediaId { get; set; }
  public JsonElement? Snapshot { get; set; }
  public string? GroupId { get; set; }
  public string? LastMember { get; set; }
  public int? LastDay { get; set; }
  [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }

  internal WallpaperPresentation Presentation()
  {
    if (Snapshot is not { ValueKind: JsonValueKind.Object } json ||
        !json.TryGetProperty(nameof(WallpaperPresentation.RevealPercent), out _) ||
        !json.TryGetProperty(nameof(WallpaperPresentation.Fit), out _))
      throw new InvalidDataException("定时壁纸缺少预览参数。");
    var value = json.Deserialize<WallpaperPresentation>() ?? throw new InvalidDataException("定时壁纸参数无效。");
    value.Validate();
    return value;
  }

  internal bool Matches(DateTime day) => Enabled && LastDay != DateOnly.FromDateTime(day).DayNumber &&
    (Days & (1 << (((int)day.DayOfWeek + 6) % 7))) != 0;
  internal static string FormatMinute(int minute) => $"{minute / 60:00}:{minute % 60:00}";
  internal static string FormatDays(int days) => days switch
  {
    127 => "每天", 31 => "周一至周五", 96 => "周末",
    _ => string.Join("、", Enumerable.Range(0, 7).Where(i => (days & (1 << i)) != 0).Select(i => "周" + "一二三四五六日"[i]))
  };
  internal static bool TryTime(string input, out int minute)
  {
    var parts = input.Trim().Replace('：', ':').Split(':');
    minute = -1;
    if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2 ||
        !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour >= 24 ||
        !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes >= 60) return false;
    minute = hour * 60 + minutes;
    return true;
  }
}

// Wall-clock minutes, deliberately independent of the playlist's elapsed-time
// clock. Never replay missed slots after sleep, startup or a clock jump.
internal sealed class WallpaperScheduleCalendar
{
  private readonly Queue<DateTime> _consumed = new();
  private DateTime? _observed;

  internal static DateTime Minute(DateTime now) => new(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
  internal void Suppress(DateTime now)
  {
    var minute = Minute(now);
    _observed = minute;
    if (_consumed.Contains(minute)) return;
    _consumed.Enqueue(minute);
    while (_consumed.Count > WallpaperSchedule.Limit * 4) _consumed.Dequeue();
  }
  internal bool Observe(DateTime now, WallpaperSchedule schedule, out WallpaperScheduleEntry? due)
  {
    due = null;
    var minute = Minute(now);
    if (minute == _observed) return false;
    if (_observed is null) { Suppress(minute); return true; }
    _observed = minute;
    if (_consumed.Contains(minute)) return true;
    due = schedule.Entries.FirstOrDefault(entry => entry.Minute == minute.Hour * 60 + minute.Minute && entry.Matches(minute));
    if (due is not null) Suppress(minute);
    return true;
  }
  internal DateTime? Next(DateTime now, WallpaperSchedule schedule)
  {
    for (var offset = 0; offset <= 7; offset++)
    {
      var day = now.Date.AddDays(offset);
      DateTime? next = null;
      foreach (var entry in schedule.Entries)
      {
        if (!entry.Matches(day)) continue;
        var candidate = day.AddMinutes(entry.Minute);
        if (candidate > now && (next is null || candidate < next) && !_consumed.Contains(candidate)) next = candidate;
      }
      if (next is not null) return next;
    }
    return null;
  }
}
