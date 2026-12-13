using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// This file is linked into Setup as well. Both sides validate the same small
// handoff; no untrusted executable path, shell command or arbitrary arguments.
internal sealed record ManagerUpdateOwnedFile(long Length, string Sha256);
internal sealed record ManagerUpdateManifest(int Schema, string Product, string InstallationId, string Root,
  string Version, Dictionary<string, ManagerUpdateOwnedFile> Files);
internal sealed record ManagerUpdateInstallation(string Root, string Executable, ManagerUpdateManifest Manifest, string ManifestSha256)
{
  public string Cache => ManagerUpdateProtocol.Child(Root, "Updates");
}
internal sealed record ManagerUpdateTicket(int Schema, string Id, string Root, string InstallationId,
  string PreviousVersion, string ManifestSha256, string Version, string SetupPath, long SetupLength,
  string SetupSha256, int ManagerPid, long ManagerStartedUtcTicks, long CreatedUtcTicks,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlaybackSha256 = null);
internal sealed record ManagerUpdateReceipt(int Schema, string Id, bool Ok, string Version, string Message, bool Restarted);
internal sealed record ManagerUpdateDownloadRecord(int Schema, string Version, string FileName, long Length, string Sha256);

internal static class ManagerUpdateProtocol
{
  public const string Product = "PascalePaF.codex-dream-skin.native";
  public const string ManifestName = "codex-dream-skin.install.json";
  public const string ManagerName = @"payload\CodexDreamSkinManager.exe";
  public const long MaxSetupBytes = 512L * 1024 * 1024;
  public static readonly string[] Owned = { ManagerName, "codex-dream-skin.setup.exe", "codex-dream-skin.ico", "codex-dream-skin.LICENSE.txt" };
  public static readonly JsonSerializerOptions Json = new()
  { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12, WriteIndented = true };

