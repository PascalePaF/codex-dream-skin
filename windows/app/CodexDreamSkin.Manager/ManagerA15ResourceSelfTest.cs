using System.Diagnostics;
using System.Globalization;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal static class ManagerA15ResourceSelfTest
{
  internal static void Run()
  {
    var report = new List<string>();
    try
    {
      var second = TimeSpan.FromSeconds(1);
      Require(ManagerResourceSampler.CpuPercent(0, second.Ticks, second, 8) == 12.5 &&
        ManagerResourceSampler.CpuPercent(10, 10, second, 8) == 0 &&
        ManagerResourceSampler.CpuPercent(20, 10, second, 8) is null &&
        ManagerResourceSampler.CpuPercent(null, 10, second, 8) is null &&
        ManagerResourceSampler.CpuPercent(0, 0, TimeSpan.Zero, 8) is null,
        "CPU must use the whole machine and distinguish an idle interval from an invalid one.");
      var owners = new HashSet<int> { 24, 51 };
      Dictionary<string, double> engines = new(StringComparer.OrdinalIgnoreCase);
      const string engine = "_luid_0x00000000_0x00012345_phys_0_eng_";
      ManagerGpuMeter.AddEngine(engines, owners, "pid_240" + engine + "0_engtype_3D", 99);
      ManagerGpuMeter.AddEngine(engines, owners, "pid_24" + engine + "0_engtype_3D", double.NaN);
      Require(ManagerGpuMeter.Busiest(engines) is null, "Missing or invalid GPU readings must not become zero.");
      ManagerGpuMeter.AddEngine(engines, owners, "pid_24" + engine + "0_engtype_3D", 0);
      Require(ManagerGpuMeter.Busiest(engines) == 0, "A valid idle GPU engine must report zero.");
      ManagerGpuMeter.AddEngine(engines, owners, "pid_24" + engine + "0_engtype_3D", 20);
      ManagerGpuMeter.AddEngine(engines, owners, "pid_51" + engine + "0_engtype_3D", 16);
      ManagerGpuMeter.AddEngine(engines, owners, "pid_24" + engine + "5_engtype_VideoDecode", 32);
      ManagerGpuMeter.AddEngine(engines, owners, "pid_24_luid_0x00000000_0x000abc00_phys_0_eng_0_engtype_3D", 35);
      Require(ManagerGpuMeter.Busiest(engines) == 36, "Same hardware engine must be combined across our PIDs, different engines kept separate.");
      Require(ManagerResourceReading.Percent(null) == "—" && ManagerResourceReading.Percent(0) == "0%" &&
        ManagerResourceReading.Percent(.01) == "<0.1%", "Unavailable, idle and very low measurements must remain distinguishable.");
      report.Add("PASS: normalized CPU intervals and per-adapter, per-engine GPU aggregation, PID exclusion, true zero, missing and sub-percent data.");

      using var child = new Process { StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        { Arguments = "/D /Q", UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true } };
      Require(child.Start(), "Could not start the test-owned child.");
      try
      {
        var before = ManagerResourceProcesses.Read();
        Require(before.Identities.ContainsKey(Environment.ProcessId) && !before.Identities.ContainsKey(child.Id),
          "An unregistered process must not be included.");
        Require(ManagerResourceProcesses.Track(child), "The test-owned child could not be tracked.");
        var during = ManagerResourceProcesses.Read();
        Require(during.CpuTicks >= before.CpuTicks && during.MemoryBytes > 0 &&
          during.Identities.TryGetValue(child.Id, out var birth) &&
          ManagerResourceProcesses.StillOwns(child.Id, birth) && !ManagerResourceProcesses.StillOwns(child.Id, birth + 1),
          "The live helper was not verified by both PID and creation time.");
        child.StandardInput.WriteLine("exit");
        child.StandardInput.Close();
        Require(child.WaitForExit(5000), "The test-owned child did not exit.");
        var retired = ManagerResourceProcesses.Read();
        Require(retired.CpuTicks >= before.CpuTicks + child.TotalProcessorTime.Ticks && !retired.Identities.ContainsKey(child.Id),
          "A short-lived helper lost cumulative CPU or remained active.");
      }
      finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); } }
      using (var sampler = new ManagerResourceSampler())
      {
        var first = sampler.Read();
        Require(first.Cpu is null && first.Gpu is null && first.MemoryBytes > 0, "First real sample needs memory immediately and validated intervals for rates.");
        var gpuOnly = ManagerResourceProcesses.Read(gpuOnly: true);
        Require(gpuOnly.CpuTicks == null && gpuOnly.MemoryBytes == null && gpuOnly.Identities.ContainsKey(Environment.ProcessId) &&
          sampler.Read(gpuOnly: true) is { Cpu: null, MemoryBytes: null } &&
          sampler.Read() is { Cpu: null, MemoryBytes: > 0 }, "Hidden GPU feedback must skip CPU and memory, then rebase CPU on restore.");
      }
      report.Add("PASS: read actual Windows process memory, tracked a single owned helper, rejected mismatched identity, accounted for exit, released sampler.");

      using var status = new ManagerResourceStatus();
      var theme = new ManagerTheme(false);
      theme.Register(status.Resources);
      status.Present(new(99.9, .01, 1023L * 1024 * 1024, true));
      foreach (var light in new[] { false, true })
      {
        theme.Apply(light);
        foreach (var width in new[] { 104, 172, 240 })
        {
          status.Measure(new Wpf.Size(width, double.PositiveInfinity));
          status.Arrange(new Wpf.Rect(0, 0, width, status.DesiredSize.Height)); status.UpdateLayout();
          var columns = (Controls.Primitives.UniformGrid)status.FindName("ResourceColumns");
          double? baseline = null;
          int column = 0;
          foreach (var id in new[] { "CpuValue", "GpuValue", "MemoryValue" })
          {
            var value = (Controls.TextBlock)status.FindName(id);
            var center = value.TranslatePoint(new Wpf.Point(value.ActualWidth / 2, value.FontFamily.Baseline * value.FontSize), columns);
            baseline ??= center.Y;
            Require(Math.Abs(center.X - columns.ActualWidth * (column++ + .5) / 3) <= 1 && Math.Abs(center.Y - baseline.Value) <= 1,
              "Resource cells must share an equal width, center alignment and text baseline at every sidebar width.");
            var formatted = new Media.FormattedText(value.Text, CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight,
              new Media.Typeface(value.FontFamily, value.FontStyle, value.FontWeight, value.FontStretch),
              value.FontSize, value.Foreground, Media.VisualTreeHelper.GetDpi(status).PixelsPerDip);
            Require(formatted.Width <= value.ActualWidth + 1 &&
              value.Foreground is Media.SolidColorBrush ink && ((Controls.Border)status.Content).Background is Media.SolidColorBrush surface &&
              Contrast(ink.Color, surface.Color) >= 4.5, "A resource reading was clipped or its foreground lost text contrast.");
          }
        }
      }
      status.Present(default);
      Require(((Controls.TextBlock)status.FindName("MemoryValue")).Text == "—", "Unavailable memory must display a dash.");
      report.Add("PASS: all three readings fit at 104/172/240 DIP in light and dark modes.");
      VerifyVisibility();
      report.Add("PASS: visible/hidden/minimized/restored/offscreen manager lifetime, rapid toggles and final sample disposal.");
    }
    finally { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a15-resources-self-test.log"), report); }
  }

  private static double Contrast(Media.Color ink, Media.Color surface)
  {
    static double Luminance(Media.Color color) => .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;
    double a = Luminance(ink), b = Luminance(surface);
    return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
  }

  private static void VerifyVisibility()
  {
    using var status = new ManagerResourceStatus();
    var window = new Wpf.Window { Width = 170, Height = 92, Left = -30000, Top = -30000, Content = status,
      WindowStartupLocation = Wpf.WindowStartupLocation.Manual, WindowStyle = Wpf.WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
    var value = (Controls.TextBlock)status.FindName("MemoryValue");
    var savedContext = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(null);
    try
    {
      window.Show();
      WaitUntil(() => value.Text != "—");
      status.Visibility = Wpf.Visibility.Collapsed;
      WaitUntil(() => !status.HasSamplingSession);
      status.Visibility = Wpf.Visibility.Visible;
      WaitUntil(() => value.Text != "—" && status.HasSamplingSession);
      window.Hide();
      WaitUntil(() => !status.HasSamplingSession);
      window.Show();
      window.WindowState = Wpf.WindowState.Minimized;
      WaitUntil(() => !status.HasSamplingSession);
      window.WindowState = Wpf.WindowState.Normal;
      window.Hide(); window.Show(); window.Hide(); window.Show();
      WaitUntil(() => value.Text != "—" && status.HasSamplingSession);
      status.Dispose();
      WaitUntil(() => !status.HasSamplingSession);
    }
    finally { window.Close(); SynchronizationContext.SetSynchronizationContext(savedContext); }
  }

  internal static void WaitUntil(Func<bool> condition)
  {
    var timeout = Stopwatch.StartNew();
    while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(12))
    {
      var frame = new System.Windows.Threading.DispatcherFrame();
      System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
        new Action(() => frame.Continue = false));
      System.Windows.Threading.Dispatcher.PushFrame(frame);
      Thread.Sleep(12);
    }
    Require(condition(), "Visibility change did not release or resume the sampler.");
  }

  private static void Require(bool value, string message)
  { if (!value) throw new InvalidOperationException("A15 resources: " + message); }
}
