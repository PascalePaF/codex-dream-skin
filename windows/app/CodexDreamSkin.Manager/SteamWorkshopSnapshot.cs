using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexDreamSkin.Manager;

// Steam owns this file and may keep a writer open or atomically replace it.
// Permit that access, but accept only two matching bounded reads of the same
// file identity. A busy/moving file is not evidence that a download completed.
internal static class SteamWorkshopSnapshot
{
  internal const int Limit = 4 * 1024 * 1024;
  internal static byte[]? ReadIfPresent(string path, bool required, CancellationToken token,
    Action? betweenReads = null)
  {
    token.ThrowIfCancellationRequested();
    SettingsStore.EnsureNoReparsePoints(path);
    try { _ = File.GetAttributes(path); }
    catch (FileNotFoundException) { if (!required) return null; throw new SteamWorkshopBusyException(); }
    catch (DirectoryNotFoundException) { if (!required) return null; throw new SteamWorkshopBusyException(); }
    try
    {
      using var first = Open(path);
      var initial = Facts(first.SafeFileHandle, path);
      var bytes = Read(first, initial, token);
      if (Facts(first.SafeFileHandle, path) != initial) throw new SteamWorkshopBusyException();
      betweenReads?.Invoke();
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(path);
      using var second = Open(path);
      if (Facts(second.SafeFileHandle, path) != initial) throw new SteamWorkshopBusyException();
      var repeated = Read(second, initial, token);
      if (!bytes.AsSpan().SequenceEqual(repeated) || Facts(second.SafeFileHandle, path) != initial ||
          Facts(first.SafeFileHandle, path) != initial) throw new SteamWorkshopBusyException();
      SettingsStore.EnsureNoReparsePoints(path);
      token.ThrowIfCancellationRequested();
      return bytes;
    }
    catch (IOException error) when (error is not SteamWorkshopBusyException &&
      (error is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException || (error.HResult & 0xffff) is 32 or 33))
    { throw new SteamWorkshopBusyException(error); }
  }
  private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
    FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
  private static byte[] Read(FileStream stream, FileFacts facts, CancellationToken token)
  {
    if (facts.Length == 0) throw new SteamWorkshopBusyException();
    if (facts.Length < 0 || facts.Length > Limit) throw new InvalidDataException("Steam 下载记录超过读取上限。");
    var bytes = new byte[(int)facts.Length]; var position = 0;
    while (position < bytes.Length)
    {
      token.ThrowIfCancellationRequested();
      var read = stream.Read(bytes, position, Math.Min(65536, bytes.Length - position));
      if (read == 0) throw new SteamWorkshopBusyException();
      position += read;
    }
    token.ThrowIfCancellationRequested();
    if (stream.ReadByte() != -1) throw new SteamWorkshopBusyException();
    return bytes;
  }
  private static FileFacts Facts(SafeFileHandle handle, string expected)
  {
    if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
    if ((info.Attributes & (0x400u | 0x10u)) != 0) throw new InvalidDataException("Steam 下载记录不能使用目录或重定向文件。");
    // Nearly all paths fit the ordinary buffer, including the drive prefix.
    // Keep the original long-path capacity available without allocating it on
    // every handle check for a short Steam library path.
    var path = new StringBuilder(Math.Clamp(expected.Length + 8, 260, 32768));
    var length = GetFinalPathNameByHandle(handle, path, path.Capacity, 0);
    if (length >= path.Capacity && path.Capacity < 32768)
    {
      path = new StringBuilder(32768);
      length = GetFinalPathNameByHandle(handle, path, path.Capacity, 0);
    }
    if (length == 0 || length >= path.Capacity) throw new IOException("无法确认 Steam 下载记录的最终位置。");
    var actual = path.ToString(); if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
    if (!Path.GetFullPath(actual).Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase)) throw new SteamWorkshopBusyException();
    return new(((long)info.SizeHigh << 32) | info.SizeLow, ((long)info.ModifiedHigh << 32) | info.ModifiedLow,
      info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
  }
  private sealed record FileFacts(long Length, long Modified, uint Volume, ulong Identity);
  [StructLayout(LayoutKind.Sequential)] private struct FileInfoNative
  {
    public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, ModifiedLow, ModifiedHigh,
      Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
  }
  [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
  [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);
}

internal sealed class SteamWorkshopBusyException : IOException
{
  internal SteamWorkshopBusyException(Exception? inner = null)
    : base("Steam 正在更新下载记录，稍后会自动重新检查。", inner) { }
}
