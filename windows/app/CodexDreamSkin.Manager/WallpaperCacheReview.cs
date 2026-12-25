using System.ComponentModel;
using System.Security.Cryptography;
using static CodexDreamSkin.Manager.WallpaperCacheMaintenance;

namespace CodexDreamSkin.Manager;

internal readonly record struct CacheSelection(bool IncludeRenders, int Days);
internal sealed record CacheAge(int Value, string Title);

// No user path or media name is bound to the view. Keep file identities only
// while the user is deciding, and build a new plan inside the preparation gate.
internal sealed record CacheReview(CacheSelection Selection, WallpaperCacheSnapshot Totals,
  long Protected, long Proxies, long Temporary, long Renders, Entry[] Candidates, string[] Sources)
{
  internal long Estimate => Proxies + Temporary + Renders;
  internal long Other => Totals.TotalBytes - Protected - Estimate;

  internal Plan Confirm(CacheReview approved)
  {
    // Any change to a candidate (including a pin acquired in the meantime)
    // invalidates confirmation. Newly generated files cannot join an old list.
    if (approved.Selection != Selection || Candidates.Length == 0 ||
        Candidates.Length != approved.Candidates.Length || !Candidates.ToHashSet().SetEquals(approved.Candidates) ||
        !Sources.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(approved.Sources))
      throw new InvalidOperationException("缓存内容或使用状态有变化，请重新预览后再清理。");
    return new(Totals with { ReclaimableBytes = Estimate }, Candidates, Sources);
  }
}

internal sealed partial class WallpaperCacheMaintenance
{
  internal CacheReview Review(Plan inventory, CacheSelection selection, Func<IReadOnlyCollection<string>> workshop,
    CancellationToken token)
  {
    if (selection.Days is not (0 or 7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(selection));
    var now = DateTime.UtcNow;
    var validUntil = now.AddDays(-selection.Days).ToFileTimeUtc();
    var tempUntil = now.AddDays(-Math.Max(1, selection.Days)).ToFileTimeUtc();
    var selected = new List<Entry>();
    var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    long pinned = inventory.Snapshot.ProtectedOutsidePlan, proxies = 0, temp = 0, renders = 0;
    var sceneDir = Path.Combine(_root, "scene-renders");
    var proxyDir = Path.Combine(_root, "playback-proxies");
    var scene = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in inventory.Entries)
    {
      token.ThrowIfCancellationRequested();
      if (file.Protected) { pinned += file.Length; continue; }
      if (!file.Reclaimable || file.Modified <= 0 || file.Modified > (file.Temporary ? tempUntil : validUntil)) continue;
      if (file.Temporary)
      {
        if (!CanRemove(file, token)) continue;
        temp += file.Length; selected.Add(file);
      }
      else if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(file.Path), proxyDir))
      {
        if (!CanRemove(file, token)) continue;
        proxies += file.Length; selected.Add(file);
      }
      else if (selection.IncludeRenders && StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(file.Path), sceneDir))
        scene[file.Path] = file;
    }

    // Source-video copies, web recordings, unlinked renders and all unknown
    // files remain untouched. Only a scene with matching package, project and
    // rendered content is eligible for the optional second category.
    if (scene.Count > 0 && inventory.SourcePaths.Count > 0)
    {
      var roots = workshop().Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
      var renderer = new WallpaperSceneRenderer(sceneDir, () => false);
      var movies = scene.Keys.Where(WorkshopMediaFiles.IsMovie).ToHashSet(StringComparer.OrdinalIgnoreCase);
      var pictures = scene.Count != movies.Count;
      foreach (var source in inventory.SourcePaths)
      {
        token.ThrowIfCancellationRequested();
        var folder = Path.GetDirectoryName(source);
        if (folder is null || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(source), "scene.pkg") ||
            !roots.Contains(Path.GetDirectoryName(folder) ?? "")) continue;
        var id = Path.GetFileName(folder);
        if (id.Length is < 1 or > 20 || !id.All(char.IsAsciiDigit)) continue;
        void Include(string? verified)
        {
          if (verified is null || !scene.Remove(verified, out var file) || !CanRemove(file, token)) return;
          sources.Add(source); selected.Add(file); renders += file.Length;
        }
        if (pictures) Include(renderer.TryReadCached(source, requireCurrentSource: true, token: token)?.Path);
        if (movies.Count != 0)
          foreach (var seconds in new[] { 5, 10, 15, 30 })
            Include(renderer.TryReadCachedVideo(source, seconds, requireCurrentSource: true, token: token, matchingFiles: movies)?.Path);
      }
    }
    return new(selection, inventory.Snapshot, pinned, proxies, temp, renders, selected.ToArray(), sources.ToArray());
  }

  private bool CanRemove(Entry entry, CancellationToken token)
  {
    try
    {
      ValidateOwnedPath(entry.Path, entry.Temporary);
      using var handle = Open(entry.Path, delete: true);
      var info = Facts(handle, entry.Path);
      if (info.Links != 1 || info.Identity != entry.Identity || info.Length != entry.Length ||
          info.Modified != entry.Modified || info.Volume != entry.Volume) return false;
      if (entry.Temporary) return true;
      if (entry.Digest is null || info.Length > MaximumDigestFile) return false;
      using var input = new FileStream(handle, FileAccess.Read);
      return MatchesDigest(input, entry.Digest, token);
    }
    catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
    { return false; }
  }

  private static bool MatchesDigest(Stream input, string expected, CancellationToken token)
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
}
