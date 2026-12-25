using System.ComponentModel;
using System.Text.Json;
using static CodexDreamSkin.Manager.CacheFileHandles;
using static CodexDreamSkin.Manager.ManagerUpdateProtocol;

namespace CodexDreamSkin.Manager;

internal static class ManagerUpdateMaintenance
{
  internal const long Capacity = 1536L * 1024 * 1024;
  private const int MaximumDirectories = 32;
  private const int MaximumEntries = 128;
  private const int KeepReceipts = 3;
  private static IOException Full() => new("更新缓存剩余空间不足，请检查已用过的安装包后重试。");
  internal static long Reserve(long available, long length) =>
    length >= 0 && length <= available ? available - length : throw Full();

  // A second manager must not count half a download, remove a package as it
  // is reused, or start its own download against the same remaining capacity.
  internal static FileStream Acquire(ManagerUpdateInstallation installation)
  {
    var cache = installation.Cache;
    Directory.CreateDirectory(cache);
    return new FileStream(Child(cache, "downloads.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  internal static void Run(ManagerUpdateInstallation installation, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    try
    {
      using var lease = Acquire(installation);
      using var manifest = HoldManifest(installation, token);
      PruneInstalledDownloads(installation, token);
      PruneHistory(installation, token);
    }
    // Maintenance is optional, including during an update restart. An open
    // Setup or locked record must not disable subsequent checks.
    catch (Exception error) when (Retain(error)) { }
  }

  private static FileStream HoldManifest(ManagerUpdateInstallation installation, CancellationToken token)
  {
    var file = File.OpenRead(Child(installation.Root, ManifestName));
    try
    {
      if (file.Length is < 1 or > 32768 || !MatchesDigest(file, installation.ManifestSha256, token))
        throw new IOException("安装清单已变化，已停止维护更新缓存。");
      return file;
    }
    catch { file.Dispose(); throw; }
  }

  // Caller holds the download lease. Include the incoming setup and its
  // ownership record in the limits before creating another version directory.
  internal static bool PrepareDownload(ManagerUpdateInstallation installation, GitHubUpdateRelease release, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    using var manifest = HoldManifest(installation, token);
    // A Setup may still have held its image open during startup.
    PruneInstalledDownloads(installation, token);
    var root = Child(installation.Cache, "Downloads");
    var target = Path.GetDirectoryName(DownloadPath(installation, release.Version, release.Setup.Sha256))!;
    var record = Child(target, "download.json");
    var existing = File.Exists(record);
    if (existing && Read<ManagerUpdateDownloadRecord>(record) != release.Record)
      throw new IOException("更新缓存归属记录不一致。");
    Directory.CreateDirectory(root); Safe(root);
    var remaining = Reserve(Capacity, release.Setup.Size);
    if (!existing) remaining = Reserve(remaining, JsonSerializer.SerializeToUtf8Bytes(release.Record, Json).Length);
    var createTarget = !Directory.Exists(target);
    var directories = createTarget ? 1 : 0;
    var entries = directories + (existing ? 1 : 2);
    var targetFiles = existing ? 1 : 2;
    void CountFile(string path)
    {
      if (++entries > MaximumEntries) throw Full();
      remaining = Reserve(remaining, new FileInfo(path).Length);
    }
    foreach (var entry in Directory.EnumerateFileSystemEntries(root))
    {
      token.ThrowIfCancellationRequested();
      Safe(entry);
      if (!Directory.Exists(entry)) { CountFile(entry); continue; }
      if (++directories > MaximumDirectories || ++entries > MaximumEntries) throw Full();
      foreach (var file in Directory.EnumerateFileSystemEntries(entry))
      {
        Safe(file);
        if (Directory.Exists(file)) throw new IOException("更新缓存目录结构异常。");
        CountFile(file);
        if (string.Equals(entry, target, StringComparison.OrdinalIgnoreCase) && ++targetFiles > 16)
          throw new IOException("更新缓存包含过多未完成文件，请检查更新文件夹后重试。");
      }
    }
    Directory.CreateDirectory(target); Safe(target);
    return createTarget;
  }

  internal static void RemoveIfEmpty(string directory)
  {
    try
    {
      using var parents = HoldParents([directory]);
      Safe(directory);
      if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, recursive: false);
    }
    catch (Exception error) when (Retain(error)) { }
  }

  internal static void DiscardUnpublished(string path, FileFacts completed)
  {
    try
    {
      using var handle = Open(path, delete: true);
      var current = Facts(handle, path);
      if (current.Links == 1 && current.Identity == completed.Identity && current.Volume == completed.Volume &&
          current.Length == completed.Length && current.Modified == completed.Modified)
        MarkDeleted(handle);
    }
    catch (Exception error) when (Retain(error)) { }
  }

  private static void PruneInstalledDownloads(ManagerUpdateInstallation installation, CancellationToken token)
  {
    var root = Child(installation.Cache, "Downloads");
    if (!Directory.Exists(root)) return;
    var current = GitHubUpdateVersion.Parse(installation.Manifest.Version);
    var remaining = Capacity;
    foreach (var directory in Directory.EnumerateDirectories(root).Take(MaximumDirectories + 1))
    {
      token.ThrowIfCancellationRequested();
      try
      {
        var path = Child(directory, "download.json");
        if (!File.Exists(path)) continue;
        using (HoldParents([path]))
        using (var owner = OpenSingle(path))
        {
          var record = Read<ManagerUpdateDownloadRecord>(owner);
          if (record.Schema != 1 || !GitHubUpdateVersion.TryParse(record.Version, out var version) ||
              version.CompareTo(current) > 0 || record.FileName != SetupName(record.Version) || !IsHash(record.Sha256) ||
              record.Length is < 1 or > MaxSetupBytes || record.Length > remaining) continue;
          var setup = DownloadPath(installation, record.Version, record.Sha256);
          if (!string.Equals(Path.GetDirectoryName(setup), directory, StringComparison.OrdinalIgnoreCase)) continue;
          using var file = OpenSingle(setup);
          if (file.Length != record.Length) continue;
          remaining -= file.Length;
          if (!MatchesDigest(file, record.Sha256, token)) continue;
          token.ThrowIfCancellationRequested();
          MarkDeleted(file.SafeFileHandle);
          MarkDeleted(owner.SafeFileHandle);
        }
        // Never recurse, even into a correctly named package directory.
        RemoveIfEmpty(directory);
      }
      catch (Exception error) when (Retain(error)) { }
    }
  }

  private sealed record Claim(string Id, string Version);

  private static void PruneHistory(ManagerUpdateInstallation installation, CancellationToken token)
  {
    var cache = installation.Cache;
    var current = GitHubUpdateVersion.Parse(installation.Manifest.Version);
    var cutoff = DateTime.UtcNow.AddDays(-7);
    var candidates = new List<ManagerUpdateTicket>();
    var paths = Directory.EnumerateFiles(cache, "handoff-*.json").Take(257).ToArray();
    if (paths.Length > 256) return; // Never rank an incomplete inventory.
    foreach (var path in paths)
    {
      token.ThrowIfCancellationRequested();
      try
      {
        var ticket = Read<ManagerUpdateTicket>(path);
        if (!ValidTicket(ticket) || ticket.InstallationId != installation.Manifest.InstallationId ||
            !string.Equals(ticket.Root, installation.Root, StringComparison.OrdinalIgnoreCase) ||
            ticket.CreatedUtcTicks < ticket.ManagerStartedUtcTicks || ticket.CreatedUtcTicks > DateTime.UtcNow.Ticks ||
            GitHubUpdateVersion.Parse(ticket.Version).CompareTo(current) > 0 ||
            Path.GetFileName(path) != "handoff-" + ticket.Id + ".json" ||
            !string.Equals(ticket.SetupPath, DownloadPath(installation, ticket.Version, ticket.SetupSha256), StringComparison.OrdinalIgnoreCase))
          continue;
        if (Completed(Read<ManagerUpdateReceipt>(ReceiptPath(ticket)), ticket)) candidates.Add(ticket);
      }
      catch (Exception error) when (Retain(error)) { }
    }

    foreach (var ticket in candidates.OrderByDescending(ticket => ticket.CreatedUtcTicks).Skip(KeepReceipts))
    {
      token.ThrowIfCancellationRequested();
      if (ticket.CreatedUtcTicks >= cutoff.Ticks || ticket.Version == installation.Manifest.Version) continue;
      try
      {
        // A playback snapshot can be the only surviving copy of a draft.
        // Never touch it, its ticket or any incomplete or failed handoff.
        var id = ticket.Id;
        var handoff = TicketPath(ticket);
        using var parents = HoldParents([handoff]);
        using var original = OpenSingle(handoff, cutoff);
        using var result = OpenSingle(ReceiptPath(ticket), cutoff);
        using var claimed = OpenSingle(Child(cache, "claimed-" + id + ".json"), cutoff);
        using var resumed = ticket.PlaybackSha256 is null ? null : OpenSingle(Child(cache, "resumed-" + id + ".json"), cutoff);
        var marker = new Claim(id, ticket.Version);
        if (Read<ManagerUpdateTicket>(original) != ticket || !Completed(Read<ManagerUpdateReceipt>(result), ticket) ||
            Read<Claim>(claimed) != marker || (resumed is not null && Read<Claim>(resumed) != marker) ||
            File.Exists(Child(cache, "playback-" + id + ".json"))) continue;
        token.ThrowIfCancellationRequested();
        MarkDeleted(original.SafeFileHandle);
        if (resumed is not null) MarkDeleted(resumed.SafeFileHandle);
        MarkDeleted(claimed.SafeFileHandle);
        MarkDeleted(result.SafeFileHandle);
      }
      catch (Exception error) when (Retain(error)) { }
    }

    static bool Completed(ManagerUpdateReceipt result, ManagerUpdateTicket ticket) =>
      result is { Schema: 1, Ok: true, Restarted: true, Message.Length: > 0 and <= 800 } &&
      result.Id == ticket.Id && result.Version == ticket.Version;
  }

  private static FileStream OpenSingle(string path, DateTime? cutoff = null)
  {
    var handle = Open(path, delete: true);
    try
    {
      var info = Facts(handle, path);
      if (info.Links != 1 || (cutoff.HasValue && (info.Modified <= 0 || info.Modified >= cutoff.Value.ToFileTimeUtc())))
        throw new IOException("更新缓存文件仍需保留。");
      return new FileStream(handle, FileAccess.Read);
    }
    catch { handle.Dispose(); throw; }
  }

  private static bool Retain(Exception error) =>
    error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or Win32Exception;
}
