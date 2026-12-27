using System.Diagnostics;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed record StatusbarPreviewReading(string Speed, string Cache, double? CachePercent, bool HasMeasurement,
  StatusbarPalette? Palette)
{
  internal static readonly StatusbarPreviewReading Example = new("52.4 tok/s", "99.5%", 99.5, false, null);
  public bool Waiting { get; init; }
  public bool Held { get; init; }

  internal static StatusbarPreviewReading From(StatusbarDashboard? dashboard, StatusbarPalette? palette, bool enabled = false)
  {
    if (dashboard != null && (dashboard.HasMeasuredSpeed || dashboard.CachedInputPercent.HasValue))
      return new(dashboard.SpeedValue, dashboard.CachedInputValue, dashboard.CachedInputPercent, true, palette)
        { Held = dashboard.Held };
    if (enabled) return new("— tok/s", "—%", null, false, palette) { Waiting = true };
    return palette == null ? Example : Example with { Palette = palette };
  }
}

/// <summary>Runs only while explicitly enabled and reads the visible conversation on a worker.</summary>
internal sealed class CodexStatusbarRuntime : IStatusbarSurface
{
  private readonly Dispatcher _dispatcher;
  private readonly Action<string, string, StatusbarPreviewReading> _changed;
  private CancellationTokenSource? _session;
  private CodexStatusbarWindow? _overlay;
  private CodexStatusbarPreferences _options = new();
  private StatusbarFrame _last = Idle("已关闭");
  private readonly StatusbarDashboardCache _dashboard = new();
  private volatile StatusbarPriceCatalog _prices = StatusbarPriceCatalog.Bundled;
  private int _shownRoute;
  private bool _disposed;

  internal CodexStatusbarRuntime(Dispatcher dispatcher, Action<string, string, StatusbarPreviewReading> changed)
  { _dispatcher = dispatcher; _changed = changed; }

  public void SetPrices(StatusbarPriceCatalog catalog, string? source)
  {
    _prices = catalog;
    _dashboard.PriceSource = source;
  }

  public void Update(CodexStatusbarPreferences options)
  {
    if (_disposed) return;
    _options = options;
    if (!options.Enabled) Stop();
    else if (_session == null)
    {
      _last = Idle("等待 Codex 窗口");
      _session = new CancellationTokenSource();
      _ = RunSessionAsync(_session);
    }
    Present(_last);
  }

