using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

internal sealed record NativeWallpaperTarget(int ProcessId, long StartedUtcTicks,
  string Executable, long WindowHandle)
{
  [JsonIgnore] public IntPtr Handle => new(WindowHandle);
  [JsonIgnore] public bool IsPinned => NativeWallpaperWindows.IsTopMost(Handle);

  public static NativeWallpaperTarget Find(IReadOnlyCollection<string> executables)
  {
    if (executables.Count is < 1 or > 20) throw new InvalidOperationException("无法确认官方客户端的位置。");
    var paths = executables.Select(Path.GetFullPath).Where(IsOfficialPath)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (paths.Count == 0) throw new InvalidOperationException("未找到已验证的官方客户端。");
    var candidates = VisibleClients(paths.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase),
      path => paths.Contains(Path.GetFullPath(path)));
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    return candidates.OrderByDescending(target => target.Handle == foreground)
      .ThenByDescending(target => target.StartedUtcTicks).FirstOrDefault()
      ?? throw new WallpaperConnectionPendingException("请先打开并显示官方 ChatGPT 窗口，再选择壁纸。");
  }

  // Readiness only. Applying still requires Find with the verified client paths.
  internal static bool HasVisibleClient() => VisibleClients(new[] { "ChatGPT", "Codex" }, IsOfficialPath).Count != 0;

  private static List<NativeWallpaperTarget> VisibleClients(IEnumerable<string?> processNames, Func<string, bool> allowed)
  {
    var candidates = new List<NativeWallpaperTarget>();
    using var self = Process.GetCurrentProcess();
    foreach (var name in processNames)
    {
      foreach (var process in Process.GetProcessesByName(name))
      {
        using (process)
        {
          try
          {
            if (process.SessionId != self.SessionId || process.HasExited) continue;
            var path = process.MainModule?.FileName;
            var handle = process.MainWindowHandle;
            if (path is null || !allowed(path) || handle == IntPtr.Zero) continue;
            var target = new NativeWallpaperTarget(process.Id, process.StartTime.ToUniversalTime().Ticks,
              path, handle.ToInt64());
            if (target.IsVisible()) candidates.Add(target);
          }
          catch (Exception exception) when (exception is InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
      }
    }
    return candidates;
  }

  public bool Same(NativeWallpaperTarget other) => ProcessId == other.ProcessId &&
    StartedUtcTicks == other.StartedUtcTicks && WindowHandle == other.WindowHandle;

  public bool IsAlive()
  {
    if (!NativeWallpaperWindows.IsWindow(Handle) ||
        NativeWallpaperWindows.GetWindowThreadProcessId(Handle, out var owner) == 0 || owner != ProcessId)
      return false;
    try
    {
      using var process = Process.GetProcessById(ProcessId);
      return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == StartedUtcTicks &&
        string.Equals(process.MainModule?.FileName, Executable, StringComparison.OrdinalIgnoreCase);
    }
    catch { return false; }
  }

  public bool IsVisible() => IsAlive() && HasVisibleWindow();

  internal bool HasVisibleWindow() => NativeWallpaperWindows.IsWindowVisible(Handle) &&
    !NativeWallpaperWindows.IsIconic(Handle) &&
    NativeWallpaperWindows.DwmGetWindowAttribute(Handle, 14, out var cloaked, 4) == 0 && cloaked == 0;

  public Rectangle GetClientBounds(bool requireVisible)
  {
    if (!IsAlive() || (requireVisible && !HasVisibleWindow()))
      throw new WallpaperConnectionPendingException("ChatGPT 窗口已关闭、最小化或隐藏，壁纸没有应用。");
    return TryGetClientBounds(out var bounds) ? bounds :
      throw new InvalidOperationException("无法读取客户端窗口的显示范围。");
  }

  internal bool TryGetClientBounds(out Rectangle bounds)
  {
    bounds = Rectangle.Empty;
    var origin = Point.Empty;
    if (!NativeWallpaperWindows.GetClientRect(Handle, out var client) ||
        !NativeWallpaperWindows.ClientToScreen(Handle, ref origin) ||
        client.Right < 100 || client.Bottom < 100 || client.Right > 32768 || client.Bottom > 32768)
      return false;
    bounds = new Rectangle(origin.X, origin.Y, client.Right, client.Bottom);
    return true;
  }

  internal static bool IsOfficialPath(string path)
  {
    try
    {
      var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\";
      var full = Path.GetFullPath(path);
      if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
      var components = full[root.Length..].Split('\\');
      return components.Length == 3 && components[0].StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
        components[1].Equals("app", StringComparison.OrdinalIgnoreCase) &&
        (components[2].Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
          components[2].Equals("Codex.exe", StringComparison.OrdinalIgnoreCase));
    }
    catch { return false; }
  }
}

internal sealed class NativeOpacityLease : IDisposable
{
  private const string GuardArgument = "--wallpaper-opacity-guard";
  private const long LayeredStyle = 0x00080000;
  private readonly Snapshot _snapshot;
  private readonly Process _guard;
  private byte _alpha;
  private bool _applied;
  private bool _layerInitializationPending;
  private bool _borderAttempted;
  private bool _borderRequested;
  private bool _borderApplied;
  private bool _disposed;

  private NativeOpacityLease(Snapshot snapshot, Process guard)
  {
    _snapshot = snapshot;
    _guard = guard;
    _alpha = snapshot.ExpectedAlpha;
  }

  public static NativeOpacityLease Create(NativeWallpaperTarget target, byte alpha) => CreateCore(target, alpha, false);

  // The native diagnostic owns this explicitly marked window in this same
  // manager executable. This never widens the official-client allowlist.
  internal static NativeOpacityLease CreateForDiagnosticWindow(NativeWallpaperTarget target, byte alpha) =>
    CreateCore(target, alpha, true);

  private static NativeOpacityLease CreateCore(NativeWallpaperTarget target, byte alpha, bool diagnostic)
  {
    if (!target.IsAlive()) throw new InvalidOperationException("客户端窗口已经关闭。");
    if (diagnostic ? !NativeDwmBorder.IsDiagnosticTarget(target) : !NativeWallpaperTarget.IsOfficialPath(target.Executable))
      throw new InvalidOperationException("窗口身份不符合壁纸恢复策略。");
    var wasLayered = (NativeWallpaperWindows.GetWindowLongPtr(target.Handle, -20).ToInt64() & LayeredStyle) != 0;
    uint key = 0, flags = 2;
    byte originalAlpha = 255;
    if (wasLayered && (!NativeWallpaperWindows.GetLayeredWindowAttributes(target.Handle,
          out key, out originalAlpha, out flags) || flags is < 1 or > 3))
      throw new InvalidOperationException("客户端正在使用其他透明效果，无法安全保存原显示状态。");
    using var parent = Process.GetCurrentProcess();
    var snapshot = new Snapshot
    {
      ParentProcessId = parent.Id,
      ParentStartedUtcTicks = parent.StartTime.ToUniversalTime().Ticks,
      Target = target,
      WasLayered = wasLayered,
      OriginalKey = key,
      OriginalAlpha = originalAlpha,
      OriginalFlags = flags,
      ExpectedAlpha = alpha,
      DiagnosticWindow = diagnostic,
    };
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法找到窗口恢复程序。");
    var start = new ProcessStartInfo
    {
      FileName = executable,
      UseShellExecute = false,
      CreateNoWindow = true,
      WindowStyle = ProcessWindowStyle.Hidden,
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
    };
    start.ArgumentList.Add(GuardArgument);
    start.ArgumentList.Add(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
    var guard = new Process { StartInfo = start };
    try
    {
      if (!guard.Start()) throw new InvalidOperationException("窗口恢复程序未能启动。");
      ManagerResourceProcesses.Track(guard);
      var ready = guard.StandardOutput.ReadLineAsync();
      if (!ready.Wait(TimeSpan.FromSeconds(8)) || ready.Result != "READY")
        throw new InvalidOperationException("窗口恢复程序未就绪，客户端显示状态保持原样。");
      return new NativeOpacityLease(snapshot, guard);
    }
    catch
    {
      try { if (!guard.HasExited) guard.Kill(); } catch { }
      guard.Dispose();
      throw;
    }
  }

  public bool IsManaged => !_disposed && _applied && MatchesManaged(_snapshot, _alpha, _alpha);
  internal bool BorderSuppressed => !_disposed && _borderApplied;
  internal int GuardProcessId => _guard.Id;

  public void SetAlpha(byte alpha)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);
    // The complete byte range is intentional. 100% reveal is real alpha 0,
    // including Windows' documented mouse hit-test transparency at zero.
    if (!_snapshot.Target.IsAlive()) throw new InvalidOperationException("客户端窗口已经关闭。");
    if (_applied && !IsManaged)
      throw new InvalidOperationException("客户端透明设置已被其他操作改变，请重新选择壁纸。");
    if (!_applied && !OriginalStateStillMatches(_snapshot))
      throw new InvalidOperationException("等待应用期间客户端透明设置发生变化，请重新点击应用。");
    if (_guard.HasExited) throw new InvalidOperationException("窗口恢复程序已退出，未更改透明度。");
    var previousAlpha = _alpha;
    var previouslyApplied = _applied;
    _guard.StandardInput.WriteLine("ALPHA " + alpha);
    _guard.StandardInput.Flush();
    try
    {
      var style = NativeWallpaperWindows.GetWindowLongPtr(_snapshot.Target.Handle, -20).ToInt64();
      if ((style & LayeredStyle) == 0)
      {
        if (!_snapshot.WasLayered)
        {
          // Flush the intent before adding the bit. If this process ends
          // between SetWindowLongPtr and SLA, the guard must undo that bit too.
          _guard.StandardInput.WriteLine("LAYER");
          _guard.StandardInput.Flush();
          _layerInitializationPending = true;
        }
        NativeWallpaperWindows.SetWindowLongPtr(_snapshot.Target.Handle, -20, new IntPtr(style | LayeredStyle));
        if ((NativeWallpaperWindows.GetWindowLongPtr(_snapshot.Target.Handle, -20).ToInt64() & LayeredStyle) == 0)
          throw new InvalidOperationException("Windows 未允许设置整窗透明度。");
      }
      var written = NativeWallpaperWindows.SetLayeredWindowAttributes(_snapshot.Target.Handle,
        _snapshot.OriginalKey, alpha, _snapshot.OriginalFlags | 2);
      if (written)
      {
        // A successful native write needs recovery even if verification or
        // the guard notification fails immediately afterwards.
        _alpha = alpha;
        _applied = true;
      }
      if (!written || !MatchesManaged(_snapshot, alpha, alpha))
        throw new InvalidOperationException("Windows 未能应用整窗透明度。");
      if (_layerInitializationPending)
      {
        _guard.StandardInput.WriteLine("APPLIED");
        _guard.StandardInput.Flush();
        _layerInitializationPending = false;
      }
    }
    catch
    {
      if (_snapshot.Target.IsAlive())
      {
        if (!previouslyApplied)
        {
          if (!ShouldRestoreOwnedState(_applied, _layerInitializationPending) ||
              Restore(_snapshot, _alpha, _alpha, _layerInitializationPending))
          {
            _applied = false;
            _layerInitializationPending = false;
          }
        }
        else if (IsManaged)
        {
          // Preserve an already displayed wallpaper when an update fails,
          // and keep recovery's last two alphas aligned with this rollback.
          try
          {
            _guard.StandardInput.WriteLine("ALPHA " + previousAlpha);
            _guard.StandardInput.Flush();
          }
          catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
          if (NativeWallpaperWindows.SetLayeredWindowAttributes(_snapshot.Target.Handle,
                _snapshot.OriginalKey, previousAlpha, _snapshot.OriginalFlags | 2) &&
              MatchesManaged(_snapshot, previousAlpha, previousAlpha))
            _alpha = previousAlpha;
        }
      }
      throw;
    }
    TrySuppressBorder();
  }

  private void TrySuppressBorder()
  {
    if (_borderAttempted || !NativeDwmBorder.IsSupported) return;
    _borderAttempted = true;
    try
    {
      // DWM provides a setter but no getter for BORDER_COLOR. Recovery is
      // explicitly to COLOR_DEFAULT, not a claim to preserve another tool's
      // unknown custom border color. Flush intent before the optional write.
      _guard.StandardInput.WriteLine("BORDER");
      _guard.StandardInput.Flush();
      _borderRequested = true;
      if (NativeDwmBorder.TrySuppress(_snapshot.Target.Handle)) _borderApplied = true;
      else
      {
        _borderRequested = false;
        _guard.StandardInput.WriteLine("BORDER-CANCEL");
        _guard.StandardInput.Flush();
      }
    }
    catch (Exception error) when (error is IOException or InvalidOperationException)
    {
      // Border support is optional. A flushed intent still lets the guard
      // reset the border if a successful native write preceded pipe failure.
    }
  }

  public void Dispose()
  {
    if (_disposed) return;
    var ownedState = ShouldRestoreOwnedState(_applied, _layerInitializationPending);
    var borderResetFailed = false;
    var restored = !ownedState || Restore(_snapshot, _alpha, _alpha, _layerInitializationPending,
      _borderRequested, out borderResetFailed);
    try
    {
      if (!_guard.HasExited)
      {
        // An uncommitted candidate can share the same target and alpha with
        // a newer lease. It has nothing to restore, including in its guard.
        _guard.StandardInput.WriteLine(ownedState ? "STOP" : "DISCARD");
        _guard.StandardInput.Flush();
        _guard.StandardInput.Close();
        if (_guard.WaitForExit(2500) && _guard.ExitCode == 0 && !borderResetFailed) restored = true;
      }
    }
    catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
    finally { _guard.Dispose(); _disposed = true; }
    if (!restored) throw new InvalidOperationException("Windows 暂未完全恢复客户端显示状态，请重新打开壁纸管理器检查。");
  }

  internal static bool TryRunGuard(string[] args, out int exitCode)
  {
    exitCode = 0;
    if (args.Length == 0 || args[0] != GuardArgument) return false;
    exitCode = 1;
    try
    {
      if (args.Length != 2 || args[1].Length > 8192) return true;
      var snapshot = JsonSerializer.Deserialize<Snapshot>(Convert.FromBase64String(args[1]));
      if (snapshot is null || snapshot.Schema != 1 || snapshot.ParentProcessId <= 0 ||
          snapshot.ParentProcessId == Environment.ProcessId || snapshot.Target is null ||
          snapshot.Target.ProcessId <= 0 || snapshot.Target.WindowHandle == 0 ||
          (snapshot.DiagnosticWindow ? !NativeDwmBorder.IsDiagnosticTarget(snapshot.Target) :
            !NativeWallpaperTarget.IsOfficialPath(snapshot.Target.Executable)) ||
          snapshot.OriginalFlags is < 1 or > 3 || snapshot.OriginalKey > 0x00ffffff) return true;
      using var parent = Process.GetProcessById(snapshot.ParentProcessId);
      if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != snapshot.ParentStartedUtcTicks ||
          !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
          !snapshot.Target.IsAlive()) return true;

      Console.Out.WriteLine("READY");
      Console.Out.Flush();
      var current = snapshot.ExpectedAlpha;
      var previous = current;
      var alphaRequested = false;
      var discarded = false;
      var layerInitializationPending = false;
      var borderRequested = false;
      var line = ReadGuardCommandAsync();
      try
      {
        while (true)
        {
          var parentExited = parent.WaitForExit(150);
          if (!line.IsCompleted && !parentExited) continue;
          // ALPHA is flushed before changing the real window. Drain those
          // already-written commands after an abrupt parent exit as well;
          // otherwise a last-moment slider update could evade restoration.
          if (parentExited && !line.Wait(TimeSpan.FromSeconds(1))) break;
          var command = line.GetAwaiter().GetResult();
          if (command is null || command == "STOP") break;
          if (command == "DISCARD") { discarded = true; break; }
          if (command is "BORDER" or "BORDER-CANCEL")
          {
            if (!alphaRequested || layerInitializationPending) break;
            borderRequested = command == "BORDER";
            line = ReadGuardCommandAsync();
            continue;
          }
          if (command == "LAYER")
          {
            if (!alphaRequested || snapshot.WasLayered || layerInitializationPending) break;
            layerInitializationPending = true;
            line = ReadGuardCommandAsync();
            continue;
          }
          if (command == "APPLIED")
          {
            if (!layerInitializationPending) break;
            layerInitializationPending = false;
            line = ReadGuardCommandAsync();
            continue;
          }
          if (!command.StartsWith("ALPHA ", StringComparison.Ordinal) ||
              !byte.TryParse(command.AsSpan(6), out var next))
            break;
          previous = current;
          current = next;
          alphaRequested = true;
          line = ReadGuardCommandAsync();
        }
      }
      finally
      {
        // Parent termination closes its anonymous input pipe. Only the exact
        // registered-window identity and our last alpha values may be restored.
        if (!ShouldRestoreGuardState(alphaRequested, discarded)) exitCode = 0;
        else for (var attempt = 0; attempt < 5; attempt++)
        {
          if (Restore(snapshot, current, previous, layerInitializationPending, borderRequested, out var borderResetFailed))
          { exitCode = 0; break; }
          // Always restore opacity even if the optional border reset fails.
          // Do not turn that failure into a false success on the next pass
          // after our alpha has already been relinquished.
          if (borderResetFailed) break;
          Thread.Sleep(100);
        }
      }
    }
    catch { exitCode = 1; }
    return true;
  }

  private static async Task<string?> ReadGuardCommandAsync()
  {
    var buffer = new char[1];
    var line = new System.Text.StringBuilder(16);
    while (line.Length < 32)
    {
      if (await Console.In.ReadAsync(buffer.AsMemory(0, 1)) == 0) return null;
      if (buffer[0] == '\n') return line.ToString().TrimEnd('\r');
      line.Append(buffer[0]);
    }
    throw new IOException("Invalid wallpaper guard command.");
  }

  private static bool MatchesManaged(Snapshot snapshot, byte alpha, byte previous)
  {
    return snapshot.Target.IsAlive() &&
      (NativeWallpaperWindows.GetWindowLongPtr(snapshot.Target.Handle, -20).ToInt64() & LayeredStyle) != 0 &&
      NativeWallpaperWindows.GetLayeredWindowAttributes(snapshot.Target.Handle, out var key, out var current, out var flags) &&
      flags == (snapshot.OriginalFlags | 2) && (current == alpha || current == previous) &&
      ((flags & 1) == 0 || key == snapshot.OriginalKey);
  }

  internal static bool ShouldRestoreOwnedState(bool applied, bool layerInitializationPending) =>
    applied || layerInitializationPending;

  internal static bool ShouldRestoreGuardState(bool alphaRequested, bool discarded) =>
    alphaRequested && !discarded;

  private static bool OriginalStateStillMatches(Snapshot snapshot)
  {
    var layered = (NativeWallpaperWindows.GetWindowLongPtr(snapshot.Target.Handle, -20).ToInt64() & LayeredStyle) != 0;
    uint key = 0, flags = 0;
    byte alpha = 0;
    var readable = layered && NativeWallpaperWindows.GetLayeredWindowAttributes(snapshot.Target.Handle,
      out key, out alpha, out flags);
    return CanBeginOpacityMutation(snapshot.WasLayered, snapshot.OriginalKey, snapshot.OriginalAlpha,
      snapshot.OriginalFlags, layered, readable, key, alpha, flags);
  }

  internal static bool CanBeginOpacityMutation(bool originallyLayered, uint originalKey, byte originalAlpha,
    uint originalFlags, bool currentlyLayered, bool attributesReadable, uint key, byte alpha, uint flags) =>
    originallyLayered == currentlyLayered && (!originallyLayered ||
      (attributesReadable && originalFlags is >= 1 and <= 3 && flags == originalFlags &&
       alpha == originalAlpha && ((originalFlags & 1) == 0 || key == originalKey)));

  // A readable alpha/flags pair may belong to another tool and is never this
  // half-initialized state. Only a recorded, unfinished addition is eligible.
  internal static bool ShouldRemoveUninitializedLayer(bool originallyLayered,
    bool initializationPending, long currentStyle, bool attributesReadable) =>
    !originallyLayered && initializationPending &&
    (currentStyle & LayeredStyle) != 0 && !attributesReadable;

  private static bool Restore(Snapshot snapshot, byte alpha, byte previous,
    bool layerInitializationPending) => Restore(snapshot, alpha, previous, layerInitializationPending,
      false, out _);

  private static bool Restore(Snapshot snapshot, byte alpha, byte previous,
    bool layerInitializationPending, bool borderRequested, out bool borderResetFailed)
  {
    borderResetFailed = false;
    var managed = MatchesManaged(snapshot, alpha, previous);
    if (NativeDwmBorder.ShouldReset(borderRequested, snapshot.Target.IsAlive(), managed))
      borderResetFailed = !NativeDwmBorder.TryRestoreDefault(snapshot.Target.Handle);
    // Closed/replaced windows and newer external transparency edits are not ours.
    if (!managed)
    {
      if (!snapshot.Target.IsAlive()) return true;
      var currentStyle = NativeWallpaperWindows.GetWindowLongPtr(snapshot.Target.Handle, -20).ToInt64();
      var attributesReadable = NativeWallpaperWindows.GetLayeredWindowAttributes(snapshot.Target.Handle,
        out _, out _, out _);
      if (!ShouldRemoveUninitializedLayer(snapshot.WasLayered, layerInitializationPending,
          currentStyle, attributesReadable)) return true;
    }
    if (snapshot.WasLayered)
    {
      return NativeWallpaperWindows.SetLayeredWindowAttributes(snapshot.Target.Handle,
        snapshot.OriginalKey, snapshot.OriginalAlpha, snapshot.OriginalFlags) &&
        NativeWallpaperWindows.GetLayeredWindowAttributes(snapshot.Target.Handle, out var key, out var restored, out var flags) &&
        restored == snapshot.OriginalAlpha && flags == snapshot.OriginalFlags &&
        ((flags & 1) == 0 || key == snapshot.OriginalKey) && !borderResetFailed;
    }
    var style = NativeWallpaperWindows.GetWindowLongPtr(snapshot.Target.Handle, -20).ToInt64();
    NativeWallpaperWindows.SetWindowLongPtr(snapshot.Target.Handle, -20, new IntPtr(style & ~LayeredStyle));
    return (NativeWallpaperWindows.GetWindowLongPtr(snapshot.Target.Handle, -20).ToInt64() & LayeredStyle) == 0 &&
      !borderResetFailed;
  }

  private sealed class Snapshot
  {
    public int Schema { get; set; } = 1;
    public int ParentProcessId { get; set; }
    public long ParentStartedUtcTicks { get; set; }
    public NativeWallpaperTarget Target { get; set; } = null!;
    public bool WasLayered { get; set; }
    public uint OriginalKey { get; set; }
    public byte OriginalAlpha { get; set; }
    public uint OriginalFlags { get; set; }
    public byte ExpectedAlpha { get; set; }
    public bool DiagnosticWindow { get; set; }
  }
}