  public static string LocalPath(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.IndexOf(':', 2) >= 0 || path.Contains('"') || path.Length > 1024)
      throw new IOException("更新路径必须是本机磁盘上的完整路径。");
    var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
    if (full.Length < 4) throw new IOException("更新不能使用磁盘根目录。");
    Safe(full); return full;
  }
  public static string Child(string root, params string[] names)
  {
    root = LocalPath(root);
    if (names.Length == 0 || names.Any(name => string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
      name.IndexOfAny(new[] { '\\', '/', ':', '"' }) >= 0 || name.EndsWith('.') || name.EndsWith(' ')))
      throw new IOException("更新文件名无效。");
    var path = Path.Combine(new[] { root }.Concat(names).ToArray());
    Safe(path); return path;
  }
  public static void Safe(string path)
  {
    for (var cursor = Path.GetFullPath(path); cursor is not null; cursor = Path.GetDirectoryName(cursor))
    {
      try { if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) throw new IOException("更新不接受目录联接或符号链接。"); }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
    }
  }
  public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
  public static string Hash(string path, CancellationToken cancellation = default)
  {
    Safe(path); using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buffer = new byte[65536];
    while (true) { cancellation.ThrowIfCancellationRequested(); var read = stream.Read(buffer); if (read == 0) break; hash.AppendData(buffer, 0, read); }
    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
  }
  public static void Verify(string path, long length, string digest, CancellationToken cancellation = default)
  {
    Safe(path);
    if (!IsHash(digest) || !File.Exists(path) || new FileInfo(path).Length != length || Hash(path, cancellation) != digest)
      throw new IOException("更新校验未通过，当前版本保持不变。");
  }
  public static T Read<T>(string path, int limit = 32768)
  {
    Safe(path); using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is < 1 || stream.Length > limit) throw new InvalidDataException("更新记录大小无效。");
    using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 12 });
    NoDuplicates(document.RootElement);
    return document.RootElement.Deserialize<T>(Json) ?? throw new InvalidDataException("更新记录无效。");
  }
  internal static void NoDuplicates(JsonElement value)
  {
    if (value.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.Ordinal);
      foreach (var property in value.EnumerateObject())
      { if (!names.Add(property.Name)) throw new InvalidDataException("更新记录包含重复字段。"); NoDuplicates(property.Value); }
    }
    else if (value.ValueKind == JsonValueKind.Array) foreach (var child in value.EnumerateArray()) NoDuplicates(child);
  }
  public static void WriteNew<T>(string path, T value, int limit = 32768)
  {
    Safe(path); var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
    if (bytes.Length > limit) throw new InvalidDataException("更新记录过大。");
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    stream.Write(bytes); stream.Flush(true);
  }
  public static ManagerUpdateInstallation Inspect(string executable, string? expectedVersion = null, CancellationToken cancellation = default)
  {
    executable = LocalPath(executable);
    var payload = Path.GetDirectoryName(executable)!;
    var root = Path.GetDirectoryName(payload) ?? throw new IOException("便携运行不支持自动安装，请使用正式安装包。");
    if (Path.GetFileName(payload) != "payload" || Path.GetFileName(executable) != "CodexDreamSkinManager.exe")
      throw new IOException("便携运行不支持自动安装，请使用正式安装包。");
    var manifestPath = Child(root, ManifestName);
    if (!File.Exists(manifestPath)) throw new IOException("便携运行不支持自动安装，请使用正式安装包。");
    var manifest = Read<ManagerUpdateManifest>(manifestPath);
    if (manifest.Schema != 1 || manifest.Product != Product || !Guid.TryParseExact(manifest.InstallationId, "N", out _) ||
      !string.Equals(LocalPath(manifest.Root), root, StringComparison.OrdinalIgnoreCase) || !GitHubUpdateVersion.TryParse(manifest.Version, out _) ||
      (expectedVersion is not null && manifest.Version != expectedVersion) || manifest.Files is null || manifest.Files.Count != Owned.Length ||
      manifest.Files.Keys.Any(name => !Owned.Contains(name, StringComparer.Ordinal)) ||
      manifest.Files.Values.Any(file => file is null || file.Length is < 1 or > 2L * 1024 * 1024 * 1024 || !IsHash(file.Sha256)))
      throw new InvalidDataException("安装清单无法确认当前程序身份，已停止自动安装。");
    foreach (var file in manifest.Files)
      Verify(Path.Combine(root, file.Key), file.Value.Length, file.Value.Sha256, cancellation);
    return new(root, executable, manifest, Hash(manifestPath, cancellation));
  }
  public static string SetupName(string version)
  { _ = GitHubUpdateVersion.Parse(version); return $"codex-dream-skin-setup-{version}-win-x64.exe"; }
  public static string DownloadPath(ManagerUpdateInstallation installation, string version, string digest)
  {
    if (!IsHash(digest)) throw new InvalidDataException("更新摘要无效。");
    return Child(installation.Cache, "Downloads", version + "-" + digest[..16], SetupName(version));
  }
  public static string TicketPath(ManagerUpdateTicket ticket) => Child(Child(ticket.Root, "Updates"), "handoff-" + ticket.Id + ".json");
  public static string ReceiptPath(ManagerUpdateTicket ticket) => Child(Child(ticket.Root, "Updates"), "result-" + ticket.Id + ".json");
  public static void PruneInstalledDownloads(ManagerUpdateInstallation installation, CancellationToken cancellation = default)
  {
    var root = Child(installation.Cache, "Downloads"); if (!Directory.Exists(root)) return;
    foreach (var directory in Directory.EnumerateDirectories(root).Take(33))
    {
      cancellation.ThrowIfCancellationRequested();
      try
      {
        Safe(directory); var recordPath = Child(directory, "download.json"); if (!File.Exists(recordPath)) continue;
        var recordHash = Hash(recordPath); var record = Read<ManagerUpdateDownloadRecord>(recordPath);
        if (record.Schema != 1 || !GitHubUpdateVersion.TryParse(record.Version, out var version) ||
          version.CompareTo(GitHubUpdateVersion.Parse(installation.Manifest.Version)) > 0 || record.FileName != SetupName(record.Version) ||
          !IsHash(record.Sha256) || record.Length is < 1 or > MaxSetupBytes ||
          !string.Equals(DownloadPath(installation, record.Version, record.Sha256), Child(directory, record.FileName), StringComparison.OrdinalIgnoreCase)) continue;
        var file = Child(directory, record.FileName);
        Verify(file, record.Length, record.Sha256, cancellation); File.Delete(file);
        if (Hash(recordPath) == recordHash) File.Delete(recordPath);
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, recursive: false);
      }
      // A Setup that just started this manager may still hold its image open.
      // Unknown, changed or locked files are retained; no recursive cleanup.
      catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
    }
  }
  public static ManagerUpdateTicket ReadTicket(string path, string executingSetup, CancellationToken cancellation = default)
  {
    path = LocalPath(path);
    var ticket = Read<ManagerUpdateTicket>(path);
    if (ticket.Schema != 1 || !Guid.TryParseExact(ticket.Id, "N", out _) || !Guid.TryParseExact(ticket.InstallationId, "N", out _) ||
        !IsHash(ticket.ManifestSha256) || !IsHash(ticket.SetupSha256) || ticket.SetupLength is < 1 or > MaxSetupBytes ||
        ticket.ManagerPid <= 0 || ticket.ManagerStartedUtcTicks <= 0 ||
        (ticket.PlaybackSha256 is not null && !IsHash(ticket.PlaybackSha256)) ||
        !GitHubUpdateVersion.TryParse(ticket.Version, out var next) || !GitHubUpdateVersion.TryParse(ticket.PreviousVersion, out var old) || next.CompareTo(old) <= 0 ||
        ticket.CreatedUtcTicks < DateTime.UtcNow.AddMinutes(-15).Ticks || ticket.CreatedUtcTicks > DateTime.UtcNow.AddMinutes(1).Ticks ||
        !string.Equals(path, TicketPath(ticket), StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(LocalPath(executingSetup), LocalPath(ticket.SetupPath), StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("自动更新交接信息无效或已过期。");
    var installation = Inspect(Path.Combine(ticket.Root, ManagerName), ticket.PreviousVersion, cancellation);
    if (installation.Manifest.InstallationId != ticket.InstallationId || installation.ManifestSha256 != ticket.ManifestSha256 ||
        !string.Equals(DownloadPath(installation, ticket.Version, ticket.SetupSha256), ticket.SetupPath, StringComparison.OrdinalIgnoreCase))
      throw new IOException("安装身份已改变，已停止自动更新。");
    Verify(ticket.SetupPath, ticket.SetupLength, ticket.SetupSha256, cancellation);
    return ticket;
  }
}
