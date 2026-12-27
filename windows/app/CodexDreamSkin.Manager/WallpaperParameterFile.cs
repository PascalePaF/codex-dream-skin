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
  private byte[]? _baseline, _cropBaseline;
  private bool _loaded;
  internal string FilePath { get; }
  internal string CropPath => Path.ChangeExtension(FilePath, ".crop.json");

  internal WallpaperParameterFile(string path)
  {
    FilePath = Path.GetFullPath(path);
    _mutexName = @"Local\CodexDreamSkin.WallpaperProfiles." + Convert.ToHexString(
      SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())));
  }
  internal T Load<T>(Func<byte[]?, WallpaperCropSet, T> parse)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      _loaded = false;
      var bytes = ReadExisting(FilePath);
      var companion = ReadExisting(CropPath);
      var hash = bytes is null ? null : SHA256.HashData(bytes);
      var crops = WallpaperCropSet.Read(companion, hash);
      var result = parse(bytes, crops);
      crops.CheckConsumed();
      _baseline = hash; _cropBaseline = companion is null ? null : SHA256.HashData(companion);
      _loaded = true;
      return result;
    }
  }
  internal void Save(Func<WallpaperCropSet, byte[]> serialize)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      var previous = WallpaperCropSet.Read(CheckBaseline(), _baseline);
      var crops = new WallpaperCropSet();
      var bytes = serialize(crops);
      if (bytes.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("参数文件超过大小限制，未保存修改。");
      var companion = crops.Encode(SHA256.HashData(bytes), previous, _baseline, _cropBaseline is not null);
      Replace(CropPath, companion, ref _cropBaseline);
      Replace(FilePath, bytes, ref _baseline);
    }
  }
  // Migration captured these exact bytes before staging and verified the
  // staged profiles. Restore the primary first to select the retained page.
  internal void RestoreMigrationBackup(byte[]? original, byte[]? companion)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      CheckBaseline();
      Replace(FilePath, original, ref _baseline);
      Replace(CropPath, companion, ref _cropBaseline);
    }
  }
  private byte[]? CheckBaseline()
  {
    if (!_loaded) throw new IOException("壁纸参数文件尚未成功读取，已保留原文件。请修复后重新打开管理器。");
    var companion = ReadExisting(CropPath);
    if (!MatchesBaseline(ReadExisting(FilePath), _baseline) || !MatchesBaseline(companion, _cropBaseline))
      throw new IOException("壁纸参数已被其他程序修改，未覆盖原文件。请重新打开管理器。");
    return companion;
  }
  private static bool MatchesBaseline(byte[]? bytes, byte[]? baseline) => bytes is null ? baseline is null :
    baseline is not null && SHA256.HashData(bytes).AsSpan().SequenceEqual(baseline);
  private void Replace(string path, byte[]? bytes, ref byte[]? baseline)
  {
    if (MatchesBaseline(bytes, baseline)) return;
    if (bytes is null)
    {
      CheckBaseline(); SettingsStore.EnsureNoReparsePoints(path); File.Delete(path); baseline = null;
      return;
    }
    if (bytes.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("参数文件超过大小限制，未保存修改。");
    var directory = Path.GetDirectoryName(path)!;
    SettingsStore.EnsureNoReparsePoints(directory); Directory.CreateDirectory(directory);
    SettingsStore.EnsureNoReparsePoints(directory);
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    var created = false;
    try
    {
      using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
      { created = true; file.Write(bytes); file.Flush(flushToDisk: true); }
      CheckBaseline();
      SettingsStore.EnsureNoReparsePoints(temporary);
      File.Move(temporary, path, overwrite: baseline is not null);
      created = false;
      baseline = SHA256.HashData(bytes);
    }
    finally
    {
      if (created && File.Exists(temporary)) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); }
    }
  }
  private static byte[]? ReadExisting(string path)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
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
