using System.Diagnostics;
using System.Net.Http;

namespace CodexDreamSkin.Manager;

internal sealed record ManagerUpdateStatus(string Text, string Version = "", double Progress = 0,
  bool Busy = false, bool Ready = false, bool CanInstall = false, bool Error = false);
internal sealed record ManagerUpdateSchedule(int Schema, long LastCheckUtcTicks, long NextCheckUtcTicks, long DeferredUntilUtcTicks, string? PendingVersion = null);

// All entry points run on the owner's UI context. Long IO is asynchronous or
// on a worker; no synchronous wait from the UI and no lifetime tied to Setup.
internal sealed class ManagerUpdateCoordinator : IDisposable
{
  private readonly string _version, _executable;
  private readonly GitHubUpdateClient _client;
  private readonly Func<bool> _canInstall;
  private readonly Func<CancellationToken, Task<bool>> _reserve;
  private readonly Action _release;
  private readonly Action<ManagerUpdateTicket> _launch;
  private readonly Func<DateTime> _utcNow;
  private readonly Func<ManagerUpdateTicket, ManagerUpdateTicket>? _savePlayback;
  private readonly CancellationTokenSource _stop = new();
  private CancellationTokenSource? _installAttempt;
  private bool _automaticAttempt;
  private readonly SemaphoreSlim _operation = new(1, 1);
  private Task _initialization = Task.CompletedTask, _loop = Task.CompletedTask, _active = Task.CompletedTask, _watch = Task.CompletedTask;
  private ManagerUpdateInstallation? _installation;
  private GitHubUpdateRelease? _available;
  private string? _download;
  private ManagerUpdateSchedule _schedule = new(1, 0, 0, 0);
  private string? _scheduleHash;
  private bool _autoCheck, _autoDownload, _started, _handedOff, _reserved, _disposed, _scheduleWritable = true;
  private string? _installationError;
  private long _nextInstallAttemptUtcTicks;
  public ManagerUpdateStatus Status { get; private set; } = new("尚未检查更新");
  // Inspect has already verified the whole installed payload, even with auto-check disabled.
  // Never derive this ID from the version string or an unverified portable manifest.
  internal string? VerifiedManagerHash => _installation?.Manifest.Files[ManagerUpdateProtocol.ManagerName].Sha256;
  public event EventHandler? StatusChanged;
  internal ManagerUpdateCoordinator(string version, string executable, GitHubUpdateClient client,
    Func<bool> canInstall, Func<CancellationToken, Task<bool>> reserve, Action release,
    Action<ManagerUpdateTicket>? launch = null, Func<DateTime>? utcNow = null,
    Func<ManagerUpdateTicket, ManagerUpdateTicket>? savePlayback = null)
  { _version = version; _executable = executable; _client = client; _canInstall = canInstall; _reserve = reserve; _release = release;
    _launch = launch ?? (ticket => Launch(ticket, _stop.Token)); _utcNow = utcNow ?? (() => DateTime.UtcNow);
    _savePlayback = savePlayback; }
  public void Start(bool autoCheck, bool autoDownload, bool runTimer = true)
  {
    if (_started) return; _started = true; _autoCheck = autoCheck; _autoDownload = autoDownload;
    _initialization = InitializeAsync(); if (runTimer) _loop = LoopAsync();
  }
  private async Task InitializeAsync()
  {
    try
    {
      _installation = await Task.Run(() => ManagerUpdateProtocol.Inspect(_executable, _version, _stop.Token), _stop.Token);
      Directory.CreateDirectory(_installation.Cache); ManagerUpdateProtocol.Safe(_installation.Cache);
      await Task.Run(() => ManagerUpdateMaintenance.Run(_installation, _stop.Token), _stop.Token);
      var path = SchedulePath;
      if (File.Exists(path))
      {
        _schedule = ManagerUpdateProtocol.Read<ManagerUpdateSchedule>(path);
        if (_schedule.Schema != 1 || !Ticks(_schedule.LastCheckUtcTicks) || !Ticks(_schedule.NextCheckUtcTicks) || !Ticks(_schedule.DeferredUntilUtcTicks) ||
            _schedule.NextCheckUtcTicks > _utcNow().AddDays(7).Ticks || _schedule.DeferredUntilUtcTicks > _utcNow().AddDays(7).Ticks ||
            (_schedule.PendingVersion is not null && !GitHubUpdateVersion.TryParse(_schedule.PendingVersion, out _)))
          throw new InvalidDataException("更新计划记录无效，已暂停自动更新。");
        _scheduleHash = ManagerUpdateProtocol.Hash(path);
        if (_schedule.PendingVersion is not null && GitHubUpdateVersion.Parse(_schedule.PendingVersion).CompareTo(GitHubUpdateVersion.Parse(_version)) > 0)
          _schedule = _schedule with { NextCheckUtcTicks = Math.Min(_schedule.NextCheckUtcTicks,
            Math.Max(_utcNow().Ticks, _schedule.LastCheckUtcTicks + TimeSpan.FromMinutes(1).Ticks)) };
      }
      Change(new(_autoCheck ? "将自动检查 GitHub 正式版本" : "自动检查已关闭"));
    }
    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (_installation is null) _installationError = error.Message;
      else _scheduleWritable = false;
      Change(new(error.Message, Error: true));
    }
  }
  private static bool Ticks(long ticks) => ticks >= 0 && ticks <= DateTime.MaxValue.Ticks;
  private string SchedulePath => ManagerUpdateProtocol.Child(_installation!.Cache, "update-schedule.json");
  public void SetOptions(bool autoCheck, bool autoDownload)
  {
    _autoCheck = autoCheck; _autoDownload = autoDownload;
    if (_automaticAttempt && !(_autoCheck && _autoDownload) && !_handedOff) _installAttempt?.Cancel();
    if (Status.Ready && !Status.Busy && !_handedOff) Change(Status with { Text = ReadyText });
    if (!Status.Busy && !Status.Ready && _available is null && !_handedOff)
      Change(new(autoCheck ? "自动检查已开启" : "自动检查已关闭"));
  }
  private async Task LoopAsync()
  {
    try
    {
      await _initialization; await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token);
      while (!_stop.IsCancellationRequested)
      {
        await TickAsync(); await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token);
      }
    }
    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    catch (Exception error) { Change(new("自动更新已暂停：" + error.Message, Error: true)); }
  }
  internal async Task TickAsync()
  {
    await _initialization;
    if (_disposed || _stop.IsCancellationRequested || _handedOff || !_scheduleWritable || !_autoCheck) return;
    if (_autoCheck && _utcNow().Ticks >= _schedule.NextCheckUtcTicks && !Status.Busy)
      await CheckAsync(manual: false);
    if (_autoCheck && _autoDownload && _available is not null && _installation is not null && !Status.Busy &&
        _utcNow().Ticks >= _schedule.DeferredUntilUtcTicks && _canInstall())
      await InstallAsync(manual: false);
  }
  public Task CheckAsync(bool manual = true)
  {
    if (_disposed || _stop.IsCancellationRequested || _handedOff || !_operation.Wait(0)) return Task.CompletedTask;
    _active = CheckCoreAsync(manual); return _active;
  }
  private async Task CheckCoreAsync(bool manual)
  {
    try
    {
      await _initialization;
      if (!_scheduleWritable) throw new IOException("更新记录无法安全保存，请检查更新文件夹后重试。");
      var now = _utcNow();
      if (manual && now.Ticks < _schedule.LastCheckUtcTicks + TimeSpan.FromMinutes(1).Ticks)
      { Change(Status with { Text = "刚刚检查过更新，请一分钟后重试。", Busy = false }); return; }
      // Persist the failure interval first. A failed download must not leave
      // either a day-long success interval or a pending fast restart poll.
      _schedule = _schedule with { LastCheckUtcTicks = now.Ticks, NextCheckUtcTicks = now.AddMinutes(30).Ticks, PendingVersion = null };
      PersistSchedule();
      Change(new("正在检查 GitHub 正式版本…", Busy: true));
      var available = await _client.CheckAsync(_version, _stop.Token);
      _available = available; _download = null;
      if (available is null)
        Change(new(_installationError is null ? "当前已是最新正式版本" : "当前已是最新正式版本；" + _installationError));
      else if (_installation is null)
        Change(new("发现新版本；" + _installationError, available.Version, Error: true));
      else
      {
        Change(new("发现新版本，等待下载", available.Version, CanInstall: true));
        if (_autoDownload && (manual || _autoCheck)) await DownloadAsync(_stop.Token);
      }
      _schedule = _schedule with { NextCheckUtcTicks = now.AddHours(24).Ticks, PendingVersion = available?.Version };
      PersistSchedule();
    }
    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    catch (Exception error)
    {
      // TickAsync also considers installation on this same tick. Retire an
      // incomplete or stale decision, leaving verified bytes for the next poll.
      _available = null; _download = null;
      Change(new("更新检查未完成：" + SafeError(error), Error: true));
    }
    finally { _operation.Release(); }
  }
  private async Task DownloadAsync(CancellationToken token)
  {
    if (_available is null || _installation is null) return;
    var release = _available;
    Change(new("正在下载并校验更新…", release.Version, Busy: true));
    var progressGate = new object();
    var downloading = true;
    var progress = new Progress<double>(percent =>
    {
      lock (progressGate)
      {
        if (downloading && !_disposed && !_handedOff)
          Change(Status with { Progress = Math.Clamp(percent, 0, 100) });
      }
    });
    try { _download = await _client.DownloadAsync(_installation, release, progress, token); }
    finally
    {
      // Progress<T> can still have posted callbacks when the last file write finishes.
      // Retire this download before publishing readiness or beginning installation.
      lock (progressGate) downloading = false;
    }
    Change(new(ReadyText, release.Version, 100, Ready: true, CanInstall: true));
  }
  private bool Deferred => _utcNow().Ticks < _schedule.DeferredUntilUtcTicks;
  private bool AutomaticInstallAllowed => _autoCheck && _autoDownload && !Deferred;
  private string ReadyText => Deferred ? "自动安装已延期，仍可手动安装。" :
    AutomaticInstallAllowed ? "更新已验证，空闲时自动安装并重启皮肤管理器" : "更新已验证，可手动安装并重启皮肤管理器";
  public Task InstallAsync(bool manual = true)
  {
    if (_disposed || _stop.IsCancellationRequested || _handedOff || !_operation.Wait(0)) return Task.CompletedTask;
    _active = InstallCoreAsync(manual); return _active;
  }
  private async Task InstallCoreAsync(bool manual)
  {
    // A change of mind invalidates this particular attempt even if the user
    // re-enables automatic updates before a slow metadata request completes.
    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
    _automaticAttempt = !manual;
    _installAttempt = attempt;
    var token = attempt.Token;
    try
    {
      await _initialization;
      token.ThrowIfCancellationRequested();
      if (_installation is null || _available is null) throw new IOException(_installationError ?? "请先检查新版本。");
      if (!_scheduleWritable) throw new IOException("更新计划无法保存，当前版本保持不变。");
      if (_utcNow().Ticks < _nextInstallAttemptUtcTicks) return;
      if (!manual && !AutomaticInstallAllowed) return;
      if (!_canInstall())
      { Change(Status with { Text = "更新等待空闲：请先完成导入、应用或参数编辑。", Busy = false }); return; }
      _nextInstallAttemptUtcTicks = _utcNow().AddMinutes(1).Ticks;
      if (_download is null) await DownloadAsync(token);
      token.ThrowIfCancellationRequested();
      // Re-fetch authoritative metadata immediately before execution. A removed,
      // republished, draft or changed asset must never use a cached old decision.
      Change(Status with { Text = "正在复核发布版本与安装身份…", Busy = true });
      var live = await _client.CheckAsync(_version, token);
      token.ThrowIfCancellationRequested();
      if (live != _available)
      {
        _available = null; _download = null;
        _schedule = _schedule with { NextCheckUtcTicks = _utcNow().AddMinutes(1).Ticks, PendingVersion = null };
        PersistSchedule();
        Change(new("发布资产已变化，未安装。请重新检查更新。", Error: true));
        return;
      }
      var current = await Task.Run(() => ManagerUpdateProtocol.Inspect(_executable, _version, token), token);
      if (current.Manifest.InstallationId != _installation.Manifest.InstallationId || current.ManifestSha256 != _installation.ManifestSha256)
        throw new IOException("安装目录已变化，自动更新已停止。");
      await Task.Run(() => ManagerUpdateProtocol.Verify(_download!, _available.Setup.Size, _available.Setup.Sha256, token), token);
      token.ThrowIfCancellationRequested();
      _reserved = _canInstall() && await _reserve(token);
      // Reservation can yield, or finish successfully after cancellation.
      // Check intent again on the owner context before writing a launch ticket.
      if (!manual && !AutomaticInstallAllowed) attempt.Cancel();
      token.ThrowIfCancellationRequested();
      if (!_reserved)
      { Change(Status with { Text = "更新等待空闲，当前编辑保持不变。", Busy = false }); return; }
      using var process = Process.GetCurrentProcess();
      var ticket = new ManagerUpdateTicket(1, Guid.NewGuid().ToString("N"), current.Root, current.Manifest.InstallationId,
        _version, current.ManifestSha256, _available.Version, _download!, _available.Setup.Size, _available.Setup.Sha256,
        process.Id, process.StartTime.ToUniversalTime().Ticks, _utcNow().Ticks);
      if (_savePlayback is not null) ticket = _savePlayback(ticket);
      ManagerUpdateProtocol.WriteNew(ManagerUpdateProtocol.TicketPath(ticket), ticket);
      // Save the backoff before releasing control. A failed Setup is not
      // launched over and over after a restart or while the manager is busy.
      _schedule = _schedule with { DeferredUntilUtcTicks = _utcNow().AddHours(1).Ticks }; PersistSchedule();
      _handedOff = true;
      await Task.Run(() => _launch(ticket), _stop.Token);
      Change(new("正在安装更新，完成后重新打开皮肤管理器。官方 Codex 保持运行。", ticket.Version, 100, Busy: true));
      _watch = WatchReceiptAsync(ticket);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
      ReleaseReservation();
      if (!_stop.IsCancellationRequested)
      {
        _nextInstallAttemptUtcTicks = 0;
        bool ready = _download != null;
        Change(new(ready ? ReadyText : Deferred ? "自动安装已延期。" : "已取消自动安装，可手动下载更新。",
          _available?.Version ?? "", ready ? 100 : 0, Ready: ready, CanInstall: _available != null && _installation != null));
      }
    }
    catch (Exception error)
    {
      _handedOff = false;
      ReleaseReservation();
      _schedule = _schedule with { DeferredUntilUtcTicks = _utcNow().AddHours(1).Ticks };
      try { PersistSchedule(); } catch (Exception) { _scheduleWritable = false; }
      Change(new("更新未安装：" + SafeError(error), _available?.Version ?? "", Ready: _download is not null, CanInstall: _available is not null && _installation is not null, Error: true));
    }
    finally { _installAttempt = null; _automaticAttempt = false; _operation.Release(); }
  }
  private async Task WatchReceiptAsync(ManagerUpdateTicket ticket)
  {
    try
    {
      var path = ManagerUpdateProtocol.ReceiptPath(ticket);
      for (var attempt = 0; attempt < 180; attempt++)
      {
        await Task.Delay(1000, _stop.Token);
        if (!File.Exists(path)) continue;
        var receipt = ManagerUpdateProtocol.Read<ManagerUpdateReceipt>(path);
        if (receipt.Schema != 1 || receipt.Id != ticket.Id || receipt.Version != ticket.Version || receipt.Message?.Length > 800)
          throw new InvalidDataException("更新结果记录无效。");
        _handedOff = false; ReleaseReservation();
        Change(new(receipt.Ok ? "更新已安装" : "更新未完成，已保留当前版本：" + receipt.Message,
          ticket.Version, receipt.Ok ? 100 : 0, Error: !receipt.Ok));
        return;
      }
      throw new IOException("安装交接等待超时，请查看更新文件夹中的结果记录后再试。");
    }
    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    catch (Exception error)
    {
      // Do not launch another installer after an unknown handoff outcome.
      ReleaseReservation(); Change(new("自动更新已暂停：" + SafeError(error), ticket.Version, Error: true));
    }
  }
  public async Task DeferAsync()
  {
    if (_handedOff || _disposed) return;
    _installAttempt?.Cancel();
    await _initialization;
    if (_handedOff || _disposed || _stop.IsCancellationRequested) return;
    try
    {
      _schedule = _schedule with { DeferredUntilUtcTicks = _utcNow().AddHours(1).Ticks }; PersistSchedule();
      Change(Status with { Text = "更新已延期一小时；当前版本继续运行。" });
    }
    catch (Exception error) { Change(Status with { Text = "无法保存延期：" + SafeError(error), Error = true }); }
  }
  private void PersistSchedule()
  {
    if (_installation is null) return;
    if (!_scheduleWritable) throw new IOException("更新计划不可写。");
    var path = SchedulePath; ManagerUpdateProtocol.Safe(path);
    var lockPath = ManagerUpdateProtocol.Child(_installation.Cache, "schedule.lock");
    ManagerUpdateProtocol.Safe(lockPath);
    using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    if (File.Exists(path) ? _scheduleHash != ManagerUpdateProtocol.Hash(path) : _scheduleHash is not null)
    { _scheduleWritable = false; throw new IOException("更新计划已被其他实例修改。"); }
    var temporary = ManagerUpdateProtocol.Child(_installation.Cache, ".schedule-" + Guid.NewGuid().ToString("N") + ".json");
    ManagerUpdateProtocol.WriteNew(temporary, _schedule);
    try
    {
      if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
      _scheduleHash = ManagerUpdateProtocol.Hash(path);
    }
    finally { if (File.Exists(temporary)) { ManagerUpdateProtocol.Safe(temporary); File.Delete(temporary); } }
  }
  private static void Launch(ManagerUpdateTicket ticket, CancellationToken cancellation)
  {
    ManagerUpdateProtocol.Verify(ticket.SetupPath, ticket.SetupLength, ticket.SetupSha256, cancellation);
    var cache = ManagerUpdateProtocol.Child(ticket.Root, "Updates");
    var runtime = ManagerUpdateProtocol.Child(cache, "Runtime"); var temporary = ManagerUpdateProtocol.Child(cache, "Temp");
    Directory.CreateDirectory(runtime); Directory.CreateDirectory(temporary);
    ManagerUpdateProtocol.Safe(runtime); ManagerUpdateProtocol.Safe(temporary);
    var start = new ProcessStartInfo(ticket.SetupPath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cache };
    start.ArgumentList.Add("--update-from"); start.ArgumentList.Add(ManagerUpdateProtocol.TicketPath(ticket));
    start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = runtime;
    start.Environment["TEMP"] = temporary; start.Environment["TMP"] = temporary;
    // Keep the reviewed bytes non-writable until CreateProcess has opened them.
    using var held = new FileStream(ticket.SetupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    cancellation.ThrowIfCancellationRequested();
    using var child = Process.Start(start) ?? throw new IOException("无法启动已验证的更新安装器。");
  }
  private void Change(ManagerUpdateStatus status) { if (_disposed) return; Status = status; StatusChanged?.Invoke(this, EventArgs.Empty); }
  private void ReleaseReservation() { if (!_reserved) return; _reserved = false; _release(); }
  private static string SafeError(Exception error) => error switch
  {
    OperationCanceledException => "网络操作超时，请稍后重试。",
    HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "GitHub 暂时限制检查频率，请稍后重试。",
    HttpRequestException or HttpIOException => "暂时无法从 GitHub 获取更新，请稍后重试。",
    _ => error.Message.Length > 400 ? error.Message[..400] : error.Message
  };
  public async Task StopAsync()
  {
    _stop.Cancel();
    try { await Task.WhenAll(_initialization, _loop, _active, _watch); } catch (OperationCanceledException) { }
    // In particular, this never waits for the Setup process requesting our exit.
  }
  public void Dispose()
  {
    if (_disposed) return; _disposed = true; _stop.Cancel(); _client.Dispose();
    // Outstanding callbacks see _disposed; normal shutdown awaits StopAsync.
  }
}
