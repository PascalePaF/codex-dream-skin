using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

// Each store validates its own allow-list. Keep the same final-path, identity,
// parent locking and by-handle disposition checks for both kinds of cache.
internal static class CacheFileHandles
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

  internal static string Local(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
      throw new InvalidDataException("缓存维护只接受完整的本地文件路径。");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
  }
  internal static SafeFileHandle Open(string path, bool delete)
  {
    var handle = CreateFile(LocalStoragePath.ForHandle(path), 0x80000000u | (delete ? 0x00010000u : 0u), 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
    if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
    return handle;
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
  internal static FileFacts Facts(SafeFileHandle handle, string expectedPath, bool directory = false)
  {
    if (!GetFileInformationByHandle(handle, out var facts)) throw new Win32Exception(Marshal.GetLastWin32Error());
    var text = new StringBuilder(32768); var length = GetFinalPathNameByHandle(handle, text, text.Capacity, 0);
    if (length == 0 || length >= text.Capacity) throw new IOException("无法确认缓存文件的最终位置。");
    var actual = text.ToString(); if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
    if (!Local(actual).Equals(Local(expectedPath), StringComparison.OrdinalIgnoreCase) || (facts.Attributes & 0x400) != 0 ||
        ((facts.Attributes & 0x10) != 0) != directory)
      throw new IOException("缓存路径已改变或包含链接，未执行清理。");
    return new(((long)facts.SizeHigh << 32) | facts.SizeLow, ((long)facts.ModifiedHigh << 32) | facts.ModifiedLow,
      facts.Volume, ((ulong)facts.IndexHigh << 32) | facts.IndexLow, facts.Links);
  }
  internal static void MarkDeleted(SafeFileHandle handle, bool delete = true)
  {
    var disposition = new Disposition { Delete = (byte)(delete ? 1 : 0) };
    if (!SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<Disposition>()))
      throw new Win32Exception(Marshal.GetLastWin32Error());
  }
  internal sealed record FileFacts(long Length, long Modified, uint Volume, ulong Identity, uint Links);
  [StructLayout(LayoutKind.Sequential)] private struct FileInfoNative
  {
    public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, ModifiedLow, ModifiedHigh,
      Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
  }
  [StructLayout(LayoutKind.Sequential)] private struct Disposition { public byte Delete; }
  [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
  [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
  [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);
  [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref Disposition info, int length);
}
