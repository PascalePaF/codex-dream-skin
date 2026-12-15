using System.Security.Cryptography;
using System.Text;

namespace CodexDreamSkin.Manager;

// Both the applied profiles and the editor file are independent atomic snapshots.
// Refuse to replace a file that was unreadable, externally edited or removed.
internal sealed class WallpaperParameterFile
{
  internal const int MaximumBytes = 8 * 1024 * 1024;
  private static readonly object StorageLock = new();
  private readonly string _mutexName;
  private byte[]? _baseline;
  private bool _loaded;
  internal string FilePath { get; }

  internal WallpaperParameterFile(string path)
  {
    FilePath = Path.GetFullPath(path);
    _mutexName = @"Local\CodexDreamSkin.WallpaperProfiles." + Convert.ToHexString(
      SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())));
  }
  internal T Load<T>(Func<byte[]?, T> parse)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      _loaded = false;
      var bytes = ReadExisting();
      var result = parse(bytes);
      _baseline = bytes is null ? null : SHA256.HashData(bytes); _loaded = true;
      return result;
    }
  }
  internal void Save(Func<byte[]> serialize)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      if (!_loaded) throw new IOException("壁纸参数文件尚未成功读取，已保留原文件。请修复后重新打开管理器。");
      var original = ReadExisting();
      if (!MatchesBaseline(original)) throw new IOException("壁纸参数已被其他程序修改，未覆盖原文件。请重新打开管理器。");
      var bytes = serialize();
      if (bytes.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("参数文件超过大小限制，未保存修改。");
      var directory = Path.GetDirectoryName(FilePath)!;
      SettingsStore.EnsureNoReparsePoints(directory); Directory.CreateDirectory(directory);
      SettingsStore.EnsureNoReparsePoints(directory);
      var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { file.Write(bytes); file.Flush(flushToDisk: true); }
        var current = ReadExisting();
        if ((current is null) != (original is null) || (original is not null && !original.AsSpan().SequenceEqual(current)))
          throw new IOException("保存期间壁纸参数发生变化，未覆盖原文件。");
        SettingsStore.EnsureNoReparsePoints(temporary);
        File.Move(temporary, FilePath, overwrite: original is not null);
        _baseline = SHA256.HashData(bytes);
      }
      finally
      {
        if (File.Exists(temporary)) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); }
      }
    }
  }
  private bool MatchesBaseline(byte[]? bytes) => bytes is null ? _baseline is null :
    _baseline is not null && SHA256.HashData(bytes).AsSpan().SequenceEqual(_baseline);
  private byte[]? ReadExisting()
  {
    SettingsStore.EnsureNoReparsePoints(FilePath);
    try
    {
      using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (stream.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("壁纸参数文件为空或过大，已保留原文件。");
      var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
      if (stream.ReadByte() != -1) throw new IOException("读取期间壁纸参数文件发生变化。");
      return bytes;
    }
    catch (FileNotFoundException) { return null; }
    catch (DirectoryNotFoundException) { return null; }
  }
  private IDisposable Acquire()
  {
    var mutex = new Mutex(false, _mutexName);
    try
    {
      bool acquired;
      try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
      if (!acquired) throw new IOException("壁纸参数正在被另一个管理器保存，请稍后重试。");
      return new MutexLease(mutex);
    }
    catch { mutex.Dispose(); throw; }
  }
  private sealed class MutexLease(Mutex mutex) : IDisposable
  { public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); } }
}
