using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperScheduleRow(string Id, string Title, string Time, int Days, string DayLabel,
  string SourceLabel, bool Enabled);

internal sealed partial class ManagerViewModel
{
  private readonly WallpaperScheduleCalendar _scheduleCalendar = new();
  private CancellationTokenSource? _scheduleCancellation;
  private Task _scheduleWork = Task.CompletedTask;
  private bool _scheduleSaving;
  private string _scheduleMessage = "";
  private bool _scheduleError;
  internal Func<DateTime> ScheduleLocalTime { get; set; } = static () => DateTime.Now;
  private DateTime ScheduleNow => ScheduleLocalTime();
  public bool ScheduleEnabled => _settings.WallpaperSchedule?.Enabled == true;
  public bool ScheduleSaving { get => _scheduleSaving; private set => Set(ref _scheduleSaving, value); }
  public bool ScheduleError { get => _scheduleError; private set => Set(ref _scheduleError, value); }
  public string ScheduleMessage { get => _scheduleMessage; private set => Set(ref _scheduleMessage, value); }
  public string ScheduleSummary
  {
    get
    {
      if (_settings.WallpaperSchedule is not { Enabled: true } schedule) return "已关闭 · 保存计划后需手动开启";
      var now = ScheduleNow;
      if (_scheduleCalendar.Next(now, schedule) is not { } next) return "已开启 · 暂无启用的计划";
      var day = next.Date == now.Date ? "今天" : next.Date == now.Date.AddDays(1) ? "明天" : next.ToString("M 月 d 日");
      return $"下次切换 · {day} {next:HH:mm}";
    }
  }
  public IEnumerable<WallpaperScheduleRow> ScheduleRows =>
    (_settings.WallpaperSchedule?.Entries ?? []).OrderBy(item => item.Minute).ThenBy(item => item.Days).Select(item =>
    {
      var group = Groups.FirstOrDefault(group => group.Id == item.GroupId);
      var source = item.GroupId is null ? $"预览快照 · 透出 {item.Presentation().RevealPercent}%" :
        group is null ? "分组已移除" : "按分组轮换";
      return new WallpaperScheduleRow(item.Id, group?.Name ?? item.Title, WallpaperScheduleEntry.FormatMinute(item.Minute),
        item.Days, WallpaperScheduleEntry.FormatDays(item.Days), source, item.Enabled);
    });

  private bool ReportSchedule(string message, bool error = false)
  {
    if (!_disposed) { ScheduleError = error; ScheduleMessage = message; }
    return !error;
  }
  private void RefreshSchedule()
  {
    Changed(nameof(ScheduleEnabled)); Changed(nameof(ScheduleSummary)); Changed(nameof(ScheduleRows));
  }

  private bool EditSchedule(Action<WallpaperSchedule> edit, string notice)
  {
    if (_disposed || !CanEditLibrary) return false;
    try
    {
      SaveSettings(settings =>
      {
        var schedule = settings.WallpaperSchedule ??= new();
        edit(schedule);
        schedule.Validate();
      }, invalidatePlaylist: false);
      NotifyManualWallpaperAction();
      return ReportSchedule(notice);
    }
    catch (InvalidDataException error) { return ReportSchedule(error.Message, true); }
    catch (Exception) { return ReportSchedule("未能保存计划，原设置已保留。请检查设置文件是否可写或已被其他程序修改。", true); }
    finally { RefreshSchedule(); }
  }

  internal bool SetScheduleEnabled(bool enabled) => EditSchedule(schedule => schedule.Enabled = enabled,
    enabled ? "已开启，从下一个计划时刻开始。" : "已关闭定时切换，保留当前壁纸。");
  internal bool SetScheduleEntryEnabled(string id, bool enabled) =>
    EditSchedule(schedule => FindSlot(schedule, id).Enabled = enabled, enabled ? "已启用这条计划。" : "已停用这条计划。");
  internal bool RemoveScheduleEntry(string id) => EditSchedule(schedule =>
  {
    schedule.Entries.Remove(FindSlot(schedule, id));
    if (schedule.Entries.Count == 0) schedule.Enabled = false;
  }, "已删除计划，壁纸仍在库中。");
  private static WallpaperScheduleEntry FindSlot(WallpaperSchedule plan, string id) =>
    plan.Entries.FirstOrDefault(item => item.Id == id) ?? throw new InvalidDataException("这条计划已被移除。");

