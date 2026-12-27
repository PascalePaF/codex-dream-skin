using System.Text.Json;

namespace CodexDreamSkin.Manager;

// A35 strictly checks field counts in each profile, draft and preset. Keep
// those files readable on rollback. This small companion holds no file names,
// only positions in the exact snapshot whose SHA-256 matches a page.
internal sealed class WallpaperCropSet
{
  private const int Limit = WallpaperLibraryState.MaximumItems + EditorMemory.MaxPresets + 1;
  private sealed record Row(int Slot, double Left, double Right, double Top, double Bottom)
  {
    internal WallpaperPresentation Apply(WallpaperPresentation value) => value with
      { CropLeftPercent = Left, CropRightPercent = Right, CropTopPercent = Top, CropBottomPercent = Bottom };
  }
  private sealed record Page(string Snapshot, Row[] Rows);
  private sealed record Archive(int SchemaVersion, Page[] Pages);
  private static readonly JsonSerializerOptions Options = new() { MaxDepth = 6 };
  private readonly List<Row> _rows = new();
  private int _slot, _next;
  internal bool HasRows => _rows.Count != 0;

  internal WallpaperPresentation Capture(WallpaperPresentation value)
  {
    if (value.HasManualCrop)
    {
      value.Validate();
      _rows.Add(new(_slot, value.CropLeftPercent, value.CropRightPercent, value.CropTopPercent, value.CropBottomPercent));
    }
    _slot++;
    return value.WithoutManualCrop();
  }
  internal WallpaperPresentation Restore(WallpaperPresentation value)
  {
    var slot = _slot++;
    if (_next >= _rows.Count || _rows[_next].Slot != slot) return value;
    if (value.HasManualCrop) throw Invalid();
    return _rows[_next++].Apply(value);
  }
  internal void CheckConsumed()
  {
    if (_next != _rows.Count) throw Invalid();
  }

  private static InvalidDataException Invalid() => new("壁纸裁切记录无效，已保留原文件。");
  internal static WallpaperCropSet Read(byte[]? bytes, byte[]? snapshotHash)
  {
    var result = new WallpaperCropSet();
    if (bytes is null) return result;
    try
    {
      var archive = JsonSerializer.Deserialize<Archive>(bytes, Options) ?? throw Invalid();
      // This private file has one canonical form. Reject duplicate, omitted
      // or unknown properties before accepting even an inactive page.
      if (archive.SchemaVersion != 1 || archive.Pages is not { Length: <= 2 } ||
          !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(archive))) throw Invalid();
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var page in archive.Pages)
      {
        if (page?.Snapshot is not { Length: 64 } hash || !hash.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterLower(c)) ||
            !seen.Add(hash) || page.Rows is not { Length: > 0 and <= Limit }) throw Invalid();
        var last = -1;
        foreach (var row in page.Rows)
        {
          if (row is null || row.Slot <= last || row.Slot >= Limit) throw Invalid();
          var check = row.Apply(WallpaperPresentation.Default);
          if (!check.HasManualCrop) throw Invalid();
          check.Validate();
          last = row.Slot;
        }
        if (snapshotHash is not null && hash == Convert.ToHexString(snapshotHash)) result._rows.AddRange(page.Rows);
      }
      return result;
    }
    catch (Exception error) when (error is JsonException or ArgumentException or OverflowException) { throw Invalid(); }
  }

  // Commit companion first. On interruption the old profile bytes still
  // select the old page. For a crop-only edit the companion IS the commit.
  internal byte[]? Encode(byte[] snapshotHash, WallpaperCropSet previous, byte[]? previousHash, bool hasFile)
  {
    if (!hasFile && !HasRows) return null;
    var pages = new List<Page>(2);
    if (HasRows) pages.Add(new(Convert.ToHexString(snapshotHash), _rows.ToArray()));
    if (previous.HasRows && previousHash is not null && !snapshotHash.AsSpan().SequenceEqual(previousHash))
      pages.Add(new(Convert.ToHexString(previousHash), previous._rows.ToArray()));
    return JsonSerializer.SerializeToUtf8Bytes(new Archive(1, pages.ToArray()));
  }
}
