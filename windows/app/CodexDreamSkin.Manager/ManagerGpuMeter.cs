using System.Globalization;
using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal sealed class ManagerGpuMeter : IDisposable
{
  private const uint MoreData = 0x800007d2;
  private const uint FormatDouble = 0x200;
  private const uint MaxBuffer = 16 * 1024 * 1024;
  private static readonly int ItemSize = Marshal.SizeOf<CounterItem>();
  private Dictionary<int, long> _previous = new();
  private nint _query, _counter, _buffer;
  private uint _capacity;
  private long _retryAfter;

  internal double? Read(Dictionary<int, long> processes)
  {
    if (_query == 0 && Environment.TickCount64 < _retryAfter) return null;
    try
    {
      if (_query == 0 && (PdhOpenQuery(null, 0, out _query) != 0 ||
          PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0))
        return RetryLater();
      if (PdhCollectQueryData(_query) != 0) return RetryLater();
    }
    catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
    { return RetryLater(); }

    // A rate needs two samples for the same process lifetime. A reused PID must not inherit a previous app's GPU load.
    var previous = _previous;
    _previous = processes;
    if (previous.Count == 0) return null;
    var owners = new HashSet<int>();
    foreach (var (id, birth) in processes)
      if (previous.TryGetValue(id, out var oldBirth) && oldBirth == birth && ManagerResourceProcesses.StillOwns(id, birth))
        owners.Add(id);
    if (owners.Count == 0) return null;

    uint needed = 0;
    var status = PdhGetFormattedCounterArray(_counter, FormatDouble, ref needed, out _, 0);
    if (status != MoreData || needed is 0 or > MaxBuffer) return null;
    if (needed > _capacity)
    {
      _buffer = _buffer == 0 ? Marshal.AllocHGlobal((nint)needed) : Marshal.ReAllocHGlobal(_buffer, (nint)needed);
      _capacity = needed;
    }
    needed = _capacity;
    status = PdhGetFormattedCounterArray(_counter, FormatDouble, ref needed, out var count, _buffer);
    if (status != 0 || count > _capacity / ItemSize) return null;

    Dictionary<string, double> engines = new(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < count; index++)
    {
      var address = _buffer + index * ItemSize;
      var pointer = Marshal.ReadIntPtr(address);
      if (pointer == 0 || !owners.Contains(ReadProcessId(pointer))) continue;
      var item = Marshal.PtrToStructure<CounterItem>(address);
      if (item.Value.Status > 1) continue; // VALID_DATA or NEW_DATA
      var name = Marshal.PtrToStringUni(item.Name);
      if (name is not null) AddEngine(engines, owners, name, item.Value.Percent);
    }
    return Busiest(engines);
  }

  // The provider can return thousands of engine instances. Decode only the short 'pid_N_'
  // prefix before allocating managed strings, so memory use tracks our own engines.
  private static int ReadProcessId(nint name)
  {
    const string prefix = "pid_";
    for (var index = 0; index < prefix.Length; index++)
      if (char.ToLowerInvariant((char)Marshal.ReadInt16(name, 2 * index)) != prefix[index]) return -1;
    long id = 0;
    for (var index = prefix.Length; index <= prefix.Length + 10; index++)
    {
      var ch = (char)Marshal.ReadInt16(name, 2 * index);
      if (ch == '_') return id is > 0 and <= int.MaxValue ? (int)id : -1;
      if (ch is < '0' or > '9') return -1;
      id = id * 10 + ch - '0';
    }
    return -1;
  }

  internal static void AddEngine(Dictionary<string, double> engines, HashSet<int> owners, string instance, double percent)
  {
    if (!double.IsFinite(percent) || percent < 0 || !instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return;
    var idEnd = instance.IndexOf('_', 4);
    if (idEnd < 5 || !int.TryParse(instance.AsSpan(4, idEnd - 4), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
        !owners.Contains(id)) return;
    var engineEnd = instance.IndexOf("_engtype_", idEnd, StringComparison.OrdinalIgnoreCase);
    if (engineEnd <= idEnd || !instance.AsSpan(idEnd, engineEnd - idEnd).StartsWith("_luid_", StringComparison.OrdinalIgnoreCase) ||
        !instance.AsSpan(idEnd, engineEnd - idEnd).Contains("_eng_", StringComparison.OrdinalIgnoreCase)) return;
    // Combine our processes on the same hardware engine, then select the busiest engine across all adapters.
    // Adding the 3D, decode and copy engines together would inflate simultaneous work.
    var engine = instance[(idEnd + 1)..engineEnd];
    engines[engine] = engines.GetValueOrDefault(engine) + percent;
  }

  internal static double? Busiest(Dictionary<string, double> engines) =>
    engines.Count == 0 ? null : Math.Min(100, engines.Values.Max());

  private double? RetryLater()
  {
    Dispose();
    _retryAfter = Environment.TickCount64 + 60_000;
    return null;
  }

  public void Dispose()
  {
    if (_query != 0) PdhCloseQuery(_query);
    if (_buffer != 0) Marshal.FreeHGlobal(_buffer);
    _query = _counter = _buffer = 0;
    _capacity = 0;
    _previous = new();
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct CounterValue { internal uint Status; internal double Percent; }
  [StructLayout(LayoutKind.Sequential)]
  private struct CounterItem { internal nint Name; internal CounterValue Value; }

  [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")]
  private static extern uint PdhOpenQuery(string? source, nuint userData, out nint query);
  [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")]
  private static extern uint PdhAddEnglishCounter(nint query, string path, nuint userData, out nint counter);
  [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhCollectQueryData(nint query);
  [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhCloseQuery(nint query);
  [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", ExactSpelling = true)]
  private static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bytes, out uint count, nint buffer);
}
