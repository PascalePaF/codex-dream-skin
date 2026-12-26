using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Handles = CodexDreamSkin.Manager.CacheFileHandles;

namespace CodexDreamSkin.Setup;

// Only the two unmodified, visible Inno shortcuts are candidates. Startup, user
// pinned entries, other names and the English desktop entry are never searched.
internal sealed class LegacyShortcuts
{
  internal const string Name = "Codex 动态壁纸";
  internal static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
    @"System32\WindowsPowerShell\v1.0\powershell.exe");
  internal static string Arguments(string root) =>
    "-NoProfile -STA -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File \"" +
    Path.Combine(root, "setup-bootstrap.ps1") + "\" -LaunchTray -ShowWindow";
  internal static string Icon(string root) => Path.Combine(root, @"payload\assets\codex-dream-skin.ico") + ",0";

  private sealed record Candidate(string Path, Handles.FileFacts Facts, byte[] Bytes);
  private readonly List<Candidate> pending = new(2), retired = new(2);

  internal LegacyShortcuts(string root, string desktop, string programs)
  {
    Inspect(desktop, Name + ".lnk");
    Inspect(programs, Path.Combine(Name, Name + ".lnk"));

    void Inspect(string folder, string name)
    {
      if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)) return;
      var path = Path.Combine(folder, name);
      try
      {
        using var parents = new Parents(path);
        using var handle = Handles.Open(path, delete: false);
        var facts = Handles.Facts(handle, path);
        if (facts.Links != 1 || facts.Length is < 76 or > 65536) return;
        using var input = new FileStream(handle, FileAccess.Read);
        var bytes = new byte[(int)facts.Length]; input.ReadExactly(bytes);
        if (Owned(path, root)) pending.Add(new(path, facts, bytes));
      }
      catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or COMException)
      { /* Missing, redirected, locked and unreadable entries are not ours to remove. */ }
    }
  }

  private static bool Owned(string path, string root)
  {
    object? shell = null, link = null;
    try
    {
      shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
      dynamic com = shell!; link = com.CreateShortcut(path); dynamic item = link;
      static bool Equal(string? x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
      return Equal((string)item.TargetPath, PowerShell) && Equal((string)item.Arguments, Arguments(root)) &&
        Equal((string)item.WorkingDirectory, root) && Equal((string)item.IconLocation, Icon(root)) &&
        string.IsNullOrEmpty((string)item.Hotkey) && string.IsNullOrEmpty((string)item.Description) && (int)item.WindowStyle == 1;
    }
    finally { if (link is not null) Marshal.FinalReleaseComObject(link); if (shell is not null) Marshal.FinalReleaseComObject(shell); }
  }

  internal void Retire()
  {
    foreach (var item in pending)
    try
    {
      // Reopen without write/delete sharing. Detect replacement even with identical bytes.
      using var parents = new Parents(item.Path);
      using var handle = Handles.Open(item.Path, delete: true);
      if (Handles.Facts(handle, item.Path) != item.Facts) continue;
      using var input = new FileStream(handle, FileAccess.Read);
      var bytes = new byte[item.Bytes.Length]; input.ReadExactly(bytes);
      if (!bytes.AsSpan().SequenceEqual(item.Bytes)) continue;
      Handles.MarkDeleted(handle);
      retired.Add(item);
    }
    catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { /* Already removed. */ }
  }
  internal void Rollback() => WindowsRegistration.RollbackAll(retired.Select(item => (Action)(() =>
  {
    using var parents = new Parents(item.Path);
    using var output = new FileStream(item.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    output.Write(item.Bytes); output.Flush(true);
  })).ToArray());

  // Allow hydrated files underneath OneDrive's cloud filter. No path
  // redirection, directory replacement or leaf reparse points are accepted.
  internal static bool CloudDirectory(uint tag) => (tag & 0xffff0fffu) == 0x9000001au;
  private sealed class Parents : IDisposable
  {
    private readonly List<SafeFileHandle> held = new();
    public Parents(string path)
    {
      var folders = new Stack<string>();
      for (var p = Path.GetDirectoryName(Handles.Local(path)); p is not null; p = Path.GetDirectoryName(p)) folders.Push(p);
      try
      {
        foreach (var p in folders)
        {
          var dir = CreateFile(CodexDreamSkin.Manager.LocalStoragePath.ForHandle(p), 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
          held.Add(dir);
          if (dir.IsInvalid || !GetFileInformationByHandleEx(dir, 9, out var info, Marshal.SizeOf<TagInfo>()) ||
              !info.Flags.HasFlag(FileAttributes.Directory) ||
              (info.Flags.HasFlag(FileAttributes.ReparsePoint) && !CloudDirectory(info.Tag)))
            throw new IOException("旧快捷方式上级目录无法核实。");
        }
      }
      catch { Dispose(); throw; }
    }
    public void Dispose() { foreach (var handle in held) handle.Dispose(); }
  }
  [StructLayout(LayoutKind.Sequential)] private struct TagInfo { public FileAttributes Flags; public uint Tag; }
  [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
  [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out TagInfo info, int length);
}