  internal async Task<bool> SaveScheduleEntryAsync(string? editingId, string time, int days, string? groupId)
  {
    if (_disposed || ScheduleSaving || !CanEditLibrary) return false;
    if (!WallpaperScheduleEntry.TryTime(time, out var minute)) return ReportSchedule("请输入 24 小时制时间，例如 08:30。", true);
    if (days is < 1 or > 127) return ReportSchedule("请至少选择一天。", true);
    if (editingId is not null)
      return EditSchedule(schedule =>
      {
        var entry = FindSlot(schedule, editingId);
        if (entry.Minute != minute) entry.LastDay = null;
        entry.Minute = minute; entry.Days = days;
      }, "已更新时间和星期，保留原壁纸与参数。");

    var selected = SelectedWallpaper;
    var parameters = _draft;
    var group = Groups.FirstOrDefault(group => group.Id == groupId);
    if (groupId is null && selected is null) return ReportSchedule("请先在壁纸库中选择一张壁纸。", true);
    if (groupId is not null && group is null) return ReportSchedule("请选择可用分组。", true);
    var version = _playlistSettingsVersion;
    BeginLibraryOperation(); ScheduleSaving = true;
    try
    {
      var members = await LoadGroupForPlaybackAsync(groupId ?? WallpaperLibraryState.AllGroupId, _lifetime.Token);
      if (_disposed || _stoppingGeneration) return false;
      if (version != _playlistSettingsVersion) return ReportSchedule("壁纸库已变化，请重新保存计划。", true);
      if (group is not null && members.Count == 0) return ReportSchedule("此分组暂无可用壁纸。", true);
      if (group is null && !members.Any(item => SameItem(item, selected!.Item)))
        return ReportSchedule("预览壁纸已不在库中，请重新选择。", true);
      var entry = new WallpaperScheduleEntry
      {
        Id = Guid.NewGuid().ToString("N"), Minute = minute, Days = days, Enabled = true,
        GroupId = group?.Id, Title = group?.Name ?? selected!.Name,
        MediaId = group is null ? ManagerPlaybackHandoff.Key(selected!.Key) : null,
        Snapshot = group is null ? JsonSerializer.SerializeToElement(parameters) : null,
        LastMember = group is null ? null : _settings.WallpaperSchedule?.Entries.FirstOrDefault(item => item.GroupId == group.Id)?.LastMember
      };
      return EditSchedule(schedule => schedule.Entries.Add(entry), ScheduleEnabled ? "已添加，下个计划时刻生效。" : "已保存，请打开上方的定时切换开关。");
    }
    catch (OperationCanceledException) { return false; }
    catch (Exception) { return ReportSchedule("未能验证当前壁纸库，请检查文件后重试。", true); }
    finally { ScheduleSaving = false; EndLibraryOperation(); }
  }

  // Called by explicit manual actions as well as edits to the schedule. The
  // user's choice wins even if the next timer tick falls within this same minute.
  internal void NotifyManualWallpaperAction()
  {
    _scheduleCancellation?.Cancel();
    if (ScheduleEnabled) _scheduleCalendar.Suppress(ScheduleNow);
  }

  internal Task TickWallpaperScheduleAsync()
  {
    if (_disposed || !_initialized || _stoppingGeneration || _settings.WallpaperSchedule is not { Enabled: true } schedule)
      return Task.CompletedTask;
    var now = ScheduleNow;
    if (!_scheduleCalendar.Observe(now, schedule, out var due)) return _scheduleWork;
    Changed(nameof(ScheduleSummary));
    if (due is null) return _scheduleWork;
    try
    {
      if (!_scheduleWork.IsCompleted || !ScheduleMayRun(0))
      {
        ReportSchedule($"{now:HH:mm} 已跳过 · 客户端未打开、壁纸暂停或正在进行其他操作。");
        return _scheduleWork;
      }
      _scheduleWork = RunScheduleAsync(due, WallpaperScheduleCalendar.Minute(now));
    }
    catch (Exception) { ReportSchedule("未能确认客户端状态，本次计划已跳过。", true); }
    return _scheduleWork;
  }

