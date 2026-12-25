using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using static CodexDreamSkin.Manager.CacheFileHandles;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperCacheSnapshot(long TotalBytes, long ImageBytes, long VideoBytes,
  long TemporaryBytes, long ReclaimableBytes, int FileCount)
{
  internal long ProtectedOutsidePlan { get; init; }
}
internal sealed record WallpaperCacheCleanupResult(int DeletedFiles, long FreedBytes, int SkippedFiles)
{
  public IReadOnlyList<string> DeletedPaths { get; init; } = Array.Empty<string>();
  public IReadOnlyList<string> SkippedPaths { get; init; } = Array.Empty<string>();
}

// The deletion plan is intentionally flat and allow-listed. The total usage
// also includes read-only metadata, live copies and unrecognized directories.
internal sealed partial class WallpaperCacheMaintenance
{
  private const int MaximumFiles = 100000;
  private const long MaximumDigestFile = 128L * 1024 * 1024;
  private static readonly Regex MediaName = new("^[a-fA-F0-9]{64}\\.(png|mp4|webm)$", RegexOptions.CultureInvariant);
  private static readonly Regex SceneTemporary = new("^\\.(render-[a-fA-F0-9]{32}\\.tmp\\.png|video-[a-fA-F0-9]{32}\\.tmp\\.mp4|(capture|manifest|video-manifest)-[a-fA-F0-9]{32}\\.tmp)$", RegexOptions.CultureInvariant);
  private static readonly Regex SourceTemporary = new("^\\.source-video-[a-fA-F0-9]{32}\\.tmp$", RegexOptions.CultureInvariant);
  private static readonly Regex ManifestName = new("^[a-fA-F0-9]{64}(\\.video)?\\.json$", RegexOptions.CultureInvariant);
  private readonly string _root;
  internal WallpaperCacheMaintenance(string root) { _root = Local(root); SettingsStore.EnsureNoReparsePoints(_root); }

  internal sealed record Entry(string Path, long Length, long Modified, uint Volume, ulong Identity, string? Digest,
    bool Temporary, bool Protected, bool Reclaimable);
  internal sealed record Plan(WallpaperCacheSnapshot Snapshot, IReadOnlyList<Entry> Entries, IReadOnlyList<string> SourcePaths);

  internal Plan Inspect(IReadOnlyCollection<string> protectedPaths, CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(protectedPaths);
    if (protectedPaths.Count > MaximumFiles) throw new InvalidDataException("受保护文件数量超出缓存维护上限。");
    return ReadStableInventory(() => InspectOnce(protectedPaths, token), token);
  }

  // A concurrent writer or a pending delete can leave a transient name in
  // directory enumeration. Never splice a partial inventory into a cleanup
  // plan. Restart only the read, and still require a matching confirmation.
  internal static Plan ReadStableInventory(Func<Plan> read, CancellationToken token)
  {
    for (var attempt = 0; ; attempt++)
    {
      token.ThrowIfCancellationRequested();
      try { return read(); }
      catch (Exception error) when (error is Win32Exception { NativeErrorCode: 2 or 3 } or
                                           FileNotFoundException or DirectoryNotFoundException)
      {
        if (attempt >= 3)
          throw new IOException("缓存文件仍在变化，未执行清理。请稍后重新预览。", error);
        if (token.WaitHandle.WaitOne(15 << attempt)) token.ThrowIfCancellationRequested();
      }
    }
  }

