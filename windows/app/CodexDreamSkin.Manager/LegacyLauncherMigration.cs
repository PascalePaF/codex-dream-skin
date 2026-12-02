using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Restore-only migration for A2 installations. No shortcut discovery,
// creation, routing, process launch or registry interception remains here.
internal static class LegacyLauncherMigration
{
  public static void RestoreForCurrentUser()
  {
    var storePath = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "CodexDreamSkin", "launcher-shortcuts.json");
    var roots = new[]
    {
      Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
      Environment.GetFolderPath(Environment.SpecialFolder.Programs),
      Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"),
    }.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    Restore(storePath, roots);
  }

  internal sealed class ShortcutBackup
  {
    public string Path { get; set; } = string.Empty;
    public byte[] Original { get; set; } = Array.Empty<byte>();
    public byte[] Routed { get; set; } = Array.Empty<byte>();
    public bool Created { get; set; }
  }

  internal sealed class ShortcutManifest
  {
    public int Schema { get; set; } = 1;
    public bool Enabled { get; set; }
    public List<ShortcutBackup> Entries { get; set; } = new();
  }

  internal static void Restore(string storePath, string[] roots)
  {
    if (!File.Exists(storePath)) return;
    using var routingLock = new Mutex(false, @"Local\CodexDreamSkin.ShortcutRouting");
    bool locked;
    try { locked = routingLock.WaitOne(TimeSpan.FromSeconds(10)); }
    catch (AbandonedMutexException) { locked = true; }
    if (!locked) throw new IOException("快捷方式正在更新，请稍后重试。");
    try
    {
      var previous = ReadManifest(storePath);
      if (!previous.Enabled) return;
      foreach (var entry in previous.Entries) ValidateShortcutPath(entry.Path, roots);
      var restored = new List<ShortcutBackup>();
      try
      {
        foreach (var entry in previous.Entries)
        {
          // Preserve user edits and deleted links. Original bytes also cover
          // the official activation link saved for an A2-created shortcut.
          if (!MatchesFile(entry.Path, entry.Routed)) continue;
          WriteAtomically(entry.Path, entry.Original);
          restored.Add(entry);
        }
        previous.Enabled = false;
        WriteAtomically(storePath, JsonSerializer.SerializeToUtf8Bytes(previous,
          new JsonSerializerOptions { WriteIndented = true }));
      }
      catch
      {
        foreach (var entry in restored.AsEnumerable().Reverse())
          if (MatchesFile(entry.Path, entry.Original)) WriteAtomically(entry.Path, entry.Routed);
        throw;
      }
    }
    finally { routingLock.ReleaseMutex(); }
  }

  private static ShortcutManifest ReadManifest(string path)
  {
    if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new IOException("启动方式备份过大。");
    var manifest = JsonSerializer.Deserialize<ShortcutManifest>(File.ReadAllText(path))
      ?? throw new IOException("启动方式备份无法读取。");
    if (manifest.Schema != 1 || manifest.Entries is null || manifest.Entries.Count > 200 ||
        manifest.Entries.Any(entry => entry is null ||
          entry.Original is not { Length: > 0 and <= 131072 } ||
          entry.Routed is not { Length: > 0 and <= 131072 }))
      throw new IOException("启动方式备份格式无效，已保留原快捷方式。");
    return manifest;
  }

  private static bool MatchesFile(string path, byte[] bytes) => File.Exists(path) &&
    new FileInfo(path).Length == bytes.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);

  private static void ValidateShortcutPath(string path, string[] roots)
  {
    var fullPath = Path.GetFullPath(path);
    if (!Path.GetExtension(fullPath).Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
        !roots.Any(root => fullPath.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) +
          Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
      throw new IOException("快捷方式路径超出当前用户的启动入口，未执行修改。");
    var current = fullPath;
    while (true)
    {
      if ((File.Exists(current) || Directory.Exists(current)) &&
          (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("快捷方式路径包含重定向，已保留原文件。");
      if (roots.Any(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
        .Equals(current, StringComparison.OrdinalIgnoreCase))) break;
      current = Path.GetDirectoryName(current) ?? throw new IOException("快捷方式路径无效。");
    }
  }

  private static void WriteAtomically(string path, byte[] bytes)
  {
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      File.WriteAllBytes(temporary, bytes);
      File.Move(temporary, path, true);
    }
    finally { File.Delete(temporary); }
  }
}