  private async Task RunSessionAsync(CancellationTokenSource session)
  {
    var token = session.Token;
    // A failed reader cannot make a previously rejected window route trustworthy.
    var windows = new StatusbarWindowEvidence();
    try
    {
      await WatchAsync(() => Task.Run(() => FollowAsync(token, windows), token), async delay =>
      {
        await _dispatcher.InvokeAsync(() =>
        {
          if (token.IsCancellationRequested || _disposed) return;
          _last = Idle("会话记录暂不可用 · 正在重试");
          Present(_last);
        }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
        await Task.Delay(delay, token).ConfigureAwait(false);
      }, token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested || _dispatcher.HasShutdownStarted) { }
    finally
    {
      Interlocked.CompareExchange(ref _session, null, session);
      session.Dispose();
    }
  }

  // A transient reader/automation failure must release its old handles and
  // clear stale figures before restarting. No private exception text is logged.
  internal static async Task WatchAsync(Func<Task> follow, Func<TimeSpan, Task> retry, CancellationToken token)
  {
    int seconds = 1;
    while (!token.IsCancellationRequested)
    {
      var started = Stopwatch.GetTimestamp();
      try { await follow().ConfigureAwait(false); return; }
      catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or
        System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or
        ArgumentException or NotSupportedException or FormatException or System.Text.Json.JsonException)
      {
        if (token.IsCancellationRequested) return;
        if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMinutes(1)) seconds = 1;
        await retry(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        seconds = Math.Min(30, seconds * 2);
      }
    }
  }

  private async Task FollowAsync(CancellationToken token, StatusbarWindowEvidence windows)
  {
    var foreground = new StatusbarForeground();
    var readers = new StatusbarReaderCache();
    using var locator = new StatusbarComposerLocator();
    CodexStatusbarSource? source = null;
    Task<StatusbarSample>? pendingRead = null;
    int readingRoute = -1;
    StatusbarFrame? previous = null;
    var sample = new StatusbarSample(new(), "");
    string sourceStatus = sample.Source;
    var clock = Stopwatch.StartNew();
    var lastVerified = TimeSpan.Zero;
    var nextRead = TimeSpan.Zero;
    var nextVisibilityCheck = TimeSpan.Zero;
    long previousRevision = -1;
    var previousWindow = IntPtr.Zero;
    bool headerWasConfirmed = false;
    int route = 0;
    try
    {
      while (!token.IsCancellationRequested)
      {
        var target = foreground.Current();
        bool external = StandaloneRunning();
        if (external || target == null) locator.Reset();
        string? title = null;
        long revision = -1;
        var slot = !external && target is { } active ? locator.Find(active, out title, out revision) : null;
        if (slot.HasValue && target.HasValue) foreground.ConfirmAttachment(target.Value);
        bool focused = target.HasValue && NativeWallpaperWindows.GetForegroundWindow() == target.Value.Handle;
        StatusbarSample? completed = null;
        if (pendingRead is { IsCompleted: true })
        {
          completed = await pendingRead.ConfigureAwait(false);
          pendingRead = null;
        }
        // The locator can bridge a busy provider by retaining geometry. A lost
        // title check must still revoke the numbers and any in-flight result.
        var owner = external ? IntPtr.Zero : target?.Handle ?? IntPtr.Zero;
        if (previousRevision != revision || previousWindow != owner || headerWasConfirmed && !locator.HeaderConfirmed)
        {
          previousRevision = revision;
          previousWindow = owner;
          nextRead = TimeSpan.Zero;
          route++;
          sample = new(new(), locator.HeaderConfirmed ? "等待当前会话记录" : "等待确认对话标题");
          sourceStatus = sample.Source;
        }
        headerWasConfirmed = locator.HeaderConfirmed;
        if (ReadingExpired(sample, clock.Elapsed - lastVerified))
        {
          // A stalled read or a continuing lock cannot indefinitely present old
          // figures as live. The pending read still has to revalidate its route.
          sample = new(new(), "等待会话记录刷新");
          sourceStatus = sample.Source;
        }
        if (completed != null && readingRoute == route && locator.HeaderConfirmed)
        {
          // The same composer and the same title may now belong to another chat.
          if (ChangedConversation(sample, completed)) route++;
          sample = MergeReading(sample, completed);
          sourceStatus = completed.Source;
          if (completed.TemporarilyUnavailable) nextRead = clock.Elapsed + TimeSpan.FromMilliseconds(750);
          else lastVerified = clock.Elapsed;
        }
        bool hasConversation = !external && target.HasValue && !string.IsNullOrWhiteSpace(title);
        // A verified conversation can still feed the settings preview while the toolbar has no free space.
        if (hasConversation && locator.HeaderConfirmed && pendingRead == null && clock.Elapsed >= nextRead)
        {
          readingRoute = route;
          nextRead = clock.Elapsed + TimeSpan.FromMilliseconds(focused ? 900 : 1400);
          var currentTitle = title!;
          var currentWindow = target;
          pendingRead = Task.Run(() =>
          {
            try
            {
              source ??= new CodexStatusbarSource(token, windows, readers);
              source.Prices = _prices;
              return source.ReadForHeader(currentTitle, currentWindow);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
              return new StatusbarSample(new(), "会话记录暂不可用");
            }
          });
        }
        string status = sourceStatus;
        if (external) status = "独立版 CodexStatusbar 正在运行";
        else if (!hasConversation && slot == null) status = "等待可用的 Codex 对话输入框";
        else if (!locator.HeaderConfirmed) status = "等待确认对话标题";
        else if (slot == null) status += " · 等待输入框工具栏显示";
        var frame = new StatusbarFrame(target, slot, sample, status, route, hasConversation && locator.HeaderConfirmed);
        if (frame != previous || (slot != null && clock.Elapsed >= nextVisibilityCheck))
        {
          await _dispatcher.InvokeAsync(() =>
          {
            if (!token.IsCancellationRequested && !_disposed) { _last = frame; Present(frame); }
          }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
          previous = frame;
          nextVisibilityCheck = clock.Elapsed + TimeSpan.FromMilliseconds(750);
        }
        // Hide a departed conversation before waiting for IPC teardown.
        if (pendingRead == null)
        {
          if (source != null && !hasConversation)
          {
            source.PauseForHide();
            source.Dispose();
            source = null;
          }
          if (external || !foreground.HasLiveOwner) readers.Clear();
          else readers.Expire();
        }
        var visibilityTick = Task.Delay(focused || slot.HasValue ? 320 : 1000, token);
        // A completed read can be shown immediately. Continue validating its window/route
        // on the next iteration while leaving the background sampling cadence unchanged.
        if (pendingRead != null) await Task.WhenAny(pendingRead, visibilityTick).ConfigureAwait(false);
        else await visibilityTick.ConfigureAwait(false);
      }
    }
    finally
    {
      try { if (pendingRead != null) await pendingRead.ConfigureAwait(false); }
      finally { source?.Dispose(); readers.Clear(); }
    }
  }

  internal static bool ChangedConversation(StatusbarSample previous, StatusbarSample current) =>
    !string.Equals(previous.ConfirmedThreadId, current.ConfirmedThreadId, StringComparison.OrdinalIgnoreCase);

  internal static bool ReadingExpired(StatusbarSample sample, TimeSpan sinceVerified) =>
    sample.Source == "当前会话" && sinceVerified >= TimeSpan.FromSeconds(5);

  // The caller has already matched the official HWND and attachment revision.
  // Only a source that has positively re-identified the same local thread can retain its last reading.
  internal static StatusbarSample MergeReading(StatusbarSample previous, StatusbarSample current) =>
    current.TemporarilyUnavailable && current.ConfirmedThreadId != null && previous.Source == "当前会话" &&
      string.Equals(previous.ConfirmedThreadId, current.ConfirmedThreadId, StringComparison.OrdinalIgnoreCase) ?
      previous with { TemporarilyUnavailable = true } : current;

  internal static bool StandaloneRunning(string name = @"Local\CodexStatusbar.SingleInstance")
  {
    try
    {
      if (!Mutex.TryOpenExisting(name, out var mutex)) return false;
      mutex.Dispose();
      return true;
    }
    catch (UnauthorizedAccessException) { return true; }
    catch (WaitHandleCannotBeOpenedException) { return false; }
  }

  private void Present(StatusbarFrame frame)
  {
    var target = _options.Enabled ? frame.Target : null;
    var palette = target.HasValue ? _options.Appearance.ApplyTo(StatusbarPalette.ForWindow(target.Value.Handle)) : null;
    var dashboard = target.HasValue && (frame.HasConversation || frame.Slot.HasValue)
      ? _dashboard.Get(frame.Sample, _options, frame.Route) : null;
    if (dashboard == null) _dashboard.Clear();
    if (target.HasValue && frame.Slot is { } slot && dashboard != null)
    {
      if (_overlay == null || _overlay.IsDisposed) _overlay = new CodexStatusbarWindow();
      if (_shownRoute != frame.Route && _overlay.Visible) _overlay.DismissConversationDetails();
      _shownRoute = frame.Route;
      _overlay.Present(target.Value, slot, dashboard, _options.TransparentBackground, palette);
    }
    else if (_overlay?.Visible == true) _overlay.Hide();
    var summary = frame.Sample.Source == "当前会话" ? dashboard?.ReadoutSummary ?? "" : "";
    _changed(frame.Status, summary, StatusbarPreviewReading.From(frame.HasConversation ? dashboard : null, palette, _options.Enabled));
  }

  private void Stop()
  {
    var old = _session;
    _session = null;
    if (old != null) { try { old.Cancel(); } catch (ObjectDisposedException) { } }
    _overlay?.Dispose();
    _dashboard.Clear();
    _last = Idle("已关闭");
    _overlay = null;
  }

  private static StatusbarFrame Idle(string status) => new(null, null, new(new(), ""), status, 0, false);
  public void Dispose() { _disposed = true; Stop(); }

  private sealed record StatusbarFrame(StatusbarWindowTarget? Target, Rectangle? Slot, StatusbarSample Sample,
    string Status, int Route, bool HasConversation);
}
