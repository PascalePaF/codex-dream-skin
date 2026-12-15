using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperCacheSnapshot(long TotalBytes, long ImageBytes, long VideoBytes,
  long TemporaryBytes, long ReclaimableBytes, int FileCount);
internal sealed record WallpaperCacheCleanupResult(int DeletedFiles, long FreedBytes, int SkippedFiles)
{
  public IReadOnlyList<string> DeletedPaths { get; init; } = Array.Empty<string>();
  public IReadOnlyList<string> SkippedPaths { get; init; } = Array.Empty<string>();
}

// Intentionally flat and allow-listed. User sources, profiles, saved-scene
// metadata and the native host's original media copies are outside these roots.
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
    SettingsStore.EnsureNoReparsePoints(_root);
    foreach (var name in new[] { "scene-renders", "source-videos", "playback-proxies" })
    {
      token.ThrowIfCancellationRequested(); var directory = Path.Combine(_root, name);
      SettingsStore.EnsureNoReparsePoints(directory);
      if (!Directory.Exists(directory)) continue;
      foreach (var file in new DirectoryInfo(directory).EnumerateFileSystemInfos())
      {
        token.ThrowIfCancellationRequested();
        if (entries.Count >= MaximumFiles) throw new InvalidDataException("缓存文件数量超出维护上限。");
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
          throw new IOException("缓存目录含有链接或重定向路径，未执行清理。");
        // No recursive traversal, even into an apparently ordinary directory.
        if ((file.Attributes & FileAttributes.Directory) != 0) continue;
        if (name == "playback-proxies")
        {
          if (ReadPlaybackEntry((FileInfo)file, protectedSet.Contains(Local(file.FullName))) is not { } entry) continue;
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
        var protect = protectedSet.Contains(Local(file.FullName));
        var digest = media ? file.Name[..64] : null;
        var safe = (temp || (media && facts.Length <= MaximumDigestFile)) && !protect && facts.Links == 1;
        entries.Add(new(file.FullName, facts.Length, facts.Modified, facts.Volume, facts.Identity, digest, temp, protect, safe));
        total = checked(total + facts.Length);
        if (media) { if (file.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase)) images += facts.Length; else videos += facts.Length; }
        if (temp) temporary += facts.Length;
        if (safe) reclaimable += facts.Length;
        if (name == "scene-renders" && ManifestName.IsMatch(file.Name)) manifests.Add(file.FullName);
      }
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
    return new(new(total, images, videos, temporary, reclaimable, entries.Count), entries, sources.ToArray());
  }

  internal WallpaperCacheCleanupResult Delete(Plan plan, CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(plan);
    // Deny ancestor renames while handle-based deletion is in progress. A
    // validated cache directory must not be moved outside the managed tree
    // between the final-path check and the disposition request.
    using var directories = HoldDirectories(plan);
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

  private DirectoryHandles HoldDirectories(Plan plan)
  {
    var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in plan.Entries.Where(entry => entry.Reclaimable))
    {
      ValidateOwnedPath(entry.Path, entry.Temporary);
      for (var directory = new DirectoryInfo(Path.GetDirectoryName(entry.Path)!); directory is not null; directory = directory.Parent)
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

  private static string Local(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
      throw new InvalidDataException("缓存维护只接受完整的本地文件路径。");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
  }
  private static SafeFileHandle Open(string path, bool delete)
  {
    var handle = CreateFile(LocalStoragePath.ForHandle(path), 0x80000000u | (delete ? 0x00010000u : 0u), 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
    if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
    return handle;
  }
  private static FileFacts Facts(SafeFileHandle handle, string expectedPath, bool directory = false)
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
  private static void MarkDeleted(SafeFileHandle handle)
  {
    var disposition = new Disposition { Delete = 1 };
    if (!SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<Disposition>()))
      throw new Win32Exception(Marshal.GetLastWin32Error());
  }
  private sealed record FileFacts(long Length, long Modified, uint Volume, ulong Identity, uint Links);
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
