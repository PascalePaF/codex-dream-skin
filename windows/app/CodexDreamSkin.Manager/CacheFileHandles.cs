using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

// Each store validates its own allow-list. Keep the same final-path, identity,
// parent locking and by-handle disposition checks for both kinds of cache.
internal static partial class CacheFileHandles
{
  internal static IDisposable HoldParents(IEnumerable<string> files)
  {
    var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in files)
    {
      for (var directory = new DirectoryInfo(Path.GetDirectoryName(file)!); directory is not null; directory = directory.Parent)
        paths.Add(directory.FullName);
    }
    var handles = new DirectoryHandles();
    try
    {
      foreach (var path in paths.OrderBy(path => path.Length))
      {
        SettingsStore.EnsureNoReparsePoints(path);
        var handle = CreateFile(LocalStoragePath.ForHandle(path), 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        handles.Items.Add(handle); _ = Facts(handle, path, directory: true);
      }
      return handles;
    }
    catch { handles.Dispose(); throw; }
  }
  private sealed class DirectoryHandles : IDisposable
  {
    internal List<SafeFileHandle> Items { get; } = new();
    public void Dispose() { foreach (var handle in Items) handle.Dispose(); }
  }

  internal static bool MatchesDigest(Stream input, string expected, CancellationToken token)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
    try
    {
      int read;
      while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
      {
        token.ThrowIfCancellationRequested();
        hash.AppendData(buffer, 0, read);
      }
      return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase);
    }
    finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
  }

  // CREATE_NEW with no sharing. Mark the file for removal while bytes are
  // untrusted so even process exit closes and reclaims an interrupted write.
  internal static FileStream CreateStagingFile(string path)
  {
    const uint writeDeleteReadAttributes = 0x40010080;
    const uint overlappedOpenReparsePoint = 0x40200000;
    var handle = CreateFile(LocalStoragePath.ForHandle(path), writeDeleteReadAttributes, 0, IntPtr.Zero, 1,
      overlappedOpenReparsePoint, IntPtr.Zero);
    if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
    try
    {
      if (Facts(handle, path).Links != 1) throw new IOException("更新临时文件存在额外链接。");
      MarkDeleted(handle);
      return new FileStream(handle, FileAccess.Write, 65536, isAsync: true);
    }
    catch { handle.Dispose(); throw; }
  }
}
