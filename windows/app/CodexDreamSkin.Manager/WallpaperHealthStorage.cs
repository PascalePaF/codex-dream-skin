using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexDreamSkin.Manager;

internal static class WallpaperHealthStorage
{
  internal static string Local(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path) ||
        path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
        Path.TrimEndingDirectorySeparator(path).Replace('/', '\\').Split('\\').Skip(1)
          .Any(part => part != "" && WorkshopProjectedCover.InvalidPathPart(part)))
      throw new InvalidDataException("仅支持本地普通目录。");
    var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    if (new DriveInfo(local[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
      throw new InvalidDataException("请选择本地磁盘。");
    SettingsStore.EnsureNoReparsePoints(local);
    return local;
  }

  internal static FileStream Open(string path)
  {
    path = Local(path);
    var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    try { Verify(input.SafeFileHandle, path); return input; }
    catch { input.Dispose(); throw; }
  }

  // The checked destination must remain in place from creation through the
  // final non-replacing rename. Hold every ancestor without FILE_SHARE_DELETE.
  internal sealed class Destination : IDisposable
  {
    private readonly List<SafeFileHandle> _locks = new();
    private readonly string _root;
    internal Destination(string directory, string cache)
    {
      _root = Local(directory);
      var full = Path.TrimEndingDirectorySeparator(_root) + "\\";
      if (full.StartsWith(Local(cache) + "\\", StringComparison.OrdinalIgnoreCase) ||
          full.Contains(@"\steamapps\workshop\", StringComparison.OrdinalIgnoreCase) ||
          full.Contains(@"\native-wallpaper-cache\", StringComparison.OrdinalIgnoreCase) ||
          full.Contains(@"\scene-renders\", StringComparison.OrdinalIgnoreCase) ||
          full.Contains(@"\source-videos\", StringComparison.OrdinalIgnoreCase) ||
          full.Contains(@"\playback-proxies\", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("请另选工坊和缓存以外的本地目录。");
      try
      {
        var chain = new Stack<string>();
        for (var current = new DirectoryInfo(_root); current != null; current = current.Parent) chain.Push(current.FullName);
        foreach (var path in chain)
        {
          var handle = CreateFile(LocalStoragePath.ForHandle(path), 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
          _locks.Add(handle);
          Verify(handle, path);
        }
      }
      catch { Dispose(); throw; }
    }

    internal void Write(string stem, string extension, Action<FileStream> write, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      if (WorkshopProjectedCover.InvalidPathPart(stem + extension)) throw new InvalidDataException();
      var temp = Path.Combine(_root, ".skin-" + Guid.NewGuid().ToString("N") + ".tmp");
      var created = false;
      try
      {
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536))
        {
          created = true;
          Verify(output.SafeFileHandle, temp);
          write(output);
          output.Flush(flushToDisk: true);
        }
        for (int i = 1; i <= 1000; i++)
        {
          token.ThrowIfCancellationRequested();
          var final = Path.Combine(_root, stem + (i == 1 ? "" : $" ({i})") + extension);
          try { File.Move(temp, final, overwrite: false); created = false; return; }
          catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183) { }
        }
        throw new IOException("目录中重名文件过多。");
      }
      finally
      {
        if (created)
        {
          SettingsStore.EnsureNoReparsePoints(temp);
          File.Delete(temp);
        }
      }
    }

    public void Dispose()
    {
      foreach (var handle in _locks) handle.Dispose();
      _locks.Clear();
    }
  }

  private static void Verify(SafeFileHandle handle, string path)
  {
    var name = new StringBuilder(4096 + 8);
    var length = handle.IsInvalid ? 0 : GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
    if (length == 0 || length >= name.Capacity || !name.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
      throw new IOException("无法确认文件或目录实际位置。");
    SettingsStore.EnsureNoReparsePoints(path);
  }

  [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
  [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int length, uint flags);
}
