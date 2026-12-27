using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Separate from the last-applied global preferences: absent identities use
// defaults, never a preceding wallpaper's settings. Corrupt or concurrently
// changed files are retained, and a failed Load cannot be followed by Save.
internal sealed class WallpaperPresentationProfiles
{
  internal const int MaximumBytes = WallpaperParameterFile.MaximumBytes;
  internal const int MaximumProfiles = WallpaperLibraryState.MaximumItems;
  private readonly WallpaperParameterFile _file;
  internal string FilePath => _file.FilePath;
  internal string CropPath => _file.CropPath;
  public WallpaperPresentationProfiles(string path) => _file = new(path);
  public Dictionary<string, WallpaperPresentation> Load() =>
    _file.Load((bytes, crops) => bytes is null ? new Dictionary<string, WallpaperPresentation>(StringComparer.OrdinalIgnoreCase) : Deserialize(bytes, crops));
  public void Save(IReadOnlyDictionary<string, WallpaperPresentation> profiles) =>
    _file.Save(crops => Serialize(profiles, crops));
  internal void RestoreMigrationBackup(byte[]? original, byte[]? companion) => _file.RestoreMigrationBackup(original, companion);

  private static Dictionary<string, WallpaperPresentation> Deserialize(byte[] bytes, WallpaperCropSet crops)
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
      var value = crops.Restore(ReadPresentation(presentation));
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
    // Profiles from before A12 and A14 lack these optional enum fields. All
    // original fields and every present enum must still match a canonical value.
    var optionalMissing = new[] { "displayMode", "mediaMode" }.Where(key => !fields.ContainsKey(key)).ToHashSet();
    if (fields.Count != expected.Count - optionalMissing.Count ||
        expected.Where(pair => !optionalMissing.Contains(pair.Key))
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
  private static byte[] Serialize(IReadOnlyDictionary<string, WallpaperPresentation> profiles, WallpaperCropSet crops)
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
        using var presentation = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(crops.Capture(pair.Value)));
        presentation.RootElement.WriteTo(writer); writer.WriteEndObject(); writer.Flush();
        if (output.Length > MaximumBytes) throw new InvalidDataException("壁纸参数文件超过大小限制，未保存修改。");
      }
      writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush();
    }
    if (output.Length > MaximumBytes) throw new InvalidDataException("壁纸参数文件超过大小限制，未保存修改。");
    return output.ToArray();
  }
  internal static string NormalizeKey(string key) => WallpaperLibraryState.KeyFor(
    new WallpaperItem(key, "", "", WallpaperKind.Image, 0, DateTime.MinValue));
}
