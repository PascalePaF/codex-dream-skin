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
        var slot = !external && target is { } active ? locator.Find(active) : null;
        string status;
        if (slot == null || target == null)
        {
          status = external ? "独立版 CodexStatusbar 正在运行" :
            target == null ? "切回 Codex 时显示" : "正在等待输入框权限按钮右侧的空位";
          if (hiddenSince == null)
          {
            hiddenSince = clock.Elapsed;
            previousWindow = IntPtr.Zero;
            previousTitle = null;
            nextRead = TimeSpan.Zero;
            sample = new(new(), "");
            route++;
          }
          if (external || clock.Elapsed - hiddenSince >= TimeSpan.FromSeconds(6))
          {
            source?.Dispose();
            source = null;
          }
        }
        else
        {
          hiddenSince = null;
          var title = locator.VisibleConversationTitle;
          if (previousTitle != title || previousWindow != target.Value.Handle)
          {
            previousTitle = title;
            previousWindow = target.Value.Handle;
            nextRead = TimeSpan.Zero;
            route++;
          }
          if (clock.Elapsed >= nextRead)
          {
            nextRead = clock.Elapsed + TimeSpan.FromSeconds(1);
            try
            {
              source ??= new CodexStatusbarSource();
              sample = source.ReadForHeader(title);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
              sample = new(new(), "会话记录暂不可用");
              nextRead = clock.Elapsed + TimeSpan.FromSeconds(4);
            }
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
          nextVisibilityCheck = clock.Elapsed + TimeSpan.FromSeconds(2);
        }
        await Task.Delay(target.HasValue ? 350 : 1000, token).ConfigureAwait(false);
      }
    }
    finally { source?.Dispose(); }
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
      if (_shownRoute != frame.Route && _overlay.Visible) _overlay.Hide();
      _shownRoute = frame.Route;
      var dashboard = StatusbarDashboard.From(frame.Sample, _options);
      _overlay.Present(target, slot, dashboard);
      summary = "上下文窗口  " + dashboard.ContextValue + "      会话统计  " + dashboard.SpeedValue;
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
