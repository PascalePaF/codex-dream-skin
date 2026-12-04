using System.Windows;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerResourceStatus : System.Windows.Controls.UserControl, IDisposable
{
  private Window? _window;
  private CancellationTokenSource? _sampling;
  private bool _disposed;
  internal bool HasSamplingSession => _sampling is not null;

  public ManagerResourceStatus()
  {
    InitializeComponent();
    Present(default);
    Loaded += (_, _) =>
    {
      if (_disposed) return;
      _window = Window.GetWindow(this);
      if (_window is not null) _window.StateChanged += OnWindowStateChanged;
      UpdateSampling();
    };
    Unloaded += (_, _) =>
    {
      DetachWindow();
      _sampling?.Cancel();
    };
    IsVisibleChanged += (_, _) => UpdateSampling();
  }

  private void OnWindowStateChanged(object? sender, EventArgs args) => UpdateSampling();

  private void UpdateSampling()
  {
    if (_disposed || !IsLoaded || !IsVisible || _window is null || _window.WindowState == WindowState.Minimized)
    {
      if (_sampling is { IsCancellationRequested: false } sampling)
      {
        sampling.Cancel();
        Present(default);
      }
      return;
    }
    if (_sampling is null) RunWhileVisible();
  }

  private async void RunWhileVisible()
  {
    using var cancellation = new CancellationTokenSource();
    _sampling = cancellation;
    var token = cancellation.Token;
    try
    {
      await Task.Run(async () =>
      {
        using var sampler = new ManagerResourceSampler();
        while (!token.IsCancellationRequested)
        {
          var reading = sampler.Read();
          await Dispatcher.InvokeAsync(() => Present(reading), DispatcherPriority.Background, token).Task.ConfigureAwait(false);
          await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
      }, token);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested || Dispatcher.HasShutdownStarted) { }
    finally
    {
      if (!Dispatcher.HasShutdownStarted)
      {
        try
        {
          await Dispatcher.InvokeAsync(() =>
          {
            _sampling = null;
            if (token.IsCancellationRequested) UpdateSampling();
          }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
      }
    }
  }

  internal void Present(ManagerResourceReading sample)
  {
    CpuValue.Text = ManagerResourceReading.Percent(sample.Cpu);
    GpuValue.Text = ManagerResourceReading.Percent(sample.Gpu);
    MemoryValue.Text = sample.Memory;
    const string scope = "管理器及其直接启动的命令、渲染与守护进程。每 3 秒刷新。\n" +
      "CPU 按整机逻辑核心折算，GPU 取最繁忙引擎。— 表示尚无可用读数。\n";
    ToolTip = !sample.MemoryBytes.HasValue || sample.PrivateWorkingSet ? scope + "内存为专用工作集。" : scope + "内存为工作集合计，含共享页。";
  }

  private void DetachWindow()
  {
    if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
    _window = null;
  }

  public void Dispose()
  {
    _disposed = true;
    DetachWindow();
    _sampling?.Cancel();
  }
}
