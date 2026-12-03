using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Separate from the last-applied global preferences: absent identities use
// defaults, never a preceding wallpaper's settings. Corrupt or concurrently
// changed files are retained, and a failed Load cannot be followed by Save.
internal sealed class WallpaperPresentationProfiles
{
  internal const int MaximumBytes = 8 * 1024 * 1024;
  internal const int MaximumProfiles = WallpaperLibraryState.MaximumItems;
  private static readonly object StorageLock = new();
  private readonly string _mutexName;
  private byte[]? _baseline;
  private bool _loaded;
  internal string FilePath { get; }

  public WallpaperPresentationProfiles(string path)
  {
    FilePath = Path.GetFullPath(path);
    _mutexName = @"Local\CodexDreamSkin.WallpaperProfiles." + Convert.ToHexString(
      SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())));
  }
  public Dictionary<string, WallpaperPresentation> Load()
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      _loaded = false;
      var bytes = ReadExisting();
      var result = bytes is null ? new Dictionary<string, WallpaperPresentation>(StringComparer.OrdinalIgnoreCase) : Deserialize(bytes);
      _baseline = bytes is null ? null : SHA256.HashData(bytes); _loaded = true;
      return result;
    }
  }
  public void Save(IReadOnlyDictionary<string, WallpaperPresentation> profiles)
  {
    lock (StorageLock)
    {
      using var access = Acquire();
      if (!_loaded) throw new IOException("壁纸参数文件尚未成功读取，已保留原文件。请修复后重新打开管理器。");
      var original = ReadExisting();
      if (original is not null) _ = Deserialize(original);
      if (!MatchesBaseline(original)) throw new IOException("壁纸参数已被其他程序修改，未覆盖原文件。请重新打开管理器。");
      var bytes = Serialize(profiles);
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

  private static Dictionary<string, WallpaperPresentation> Deserialize(byte[] bytes)
  {
    using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
    var root = Properties(json.RootElement);
    if (root.Count != 2 || !root.TryGetValue("schemaVersion", out var schema) ||
        schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1 ||
        !root.TryGetValue("profiles", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > MaximumProfiles)
      throw new InvalidDataException("壁纸参数文件格式或版本无效，已保留原文件。");
    var result = new Dictionary<string, WallpaperPresentation>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in entries.EnumerateArray())
    {
      var properties = Properties(entry);
      if (properties.Count != 2 || !properties.TryGetValue("key", out var keyElement) || keyElement.ValueKind != JsonValueKind.String ||
          !properties.TryGetValue("presentation", out var presentation)) throw new InvalidDataException("壁纸参数记录不完整。");
      var key = NormalizeKey(keyElement.GetString()!);
      var value = ReadPresentation(presentation);
      if (!result.TryAdd(key, value)) throw new InvalidDataException("壁纸参数包含重复身份，已保留原文件。");
    }
    return result;
  }
  private static WallpaperPresentation ReadPresentation(JsonElement element)
  {
    var fields = Properties(element);
    if (!fields.TryGetValue("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
        !schema.TryGetInt32(out var version) || version != 1)
      throw new InvalidDataException("壁纸参数记录版本无效。");
    var value = WallpaperPresentationStorage.Read(element); value.Validate();
    using var canonical = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(value));
    var expected = Properties(canonical.RootElement);
    // A11 records predate displayMode. Only that known extension may be
    // absent and then means Original; every original field remains mandatory.
    // Present but invalid new fields are rejected rather than defaulted.
    var missingDisplayMode = !fields.ContainsKey("displayMode");
    if (fields.Count != expected.Count - (missingDisplayMode ? 1 : 0) ||
        expected.Where(pair => pair.Key != "displayMode" || !missingDisplayMode)
          .Any(pair => !fields.TryGetValue(pair.Key, out var actual) || !SameScalar(actual, pair.Value)))
      throw new InvalidDataException("壁纸参数记录损坏，已保留原文件。");
    return value;
  }
  private static bool SameScalar(JsonElement first, JsonElement second) => first.ValueKind == second.ValueKind && (first.ValueKind switch
  {
    JsonValueKind.Number => first.TryGetDouble(out var a) && second.TryGetDouble(out var b) && double.IsFinite(a) && a == b,
    JsonValueKind.String => first.GetString() == second.GetString(),
    JsonValueKind.True or JsonValueKind.False => true,
    _ => false,
  });
  private static Dictionary<string, JsonElement> Properties(JsonElement value)
  {
    if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("壁纸参数格式无效。");
    var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    foreach (var property in value.EnumerateObject())
      if (!result.TryAdd(property.Name, property.Value)) throw new InvalidDataException("壁纸参数包含重复字段。");
    return result;
  }
  private static byte[] Serialize(IReadOnlyDictionary<string, WallpaperPresentation> profiles)
  {
    if (profiles.Count > MaximumProfiles) throw new InvalidDataException("保存的壁纸参数数量超过上限。");
    using var output = new MemoryStream();
    using (var writer = new Utf8JsonWriter(output))
    {
      writer.WriteStartObject(); writer.WriteNumber("schemaVersion", 1); writer.WriteStartArray("profiles");
      var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var pair in profiles.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
      {
        var key = NormalizeKey(pair.Key);
        if (!keys.Add(key)) throw new InvalidDataException("壁纸参数包含重复身份。");
        pair.Value.Validate();
        writer.WriteStartObject(); writer.WriteString("key", key); writer.WritePropertyName("presentation");
        using var presentation = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(pair.Value));
        presentation.RootElement.WriteTo(writer); writer.WriteEndObject(); writer.Flush();
        if (output.Length > MaximumBytes) throw new InvalidDataException("壁纸参数文件超过大小限制，未保存修改。");
      }
      writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush();
    }
    if (output.Length > MaximumBytes) throw new InvalidDataException("壁纸参数文件超过大小限制，未保存修改。");
    return output.ToArray();
  }
  private static string NormalizeKey(string key) => WallpaperLibraryState.KeyFor(
    new WallpaperItem(key, "", "", WallpaperKind.Image, 0, DateTime.MinValue));
}
