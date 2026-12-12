using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Setup;

internal static class InstallFiles
{
  public const string ProductId = "PascalePaF.codex-dream-skin.native";
  public const string Manager = @"payload\CodexDreamSkinManager.exe";
  public const string Setup = "codex-dream-skin.setup.exe";
  public const string Icon = "codex-dream-skin.ico";
  public const string License = "codex-dream-skin.LICENSE.txt";
  public const string Manifest = "codex-dream-skin.install.json";
  public const string ReinstallReceipt = "codex-dream-skin.reinstall";
  public const string DefaultRoot = @"D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin\App";
  public static readonly string[] Owned = { Manager, Setup, Icon, License };
  public static readonly JsonSerializerOptions Json = new()
  { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 10 };

  public static string Root(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
      path.IndexOf(':', 2) >= 0 || path.Contains('"')) throw new IOException("请选择本机磁盘上的独立程序文件夹。");
    var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
    if (full.Length < 4 || full.Length > 210 || full.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
      throw new IOException("不能把磁盘根目录作为程序文件夹。");
    foreach (var system in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
      Environment.GetFolderPath(Environment.SpecialFolder.System), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) })
      if (!string.IsNullOrEmpty(system) && full.Equals(Path.GetFullPath(system).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        throw new IOException("请选择独立的程序文件夹。");
    Safe(full); return full;
  }
  public static string At(string root, string relative)
  {
    if (!Owned.Contains(relative, StringComparer.Ordinal) && relative != Manifest && relative != ReinstallReceipt)
      throw new IOException("安装清单包含不属于程序的文件。");
    var path = Path.GetFullPath(Path.Combine(root, relative));
    if (!path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("安装路径越界。");
    Safe(path); return path;
  }
  public static void Safe(string path)
  {
    for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
    {
      try
      {
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
          throw new IOException("为保护已有数据，安装器不接受目录联接或符号链接。");
      }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
    }
  }
  public static string Hash(string path)
  { Safe(path); using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
  public static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
  public static InstallManifest? ReadManifest(string root)
  {
    var path = At(root, Manifest);
    if (!File.Exists(path)) return null;
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is < 1 or > 32768) throw new IOException("安装清单大小无效。");
    var manifest = JsonSerializer.Deserialize<InstallManifest>(stream, Json) ?? throw new IOException("安装清单无效。");
    if (manifest.Schema != 1 || manifest.Product != ProductId || !Guid.TryParseExact(manifest.InstallationId, "N", out _) ||
      !string.Equals(Root(manifest.Root), root, StringComparison.OrdinalIgnoreCase) || manifest.Files is null || manifest.Files.Count != Owned.Length ||
      manifest.Files.Keys.Any(name => !Owned.Contains(name, StringComparer.Ordinal)) ||
      manifest.Files.Values.Any(file => file is null || file.Length is < 1 or > 2L * 1024 * 1024 * 1024 || !IsHash(file.Sha256)))
      throw new IOException("安装清单不能确认此目录的程序归属。");
    return manifest;
  }
  public static void Verify(string path, OwnedFile expected)
  {
    Safe(path);
    if (!File.Exists(path) || new FileInfo(path).Length != expected.Length || Hash(path) != expected.Sha256)
      throw new IOException("程序文件已发生变化，安装器已停止，以免覆盖其他文件：" + Path.GetFileName(path));
  }
  public static OwnedFile Describe(string path) => new(new FileInfo(path).Length, Hash(path));
  // An uninstalled directory has no active manifest. Only the same Windows
  // account, product and exact original root may reuse its retained files.
  // This proof never authorizes replacing a file or contacting a process.
  private static readonly byte[] ReceiptPurpose = Encoding.UTF8.GetBytes(ProductId + "/reinstall/v1");
  private static byte[] ReceiptRoot(string root) => Encoding.UTF8.GetBytes(root.ToUpperInvariant());
  private static OwnedFile DescribeReceipt(byte[] bytes) =>
    new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
  public static OwnedFile WriteReinstallReceipt(string root, string workspace)
  {
    var path = At(root, ReinstallReceipt); var staged = At(workspace, ReinstallReceipt);
    var bytes = ProtectedData.Protect(ReceiptRoot(root), ReceiptPurpose, DataProtectionScope.CurrentUser);
    var entry = DescribeReceipt(bytes);
    using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    { output.Write(bytes); output.Flush(flushToDisk: true); }
    Verify(staged, entry);
    try { Safe(path); File.Move(staged, path); }
    catch { DeleteVerified(staged, entry); throw; }
    return entry;
  }
  public static OwnedFile? ReadReinstallReceipt(string root)
  {
    var path = At(root, ReinstallReceipt);
    if (!File.Exists(path)) return null;
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    const string invalid = "无法核验原安装目录。请保留原文件，选择其他空文件夹安装。";
    if (input.Length is < 1 or > 4096) throw new IOException(invalid);
    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
    try
    {
      var original = ProtectedData.Unprotect(bytes, ReceiptPurpose, DataProtectionScope.CurrentUser);
      if (!original.SequenceEqual(ReceiptRoot(root))) throw new IOException(invalid);
    }
    catch (CryptographicException error) { throw new IOException(invalid, error); }
    return DescribeReceipt(bytes);
  }
  public static void DeleteVerified(string path, OwnedFile expected)
  { Verify(path, expected); File.Delete(path); }
  public static void TryDeleteEmpty(string path)
  {
    try
    {
      Safe(path);
      if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path, recursive: false);
    }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }
}

internal sealed record OwnedFile(long Length, string Sha256);
internal sealed record InstallManifest(int Schema, string Product, string InstallationId, string Root,
  string Version, Dictionary<string, OwnedFile> Files);
internal sealed record PackageMetadata(string Version, string ManagerSha256, string IconSha256,
  string LicenseSha256, string[] LegacyManagerSha256);
internal sealed record SetupProgress(double Percent, string Message);

internal sealed class SetupPayload
{
  public required PackageMetadata Metadata { get; init; }
  public required Func<string, Stream> Open { get; init; }
  public required string SelfPath { get; init; }
  public static SetupPayload Embedded()
  {
    var assembly = Assembly.GetExecutingAssembly();
    Stream Resource(string name) => assembly.GetManifestResourceStream(name) ?? throw new IOException("安装包不完整，请重新下载。");
    using var metadataStream = Resource("Setup.Metadata");
    var metadata = JsonSerializer.Deserialize<PackageMetadata>(metadataStream, InstallFiles.Json) ?? throw new IOException("安装包信息无效。");
    if (string.IsNullOrWhiteSpace(metadata.Version) || metadata.Version.Length > 64 ||
      new[] { metadata.ManagerSha256, metadata.IconSha256, metadata.LicenseSha256 }.Any(hash => !InstallFiles.IsHash(hash)) ||
      metadata.LegacyManagerSha256 is null || metadata.LegacyManagerSha256.Length > 32 || metadata.LegacyManagerSha256.Any(hash => !InstallFiles.IsHash(hash)))
      throw new IOException("安装包校验信息无效。");
    return new SetupPayload { Metadata = metadata, SelfPath = Environment.ProcessPath ?? throw new IOException("无法识别安装器路径。"),
      Open = name => Resource(name switch { InstallFiles.Manager => "Setup.Manager", InstallFiles.Icon => "DreamSkin.Brand.Icon.ico",
        InstallFiles.License => "Setup.License", _ => throw new IOException("未知程序资源。") }) };
  }
}
