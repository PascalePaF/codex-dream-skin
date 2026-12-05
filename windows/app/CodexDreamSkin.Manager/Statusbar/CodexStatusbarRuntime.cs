using System.Diagnostics;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

/// <summary>Runs only while explicitly enabled and reads the visible conversation on a worker.</summary>
internal sealed class CodexStatusbarRuntime : IDisposable
{
  private readonly Dispatcher _dispatcher;
  private readonly Action<string, string> _changed;
  private CancellationTokenSource? _session;
  private CodexStatusbarWindow? _overlay;
  private CodexStatusbarPreferences _options = new();
  private StatusbarFrame _last = Idle("已关闭");
  private int _shownRoute;
  private bool _disposed;

  internal CodexStatusbarRuntime(Dispatcher dispatcher, Action<string, string> changed)
  { _dispatcher = dispatcher; _changed = changed; }

  internal void Update(CodexStatusbarPreferences options)
  {
    if (_disposed) return;
    _options = options;
    if (!options.Enabled)
    {
      Stop();
      _last = Idle("已关闭");
    }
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
    try { await Task.Run(() => FollowAsync(token), token).ConfigureAwait(false); }
    catch (OperationCanceledException) when (token.IsCancellationRequested || _dispatcher.HasShutdownStarted) { }
    finally { session.Dispose(); }
  }

  private async Task FollowAsync(CancellationToken token)
  {
    var foreground = new StatusbarForeground();
    using var locator = new StatusbarComposerLocator(StatusbarVisibleConversation.ReadHeader);
    CodexStatusbarSource? source = null;
    Task<StatusbarSample>? pendingRead = null;
    int readingRoute = -1;
    StatusbarFrame? previous = null;
    var sample = new StatusbarSample(new(), "");
    var clock = Stopwatch.StartNew();
    var nextRead = TimeSpan.Zero;
    var nextVisibilityCheck = TimeSpan.Zero;
    TimeSpan? hiddenSince = null;
    string? previousTitle = null;
    var previousWindow = IntPtr.Zero;
    int route = 0;
    try
    {
      while (!token.IsCancellationRequested)
      {
        var target = foreground.Current();
        bool external = StandaloneRunning();
        if (external || target == null) locator.Reset();
        string? title = null;
        var slot = !external && target is { } active ? locator.Find(active, out title) : null;
        bool focused = target.HasValue && NativeWallpaperWindows.GetForegroundWindow() == target.Value.Handle;
        StatusbarSample? completed = null;
        if (pendingRead is { IsCompleted: true })
        {
          completed = await pendingRead.ConfigureAwait(false);
          pendingRead = null;
        }
        string status;
        if (slot == null || target == null)
        {
          status = external ? "独立版 CodexStatusbar 正在运行" :
            target == null || !focused ? "等待可见的 Codex 输入框" : "等待对话输入框工具栏的空位";
          hiddenSince ??= clock.Elapsed;
          // Hide immediately on a blocked toolbar, but keep its sampled numbers private
          // through a brief redraw. They are reused only after the exact owner and title
          // are both verified again; a changed or missing title resets them below.
          if (previousWindow != IntPtr.Zero && (external || target?.Handle != previousWindow ||
              clock.Elapsed - hiddenSince >= TimeSpan.FromSeconds(2)))
          {
            previousWindow = IntPtr.Zero;
            previousTitle = null;
            nextRead = TimeSpan.Zero;
            sample = new(new(), "");
            route++;
          }
          if (pendingRead == null && (external || clock.Elapsed - hiddenSince >= TimeSpan.FromSeconds(6)))
          {
            source?.Dispose();
            source = null;
          }
        }
        else
        {
          hiddenSince = null;
          if (previousTitle != title || previousWindow != target.Value.Handle)
          {
            previousTitle = title;
            previousWindow = target.Value.Handle;
            nextRead = TimeSpan.Zero;
            route++;
            sample = new(new(), "等待当前会话记录");
          }
          if (completed != null && readingRoute == route)
          {
            sample = completed;
            if (sample.Source == "会话记录暂不可用")
              nextRead = clock.Elapsed + TimeSpan.FromSeconds(4);
          }
          // One reader at a time. Disk/IPC work must not suspend visibility checks or
          // expire the toolbar, and a late result may never cross a window or chat change.
          if (!string.IsNullOrEmpty(title) && pendingRead == null && clock.Elapsed >= nextRead)
          {
            readingRoute = route;
            nextRead = clock.Elapsed + TimeSpan.FromMilliseconds(focused ? 900 : 1400);
            pendingRead = Task.Run(() =>
            {
              try
              {
                source ??= new CodexStatusbarSource();
                return source.ReadForHeader(title);
              }
              catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                  ArgumentException or NotSupportedException or System.Security.SecurityException)
              {
                return new StatusbarSample(new(), "会话记录暂不可用");
              }
            });
          }
          status = sample.Source;
        }
        var frame = new StatusbarFrame(target, slot, sample, status, route);
        if (frame != previous || (slot != null && clock.Elapsed >= nextVisibilityCheck))
        {
          await _dispatcher.InvokeAsync(() =>
          {
            if (!token.IsCancellationRequested && !_disposed) { _last = frame; Present(frame); }
          }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
          previous = frame;
          nextVisibilityCheck = clock.Elapsed + TimeSpan.FromMilliseconds(750);
        }
        bool brieflyHidden = focused && target?.Handle == previousWindow && hiddenSince.HasValue &&
          clock.Elapsed - hiddenSince.Value < TimeSpan.FromSeconds(2);
        await Task.Delay(brieflyHidden ? 110 : focused || slot.HasValue ? 320 : 1000, token).ConfigureAwait(false);
      }
    }
    finally
    {
      try { if (pendingRead != null) await pendingRead.ConfigureAwait(false); }
      finally { source?.Dispose(); }
    }
  }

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
    string summary = "";
    if (_options.Enabled && frame.Target is { } target && frame.Slot is { } slot)
    {
      if (_overlay == null || _overlay.IsDisposed) _overlay = new CodexStatusbarWindow();
      if (_shownRoute != frame.Route && _overlay.Visible) _overlay.DismissConversationDetails();
      _shownRoute = frame.Route;
      var dashboard = StatusbarDashboard.From(frame.Sample, _options);
      _overlay.Present(target, slot, dashboard);
      summary = "输出速度 " + dashboard.SpeedValue + " · 上下文缓存命中率 " + dashboard.CachedInputValue;
    }
    else if (_overlay?.Visible == true) _overlay.Hide();
    _changed(frame.Status, summary);
  }

  private void Stop()
  {
    var old = _session;
    _session = null;
    if (old != null) { try { old.Cancel(); } catch (ObjectDisposedException) { } }
    _overlay?.Dispose();
    _overlay = null;
  }

  private static StatusbarFrame Idle(string status) => new(null, null, new(new(), ""), status, 0);
  public void Dispose() { _disposed = true; Stop(); }

  private sealed record StatusbarFrame(StatusbarWindowTarget? Target, Rectangle? Slot, StatusbarSample Sample,
    string Status, int Route);
}