internal static class NativeDwmBorder
{
  internal const uint None = 0xfffffffe;
  internal const uint Default = 0xffffffff;
  internal const string DiagnosticProperty = "codex dream skin private border fixture";
  internal static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

  internal static bool ShouldReset(bool requested, bool targetAlive, bool managedOpacity) =>
    requested && targetAlive && managedOpacity;

  internal static bool TrySuppress(IntPtr handle) => TrySet(handle, None);
  internal static bool TryRestoreDefault(IntPtr handle) => TrySet(handle, Default);
  internal static bool TrySet(IntPtr handle, uint color)
  {
    if (!IsSupported || handle == IntPtr.Zero) return false;
    try { return NativeWallpaperWindows.DwmSetWindowAttribute(handle, 34, ref color, sizeof(uint)) == 0; }
    catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return false; }
  }

  internal static bool IsDiagnosticTarget(NativeWallpaperTarget target)
  {
    if (!target.IsAlive() || !string.Equals(target.Executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
        NativeWallpaperWindows.GetProp(target.Handle, DiagnosticProperty).ToInt64() != target.ProcessId) return false;
    try
    {
      using var targetProcess = Process.GetProcessById(target.ProcessId);
      using var current = Process.GetCurrentProcess();
      return targetProcess.SessionId == current.SessionId;
    }
    catch { return false; }
  }
}

internal static class NativeWallpaperWindows
{
  [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr handle);
  [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr handle);
  [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr handle);
  [DllImport("user32.dll")] internal static extern bool IsZoomed(IntPtr handle);
  [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
  [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr handle, out Rect rectangle);
  [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr handle, ref Point point);
  [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr handle, uint command);
  [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr handle);
  [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr handle,
    IntPtr insertAfter, int x, int y, int width, int height, uint flags);
  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);
  [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] internal static extern IntPtr SetWindowLongPtr(IntPtr handle, int index, IntPtr value);
  [DllImport("user32.dll", SetLastError = true)] internal static extern bool GetLayeredWindowAttributes(IntPtr handle,
    out uint key, out byte alpha, out uint flags);
  [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetLayeredWindowAttributes(IntPtr handle,
    uint key, byte alpha, uint flags);
  [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);
  [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref uint value, int size);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetProp(IntPtr handle, string name);
  internal static bool IsTopMost(IntPtr handle) => (GetWindowLongPtr(handle, -20).ToInt64() & 8) != 0;
}
