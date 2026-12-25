using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Controls = System.Windows.Controls;

namespace CodexDreamSkin.Manager;

public partial class ManagerResourceStatus : Controls.UserControl, IDisposable
{
  private Window? _window;
  private readonly ManagerResourceMonitor _monitor;
  private ManagerViewModel? _owner;
  private bool _watchingContrast;
  private bool _disposed;
  private ResourceLoadLevel _cpuLevel;
  private ResourceLoadLevel _gpuLevel;
  private ResourceLoadLevel _memoryLevel;
  private (ResourceLoadLevel Cpu, ResourceLoadLevel Gpu, ResourceLoadLevel Memory, bool HighContrast)? _appliedBrushes;
  internal bool HasSamplingSession => _monitor.Running;
  internal ResourceSamplingMode SamplingMode => _monitor.Mode;

  public ManagerResourceStatus() : this(null) { }

  internal ManagerResourceStatus(Func<IManagerResourceSampler>? create)
  {
    _monitor = new ManagerResourceMonitor(Dispatcher, Present, create);
    InitializeComponent();
    Present(default);
    Loaded += (_, _) =>
    {
      if (_disposed) return;
      _window = Window.GetWindow(this);
      if (_window is not null) _window.StateChanged += OnWindowStateChanged;
      BindOwner(DataContext as ManagerViewModel);
      WatchContrast(true);
      ApplyLevelBrushes();
      UpdateSampling();
    };
    Unloaded += (_, _) =>
    {
      WatchContrast(false);
      DetachWindow();
      _monitor.Update(false, false, false);
      BindOwner(null);
    };
    IsVisibleChanged += (_, _) => UpdateSampling();
    DataContextChanged += (_, args) =>
    {
      if (_disposed || !IsLoaded) return;
      BindOwner(args.NewValue as ManagerViewModel);
      UpdateSampling();
    };
  }

  private void BindOwner(ManagerViewModel? owner)
  {
    if (ReferenceEquals(_owner, owner)) return;
    if (_owner != null) _owner.PropertyChanged -= OnOwnerChanged;
    _owner = owner;
    if (_owner != null) _owner.PropertyChanged += OnOwnerChanged;
  }

  private void OnOwnerChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (args.PropertyName is nameof(ManagerViewModel.ShowManagerResourceUsage) or nameof(ManagerViewModel.AdaptiveVideoPlaying))
      UpdateSampling();
  }

  private void OnWindowStateChanged(object? sender, EventArgs args) => UpdateSampling();

  private void WatchContrast(bool watch)
  {
    if (_watchingContrast == watch) return;
    _watchingContrast = watch;
    if (watch) SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    else SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
  }

  private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (_disposed || (!string.IsNullOrEmpty(args.PropertyName) && args.PropertyName != nameof(SystemParameters.HighContrast))) return;
    if (Dispatcher.CheckAccess()) ApplyLevelBrushes();
    else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ApplyLevelBrushes));
  }

  private void UpdateSampling()
  {
    if (_disposed) return;
    var previous = _monitor.Mode;
    var enabled = IsLoaded && _window != null && _owner?.ShowManagerResourceUsage != false;
    _monitor.Update(enabled, IsVisible && _window?.WindowState != WindowState.Minimized, _owner?.AdaptiveVideoPlaying == true);
    if (previous == _monitor.Mode) return;
    if (_monitor.Mode == ResourceSamplingMode.Off) _owner?.ObservePlaybackGpu(null);
    if (previous == ResourceSamplingMode.Visible) Render(default);
  }

  internal void Present(ManagerResourceReading sample)
  {
    if (_disposed) return;
    if (DataContext is ManagerViewModel owner) owner.ObservePlaybackGpu(sample.Gpu);
    if (_monitor.Mode != ResourceSamplingMode.AdaptiveGpu) Render(sample);
  }

  private void Render(ManagerResourceReading sample)
  {
    var cpuText = ManagerResourceReading.Percent(sample.Cpu);
    var gpuText = ManagerResourceReading.Percent(sample.Gpu);
    var memoryText = sample.Memory;
    CpuValue.Text = cpuText;
    GpuValue.Text = gpuText;
    MemoryValue.Text = memoryText;
    _cpuLevel = ManagerResourceLevel.ForPercent(sample.Cpu);
    _gpuLevel = ManagerResourceLevel.ForPercent(sample.Gpu);
    _memoryLevel = ManagerResourceLevel.ForMemory(sample.MemoryBytes);
    ApplyLevelBrushes();
    AutomationProperties.SetName(CpuValue, $"CPU {cpuText}，{LevelLabel(_cpuLevel)}");
    AutomationProperties.SetName(GpuValue, $"GPU {gpuText}，{LevelLabel(_gpuLevel)}");
    AutomationProperties.SetName(MemoryValue, $"内存 {memoryText}，{LevelLabel(_memoryLevel)}");
    const string scope = "管理器及其直接启动的命令、渲染与守护进程。每 3 秒刷新。\n" +
      "CPU 按整机逻辑核心折算，GPU 取最繁忙引擎。— 表示尚无可用读数。\n";
    var memoryScope = !sample.MemoryBytes.HasValue || sample.PrivateWorkingSet
      ? "内存为专用工作集。"
      : "内存为工作集合计，含共享页。";
    const string thresholds = "\n负载颜色：CPU / GPU 绿 <20% · 蓝 20%–50% · 橙 50%–80% · 红 ≥80%；" +
      "内存 绿 <512 MiB · 蓝 512 MiB–1 GiB · 橙 1–2 GiB · 红 ≥2 GiB。";
    var description = scope + memoryScope + thresholds;
    ToolTip = description;
    AutomationProperties.SetHelpText(this, description.Replace('\n', ' '));
  }

  private void ApplyLevelBrushes()
  {
    var highContrast = SystemParameters.HighContrast;
    var levels = (_cpuLevel, _gpuLevel, _memoryLevel, highContrast);
    if (_appliedBrushes == levels) return;
    _appliedBrushes = levels;
    CpuValue.SetResourceReference(Controls.TextBlock.ForegroundProperty, ResourceBrushKey(_cpuLevel, highContrast));
    GpuValue.SetResourceReference(Controls.TextBlock.ForegroundProperty, ResourceBrushKey(_gpuLevel, highContrast));
    MemoryValue.SetResourceReference(Controls.TextBlock.ForegroundProperty, ResourceBrushKey(_memoryLevel, highContrast));
  }

  internal static object ResourceBrushKey(ResourceLoadLevel level, bool highContrast) =>
    highContrast ? System.Windows.SystemColors.ControlTextBrushKey : level switch
    {
      ResourceLoadLevel.Normal => "ResourceNormalBrush",
      ResourceLoadLevel.Elevated => "ResourceElevatedBrush",
      ResourceLoadLevel.High => "ResourceHighBrush",
      ResourceLoadLevel.Critical => "ResourceCriticalBrush",
      _ => "TextBrush"
    };

  private static string LevelLabel(ResourceLoadLevel level) => level switch
  {
    ResourceLoadLevel.Normal => "低负载",
    ResourceLoadLevel.Elevated => "中等负载",
    ResourceLoadLevel.High => "较高负载",
    ResourceLoadLevel.Critical => "高负载",
    _ => "暂无读数"
  };

  private void DetachWindow()
  {
    if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
    _window = null;
  }

  public void Dispose()
  {
    _disposed = true;
    WatchContrast(false);
    DetachWindow();
    BindOwner(null);
    _monitor.Dispose();
  }
}
