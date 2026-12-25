using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal interface IManagerResourceSampler : IDisposable
{
  ManagerResourceReading Read(bool gpuOnly);
}

internal enum ResourceSamplingMode { Off, Visible, AdaptiveGpu }

// One worker owns one PDH query across hide/restore. A fresh query would
// discard the interval used to detect sustained GPU pressure.
internal sealed class ManagerResourceMonitor(Dispatcher dispatcher, Action<ManagerResourceReading> publish,
  Func<IManagerResourceSampler>? create = null) : IDisposable
{
  private volatile ResourceSamplingMode _mode;
  private CancellationTokenSource? _run;
  private SemaphoreSlim? _wake;
  private bool _disposed;
  internal bool Running => _run != null;
  internal ResourceSamplingMode Mode => _mode;

  internal static TimeSpan Interval(ResourceSamplingMode mode) =>
    TimeSpan.FromSeconds(mode == ResourceSamplingMode.AdaptiveGpu ? 6 : 3);

  internal void Update(bool enabled, bool visible, bool adaptiveVideo)
  {
    var next = !enabled ? ResourceSamplingMode.Off : visible ? ResourceSamplingMode.Visible :
      adaptiveVideo ? ResourceSamplingMode.AdaptiveGpu : ResourceSamplingMode.Off;
    if (_disposed || next == _mode) return;
    _mode = next;
    if (next == ResourceSamplingMode.Off) _run?.Cancel();
    else if (_run == null) Start();
    else if (next == ResourceSamplingMode.Visible && _wake is { CurrentCount: 0 }) _wake.Release();
  }

  private async void Start()
  {
    using var stop = new CancellationTokenSource();
    using var wake = new SemaphoreSlim(0, 1);
    _run = stop;
    _wake = wake;
    var token = stop.Token;
    try
    {
      await Task.Run(async () =>
      {
        using var sampler = create?.Invoke() ?? new ManagerResourceSampler();
        while (!token.IsCancellationRequested)
        {
          var demand = _mode;
          if (demand == ResourceSamplingMode.Off) break;
          var reading = sampler.Read(demand == ResourceSamplingMode.AdaptiveGpu);
          await dispatcher.InvokeAsync(() =>
          {
            // Do not publish a pending GPU-only sample to the restored card,
            // or a reading queued before an opt-out to a new session.
            if (!token.IsCancellationRequested && demand == _mode) publish(reading);
          }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
          await wake.WaitAsync(Interval(_mode), token).ConfigureAwait(false);
        }
      }, token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
    finally
    {
      if (!dispatcher.HasShutdownStarted)
      {
        try
        {
          await dispatcher.InvokeAsync(() =>
          {
            _run = null;
            _wake = null;
            if (!_disposed && _mode != ResourceSamplingMode.Off && token.IsCancellationRequested) Start();
          }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (dispatcher.HasShutdownStarted) { }
      }
    }
  }

  public void Dispose()
  {
    if (_disposed) return;
    Update(false, false, false);
    _disposed = true;
  }
}