  private bool ScheduleMayRun(int ownOperations) =>
    !_disposed && !_stoppingGeneration && !_resumingUpdate && _libraryOperations == ownOperations &&
    !IsPaused && !WallpaperAutomaticallyPaused && DisplaySession.PauseReason is null && _requestedPlayback is null &&
    !_playlistSwitching && _playlistWork.IsCompleted && !IsPlaylistChoicePending && PlaylistHoldReason() is null &&
    _service.GetStatus() is { CodexRunning: true, Paused: false };

  private async Task RunScheduleAsync(WallpaperScheduleEntry entry, DateTime minute)
  {
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    _scheduleCancellation = cancel;
    BeginLibraryOperation();
    var intent = _playbackIntent;
    var version = _playlistSettingsVersion;
    try
    {
      var members = await LoadGroupForPlaybackAsync(entry.GroupId ?? WallpaperLibraryState.AllGroupId, cancel.Token);
      cancel.Token.ThrowIfCancellationRequested();
      if (intent != _playbackIntent || version != _playlistSettingsVersion ||
          WallpaperScheduleCalendar.Minute(ScheduleNow) != minute || !ScheduleMayRun(1))
      { ReportSchedule("本次计划已跳过，当前壁纸保持不变。"); return; }
      var item = ResolveScheduledMember(entry, members);
      if (item is null) { ReportSchedule("计划中的壁纸或分组已不可用，保留当前壁纸。", true); return; }
      var key = WallpaperLibraryState.KeyFor(item);
      WallpaperPresentation parameters;
      if (entry.GroupId is null) parameters = entry.Presentation();
      else lock (_presentationGate) parameters = _presentations.GetValueOrDefault(key, WallpaperPresentation.Default);

      // Do not replace an active playlist or its remaining interval until the
      // native host has accepted the replacement. Never alter the preview draft.
      var previous = SuspendForManualApply();
      var priorDisplay = (ApplyState, ApplyProgress, ApplyStatusText);
      var result = await ApplySnapshotAsync(item, parameters, cancel.Token, ApplySource.Playlist);
      if (result != ApplyResult.Succeeded)
      {
        ResumeAfterManualFailure(previous);
        // A failed candidate is a schedule error, not a fault of the wallpaper
        // the host is still displaying. Keep real host errors and manual actions.
        if (!_disposed && intent == _playbackIntent && WallpaperRunning && !_runtimeStatusError && !cancel.IsCancellationRequested)
        {
          (ApplyState, ApplyProgress, ApplyStatusText) = priorDisplay;
          RefreshStatus();
        }
        if (!cancel.IsCancellationRequested) ReportSchedule("本次切换未完成，保留原壁纸和轮播。", true);
        return;
      }
      if (_disposed || intent != _playbackIntent) return;
      StopPlaylist("已切换至定时壁纸");
      if (cancel.IsCancellationRequested) return;
      try
      {
        SaveSettings(settings =>
        {
          var plan = settings.WallpaperSchedule!;
          FindSlot(plan, entry.Id).LastDay = DateOnly.FromDateTime(minute).DayNumber;
          if (entry.GroupId is not null)
          {
            var identity = ManagerPlaybackHandoff.Key(key);
            foreach (var slot in plan.Entries.Where(slot => slot.GroupId == entry.GroupId))
              slot.LastMember = identity;
          }
        }, invalidatePlaylist: false);
        ReportSchedule($"{minute:HH:mm} 已切换 · {item.Name}");
      }
      catch (Exception) { ReportSchedule("壁纸已切换，但未能保存执行记录。", true); }
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    catch (Exception) { ReportSchedule("未能读取计划壁纸，请检查分组和文件。", true); }
    finally
    {
      _scheduleCancellation = null;
      EndLibraryOperation();
    }
  }

  private static WallpaperItem? ResolveScheduledMember(WallpaperScheduleEntry entry, IReadOnlyList<WallpaperItem> items)
  {
    if (items.Count == 0) return null;
    var identity = entry.GroupId is null ? entry.MediaId : entry.LastMember;
    if (identity is not null)
      for (var i = 0; i < items.Count; i++)
        if (ManagerPlaybackHandoff.Key(WallpaperLibraryState.KeyFor(items[i])) == identity)
          return entry.GroupId is null ? items[i] : items[(i + 1) % items.Count];
    return entry.GroupId is null ? null : items[0];
  }
}
