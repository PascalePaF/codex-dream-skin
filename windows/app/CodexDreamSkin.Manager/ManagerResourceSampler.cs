using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

internal readonly record struct ManagerResourceReading(double? Cpu, double? Gpu, long? MemoryBytes, bool PrivateWorkingSet)
{
  internal static string Percent(double? value) => value switch
  {
    null => "—",
    > 0 and < 0.1 => "<0.1%",
    _ => value.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%",
  };

  internal string Memory => MemoryBytes switch
  {
    null => "—",
    >= 1024L * 1024 * 1024 => (MemoryBytes.Value / (1024d * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " GiB",
    _ => (MemoryBytes.Value / (1024d * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MiB",
  };
}

internal sealed class ManagerResourceSampler : IManagerResourceSampler
{
  private readonly ManagerGpuMeter _gpu = new();
  private readonly uint _processors = GetActiveProcessorCount(0xffff);
  private long? _previousCpu;
  private long _previousTimestamp;

  public ManagerResourceReading Read(bool gpuOnly = false)
  {
    var totals = ManagerResourceProcesses.Read(gpuOnly);
    if (gpuOnly)
    {
      _previousCpu = null;
      return new(null, _gpu.Read(totals.Identities), null, false);
    }
    var timestamp = Stopwatch.GetTimestamp();
    var elapsed = Stopwatch.GetElapsedTime(_previousTimestamp, timestamp);
    var cpu = CpuPercent(_previousCpu, totals.CpuTicks, elapsed, _processors);
    _previousTimestamp = timestamp;
    _previousCpu = totals.CpuTicks;
    return new(cpu, _gpu.Read(totals.Identities), totals.MemoryBytes, totals.PrivateWorkingSet);
  }

  internal static double? CpuPercent(long? before, long? after, TimeSpan elapsed, uint processors) =>
    before.HasValue && after.HasValue && after >= before && elapsed.Ticks > 0 && processors > 0
      ? Math.Clamp(100d * (after.Value - before.Value) / elapsed.Ticks / processors, 0, 100)
      : null;

  public void Dispose() => _gpu.Dispose();

  [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort groupNumber);
}

// Keep read-only handles to helpers explicitly launched by this manager. Discovery by process name
// or ancestry would also count unrelated workloads, especially an already-running Wallpaper Engine.
internal static class ManagerResourceProcesses
{
  internal sealed record Totals(long? CpuTicks, long? MemoryBytes, bool PrivateWorkingSet, Dictionary<int, long> Identities);
  private static readonly nint Current = new(-1);
  private static readonly object Gate = new();
  private static readonly HashSet<Child> Children = new();
  private static long _finishedCpuTicks;

  internal static bool Track(Process process)
  {
    try
    {
      var id = process.Id;
      const uint queryAndRead = 0x00100410; // SYNCHRONIZE | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
      if (!DuplicateHandle(Current, process.SafeHandle, Current, out var handle, queryAndRead, false, 0))
      {
        handle.Dispose();
        return false;
      }
      var child = new Child(id, handle);
      lock (Gate)
      {
        try { child.WatchExit(); Children.Add(child); }
        catch { child.Dispose(); throw; }
      }
      return true;
    }
    catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
    { return false; }
  }

  // Observe the actual process lifetime, including a helper that outlives the initiating command.
  // The wait runs once on exit and also retires short commands between UI samples or while hidden.
  private sealed class Child : WaitHandle
  {
    internal readonly int Id;
    private RegisteredWaitHandle? _exit;
    internal Child(int id, SafeWaitHandle handle) { Id = id; SafeWaitHandle = handle; }
    internal nint NativeHandle => SafeWaitHandle.DangerousGetHandle();
    internal void WatchExit() => _exit = ThreadPool.RegisterWaitForSingleObject(this,
      static (state, _) => ((Child)state!).OnExit(), this, Timeout.Infinite, executeOnlyOnce: true);

    private void OnExit()
    {
      lock (Gate)
      {
        if (!Children.Remove(this)) return;
        if (ReadCpu(NativeHandle, out _, out var cpu)) _finishedCpuTicks += cpu;
        _exit?.Unregister(null);
        Dispose();
      }
    }
  }

  internal static Totals Read(bool gpuOnly = false)
  {
    lock (Gate)
    {
      long? cpu = _finishedCpuTicks, privateResident = 0, resident = 0;
      Dictionary<int, long> identities = new();
      void Include(int id, nint handle, bool running)
      {
        var hasCpu = ReadCpu(handle, out var birth, out var ticks);
        // GetProcessTimes supplies the creation time needed to reject reused
        // PIDs. Skip the CPU totals and working-set probes in the tray.
        if (!gpuOnly) cpu += hasCpu ? ticks : null;
        if (!running) return;
        if (hasCpu) identities[id] = birth;
        if (gpuOnly) return;
        var memory = ReadMemory(handle);
        resident += memory.WorkingSet;
        privateResident += memory.PrivateWorkingSet;
      }
      Include(Environment.ProcessId, Current, true);
      foreach (var child in Children)
      {
        var handle = child.NativeHandle;
        Include(child.Id, handle, WaitForSingleObject(handle, 0) == 0x102); // WAIT_TIMEOUT: still running
      }
      return gpuOnly ? new(null, null, false, identities) : new(cpu, privateResident ?? resident, privateResident.HasValue, identities);
    }
  }

  // Check the same creation time after the GPU query in case a short-lived helper exited during collection.
  internal static bool StillOwns(int id, long birth)
  {
    if (id == Environment.ProcessId) return true;
    lock (Gate)
    {
      foreach (var child in Children)
      {
        if (child.Id != id) continue;
        var handle = child.NativeHandle;
        return WaitForSingleObject(handle, 0) == 0x102 && ReadCpu(handle, out var actual, out _) && actual == birth;
      }
    }
    return false;
  }

  private static bool ReadCpu(nint handle, out long birth, out long ticks)
  {
    var ok = GetProcessTimes(handle, out birth, out _, out var kernel, out var user);
    ticks = kernel + user;
    return ok;
  }

  private static readonly uint ExtendedSize = (uint)Marshal.SizeOf<MemoryCounters>();
  private static readonly uint BasicSize = (uint)Marshal.OffsetOf<MemoryCounters>(nameof(MemoryCounters.PrivateWorkingSet)).ToInt32();
  private static (long? WorkingSet, long? PrivateWorkingSet) ReadMemory(nint handle)
  {
    // Older versions implement PROCESS_MEMORY_COUNTERS_EX only, and some leave trailing fields untouched.
    var counters = new MemoryCounters { Size = ExtendedSize, PrivateWorkingSet = nuint.MaxValue };
    if (GetProcessMemoryInfo(handle, ref counters, ExtendedSize))
    {
      long? privateWorkingSet = counters.Size >= ExtendedSize && counters.PrivateWorkingSet <= counters.WorkingSet &&
        (counters.PrivateWorkingSet > 0 || counters.WorkingSet == 0)
        ? (long)counters.PrivateWorkingSet : null;
      return ((long)counters.WorkingSet, privateWorkingSet);
    }
    counters.Size = BasicSize;
    return GetProcessMemoryInfo(handle, ref counters, BasicSize) ? ((long)counters.WorkingSet, null) : (null, null);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct MemoryCounters
  {
    internal uint Size, PageFaults;
    internal nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged;
    internal nuint PageFile, PeakPageFile, PrivateUsage, PrivateWorkingSet;
    internal ulong SharedCommit;
  }

  [DllImport("kernel32.dll")] private static extern bool DuplicateHandle(nint sourceProcess, SafeProcessHandle source,
    nint targetProcess, out SafeWaitHandle target, uint access, bool inherit, uint options);
  [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
  [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(nint handle, out long creation, out long exit, out long kernel, out long user);
  [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
  private static extern bool GetProcessMemoryInfo(nint handle, ref MemoryCounters counters, uint size);
}
