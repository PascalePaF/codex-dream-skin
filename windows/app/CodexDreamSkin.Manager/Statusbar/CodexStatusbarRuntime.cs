using System.Diagnostics;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

/// <summary>One background reader for the manager lifetime, started only when explicitly enabled.</summary>
internal sealed class CodexStatusbarRuntime : IDisposable
{
  private readonly Dispatcher _dispatcher;
  private readonly Action<string, string> _changed;
  private CancellationTokenSource? _session;
  private CodexStatusbarWindow? _overlay;
  private CodexStatusbarPreferences _options = new();
  private StatusbarFrame _last = new(null, new(new(), ""), "已关闭");
  private bool _disposed;

  internal CodexStatusbarRuntime(Dispatcher dispatcher, Action<string, string> changed)
  { _dispatcher = dispatcher; _changed = changed; }

  internal void Update(CodexStatusbarPreferences options)
  {
    if (_disposed) return;
    _options = options;
    if (!options.Enabled || !options.AnyMetric)
    {
      Stop();
      _last = new(null, new(new(), ""), options.Enabled ? "请选择显示指标" : "已关闭");
      Present(_last);
      return;
    }
    if (_session == null)
    {
      _last = new(null, new(new(), ""), "等待 Codex 窗口");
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
    CodexStatusbarSource? source = null;
    StatusbarFrame? previous = null;
    var sample = new StatusbarSample(new(), "");
    var clock = Stopwatch.StartNew();
    var nextRead = TimeSpan.Zero;
    var nextVisibilityCheck = TimeSpan.Zero;
    TimeSpan? hiddenSince = null;
    try
    {
      while (!token.IsCancellationRequested)
      {
        var target = foreground.Current();
        bool external = StandaloneRunning();
        string status;
        if (external || target == null)
        {
          status = external ? "独立版 CodexStatusbar 正在运行" : "切回 Codex 时显示";
          hiddenSince ??= clock.Elapsed;
          if (external || clock.Elapsed - hiddenSince >= TimeSpan.FromSeconds(6))
          {
            source?.Dispose();
            source = null;
            nextRead = TimeSpan.Zero;
          }
          target = null;
        }
        else
        {
          hiddenSince = null;
          if (clock.Elapsed >= nextRead)
          {
            nextRead = clock.Elapsed + TimeSpan.FromSeconds(1);
            try
            {
              source ??= new CodexStatusbarSource();
              sample = source.Read();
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
        var frame = new StatusbarFrame(target, sample, status);
        if (frame != previous || (target.HasValue && clock.Elapsed >= nextVisibilityCheck))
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
    var text = frame.Sample.Reading.Format(_options);
    if (_options.Enabled && frame.Target is { } target && _options.AnyMetric)
    {
      if (_overlay == null || _overlay.IsDisposed) _overlay = new CodexStatusbarWindow();
      var label = frame.Sample.Source == "最近的桌面会话" ? "最近 · " + text : text;
      _overlay.Present(target, label, _options.AtTop);
    }
    else if (_overlay?.Visible == true) _overlay.Hide();
    _changed(frame.Status, frame.Status.Contains("独立版", StringComparison.Ordinal) || !_options.Enabled ? "" : text);
  }

  private void Stop()
  {
    var old = _session;
    _session = null;
    if (old != null) { try { old.Cancel(); } catch (ObjectDisposedException) { } }
    _overlay?.Dispose();
    _overlay = null;
  }

  public void Dispose() { _disposed = true; Stop(); }
  private sealed record StatusbarFrame(StatusbarWindowTarget? Target, StatusbarSample Sample, string Status);
}