  private Plan InspectOnce(IReadOnlyCollection<string> protectedPaths, CancellationToken token)
  {
    var protectedSet = new HashSet<string>(protectedPaths.Select(Local), StringComparer.OrdinalIgnoreCase);
    var entries = new List<Entry>(); var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var manifests = new List<string>(); long total = 0, images = 0, videos = 0, temporary = 0, reclaimable = 0;
    var roots = new[] { "scene-renders", "source-videos", "playback-proxies" }
      .ToDictionary(name => Path.Combine(_root, name), StringComparer.Ordinal);
    var count = 0; long pinnedOutside = 0;
    foreach (var file in WallpaperCacheUsage.Files(_root, token))
    {
      token.ThrowIfCancellationRequested();
      count++;
      var protect = protectedSet.Contains(file.FullName);
      // Only exact immediate parents may contribute entries. A nested folder
      // named scene-renders is never a second cleanup root.
      if (!roots.TryGetValue(file.DirectoryName!, out var name))
      {
        total = checked(total + file.Length);
        if (protect) pinnedOutside += file.Length;
        continue;
      }
      if (name == "playback-proxies")
      {
        if (ReadPlaybackEntry(file, protect) is not { } entry)
        {
          total = checked(total + file.Length);
          if (protect) pinnedOutside += file.Length;
          continue;
        }
        entries.Add(entry);
        total = checked(total + entry.Length);
        if (entry.Temporary) temporary += entry.Length; else videos += entry.Length;
        if (entry.Reclaimable) reclaimable += entry.Length;
        continue;
      }
      SettingsStore.EnsureNoReparsePoints(file.FullName);
      using var handle = Open(file.FullName, delete: false);
      var facts = Facts(handle, file.FullName);
      var media = MediaName.IsMatch(file.Name) && (name == "scene-renders" || !file.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase));
      var temp = (name == "scene-renders" ? SceneTemporary : SourceTemporary).IsMatch(file.Name);
      var digest = media ? file.Name[..64] : null;
      var safe = (temp || (media && facts.Length <= MaximumDigestFile)) && !protect && facts.Links == 1;
      entries.Add(new(file.FullName, facts.Length, facts.Modified, facts.Volume, facts.Identity, digest, temp, protect, safe));
      total = checked(total + facts.Length);
      if (media) { if (file.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase)) images += facts.Length; else videos += facts.Length; }
      if (temp) temporary += facts.Length;
      if (safe) reclaimable += facts.Length;
      if (name == "scene-renders" && ManifestName.IsMatch(file.Name)) manifests.Add(file.FullName);
    }
    var candidates = new HashSet<string>(entries.Where(entry => entry.Reclaimable && !entry.Temporary)
      .Select(entry => Path.GetFileNameWithoutExtension(entry.Path)), StringComparer.OrdinalIgnoreCase);
    foreach (var manifest in manifests)
    {
      token.ThrowIfCancellationRequested();
      // This is only a queue-suppression hint. Never delete a source or follow
      // a path supplied by an index; indexes themselves remain intact.
      using var handle = Open(manifest, delete: false); var facts = Facts(handle, manifest);
      if (facts.Length is < 1 or > 16384) continue;
      using var stream = new FileStream(handle, FileAccess.Read);
      try
      {
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object) continue;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (json.EnumerateObject().Any(field => !fields.Add(field.Name))) continue;
        var fieldName = manifest.EndsWith(".video.json", StringComparison.OrdinalIgnoreCase) ? "VideoSha256" : "ImageSha256";
        if (json.TryGetProperty(fieldName, out var hash) && hash.ValueKind == JsonValueKind.String && candidates.Contains(hash.GetString() ?? "") &&
            json.TryGetProperty("SourcePath", out var source) && source.ValueKind == JsonValueKind.String)
          sources.Add(Local(source.GetString()!));
      }
      catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException) { /* Unknown index is retained. */ }
    }
    return new(new(total, images, videos, temporary, reclaimable, count) { ProtectedOutsidePlan = pinnedOutside },
      entries, sources.ToArray());
  }

  internal WallpaperCacheCleanupResult Delete(Plan plan, CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(plan);
    // Deny ancestor renames while handle-based deletion is in progress. A
    // validated cache directory must not be moved outside the managed tree
    // between the final-path check and the disposition request.
    var candidates = plan.Entries.Where(entry => entry.Reclaimable);
    foreach (var entry in candidates) ValidateOwnedPath(entry.Path, entry.Temporary);
    using var directories = HoldParents(candidates.Select(entry => entry.Path));
    var deleted = new List<string>(); var skipped = new List<string>(); long freed = 0;
    foreach (var entry in plan.Entries)
    {
      token.ThrowIfCancellationRequested();
      if (!entry.Reclaimable) { skipped.Add(entry.Path); continue; }
      try
      {
        ValidateOwnedPath(entry.Path, entry.Temporary);
        SettingsStore.EnsureNoReparsePoints(_root); SettingsStore.EnsureNoReparsePoints(entry.Path);
        // DELETE access plus sharing only reads prevents replacement/writes
        // between identity/hash verification and handle-based deletion.
        using var handle = Open(entry.Path, delete: true);
        var facts = Facts(handle, entry.Path);
        if (facts.Length != entry.Length || facts.Modified != entry.Modified || facts.Volume != entry.Volume ||
            facts.Identity != entry.Identity || facts.Links != 1) { skipped.Add(entry.Path); continue; }
        if (entry.Digest is not null)
        {
          using var stream = new FileStream(handle, FileAccess.Read);
          if (stream.Length > MaximumDigestFile) { skipped.Add(entry.Path); continue; }
          if (!MatchesDigest(stream, entry.Digest, token))
          { skipped.Add(entry.Path); continue; }
          token.ThrowIfCancellationRequested(); _ = Facts(handle, entry.Path);
          MarkDeleted(handle);
        }
        else { token.ThrowIfCancellationRequested(); MarkDeleted(handle); }
        // Handle disposal completes deletion. The stream, when used, owns the
        // same SafeFileHandle and is already disposed before reporting success.
        handle.Dispose();
        if (File.Exists(entry.Path)) { skipped.Add(entry.Path); continue; }
        deleted.Add(entry.Path); freed = checked(freed + entry.Length);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
      { skipped.Add(entry.Path); }
    }
    return new(deleted.Count, freed, skipped.Count) { DeletedPaths = deleted, SkippedPaths = skipped };
  }

  private void ValidateOwnedPath(string path, bool temporary)
  {
    var full = Local(path); var parent = Path.GetDirectoryName(full);
    var scene = string.Equals(parent, Path.Combine(_root, "scene-renders"), StringComparison.OrdinalIgnoreCase);
    var video = string.Equals(parent, Path.Combine(_root, "source-videos"), StringComparison.OrdinalIgnoreCase);
    var name = Path.GetFileName(full);
    if (string.Equals(parent, Path.Combine(_root, "playback-proxies"), StringComparison.OrdinalIgnoreCase) &&
        (temporary ? WallpaperPlaybackProxy.IsTemporary(name) : WallpaperPlaybackProxy.IsComplete(name))) return;
    if ((!scene && !video) || !(temporary ? (scene ? SceneTemporary : SourceTemporary).IsMatch(name) : MediaName.IsMatch(name)) ||
        (video && !temporary && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
      throw new IOException("清理计划包含非受管缓存路径。");
  }

  private static Entry? ReadPlaybackEntry(FileInfo file, bool protect)
  {
    var temporary = WallpaperPlaybackProxy.IsTemporary(file.Name);
    if (!temporary && !WallpaperPlaybackProxy.IsComplete(file.Name)) return null;
    SettingsStore.EnsureNoReparsePoints(file.FullName);
    try
    {
      // Requesting DELETE access without marking the file for deletion tells
      // us if an active player or the encoder holds a non-deletable lease.
      using var handle = Open(file.FullName, delete: true);
      var facts = Facts(handle, file.FullName);
      protect |= temporary && DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromDays(1);
      return new(file.FullName, facts.Length, facts.Modified, facts.Volume, facts.Identity,
        temporary ? null : WallpaperPlaybackProxy.OutputDigest(file.Name), temporary, protect, !protect && facts.Links == 1 && (temporary || facts.Length <= MaximumDigestFile));
    }
    catch (Win32Exception error) when (error.NativeErrorCode is 32 or 33 or 5)
    {
      return new(file.FullName, file.Length, 0, 0, 0, null, temporary, true, false);
    }
    catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return null; }
  }

  internal static bool RemovePlaybackCopy(string directory, FileInfo file, bool temporary, CancellationToken token)
  {
    var root = Directory.GetParent(directory);
    if (root is null || !Path.GetFileName(directory).Equals("playback-proxies", StringComparison.Ordinal) ||
        !string.Equals(file.DirectoryName, directory, StringComparison.OrdinalIgnoreCase)) return false;
    var maintenance = new WallpaperCacheMaintenance(root.FullName);
    var entry = ReadPlaybackEntry(file, false);
    if (entry is null || !entry.Reclaimable || entry.Temporary != temporary) return false;
    return maintenance.Delete(new(new(0, 0, 0, 0, entry.Length, 1), [entry], []), token).DeletedFiles == 1;
  }
}
