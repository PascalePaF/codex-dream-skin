using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Opt-in. Only edit an existing pair of desktop chrome tables. Reject unknown
// layouts instead of reserializing a TOML file that also holds unrelated settings.
internal sealed class DesktopThemeFile(string config, string recovery)
{
  private sealed record Snapshot(string[] Original, string[] Previous, string[] Last);
  private static readonly UTF8Encoding Utf8 = new(false, true);
  private static readonly string[] Roles = ["accent", "accentSource", "surface", "ink", "skill", "diffAdded", "diffRemoved"];
  private static readonly Regex Header = new(@"^\s*\[\s*desktop\.appearance(Dark|Light)ChromeTheme(\.semanticColors)?\s*\]\s*(?:#.*)?$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  private static readonly Regex Field = new("^\\s*([A-Za-z]+)\\s*=\\s*\"([#A-Za-z0-9]+)\"\\s*(?:#.*)?$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

  internal static DesktopThemeFile ForCurrentUser(string settingsFile)
  {
    var home = Environment.GetEnvironmentVariable("CODEX_HOME");
    if (string.IsNullOrWhiteSpace(home))
      home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    return new(Path.Combine(home, "config.toml"), Path.Combine(Path.GetDirectoryName(settingsFile)!, "desktop-color-recovery.json"));
  }

  private static bool Valid(string[]? colors)
  {
    if (colors?.Length != 14) return false;
    for (int i = 0; i < colors.Length; i++)
      if (i % 7 == 1 ? colors[i] is not ("custom" or "chatgpt")
        : colors[i]?.Length != 7 || !StatusbarMetricStyle.TryNormalizeColor(colors[i], out _)) return false;
    return true;
  }

  private static string[] ReadColors(string[] lines, out (int Line, int Start)[] locations)
  {
    if (lines.Any(s => s.Contains("\"\"\"") || s.Contains("'''")))
      throw new InvalidDataException();
    var result = new string[14];
    locations = new (int, int)[14];
    var section = -1;
    var semantic = false;
    for (var n = 0; n < lines.Length; n++)
    {
      var line = n == 0 ? lines[n].TrimStart('\uFEFF') : lines[n];
      if (line.TrimStart().StartsWith('['))
      {
        var header = Header.Match(line);
        section = !header.Success ? -1 : header.Groups[1].Value == "Dark" ? 0 : 7;
        semantic = header.Groups[2].Success;
        continue;
      }
      if (section < 0) continue;
      var field = Field.Match(line);
      if (!field.Success) continue;
      var index = Array.IndexOf(Roles, field.Groups[1].Value);
      if (index < 0 || (index >= 4) != semantic) continue;
      index += section;
      if (result[index] != null) throw new InvalidDataException();
      result[index] = field.Groups[2].Value;
      locations[index] = (n, field.Groups[2].Index);
    }
    if (!Valid(result)) throw new InvalidDataException();
    return result;
  }

  // Keep only the 14 allowlisted values for restoration. Commit the receipt
  // first so an interruption on either side of the config replace is recoverable.
  internal bool Sync(Media.Color? accent)
  {
    var path = LocalStoragePath.ForHandle(config);
    var journal = LocalStoragePath.ForHandle(recovery);
    SettingsStore.EnsureNoReparsePoints(recovery);
    Snapshot? snapshot = null;
    if (File.Exists(journal))
    {
      if (new FileInfo(journal).Length > 4096) throw new InvalidDataException();
      snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(journal));
      if (!Valid(snapshot?.Original) || !Valid(snapshot?.Previous) || !Valid(snapshot?.Last))
        throw new InvalidDataException();
    }
    if (accent == null && snapshot == null) return true;

    SettingsStore.EnsureNoReparsePoints(config);
    using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    if (guard.Length is < 1 or > 1024 * 1024) throw new InvalidDataException();
    var bytes = new byte[(int)guard.Length];
    guard.ReadExactly(bytes);
    var lines = Utf8.GetString(bytes).Split('\n');
    var current = ReadColors(lines, out var locations);
    var original = snapshot?.Original ?? current;
    var next = accent is { } seed
      ? WallpaperDesktopColors.From(seed, false).Values.Concat(WallpaperDesktopColors.From(seed, true).Values).ToArray()
      : original.ToArray();
    bool complete = true;
    if (snapshot != null && !current.SequenceEqual(snapshot.Last) && !current.SequenceEqual(snapshot.Previous))
    {
      // A person may have edited just one role between two playlist entries.
      // Suspend the entire sync. On unlink restore only the still-owned fields.
      if (accent.HasValue) throw new InvalidOperationException("外观已在桌面端改动，已暂停配色。关闭跟随后保留手调项。");
      for (int i = 0; i < current.Length; i++)
        if (current[i] != snapshot.Last[i])
        {
          next[i] = current[i]; complete = false;
          if (i % 7 is 0 or 1)
          {
            int pair = i - i % 7;
            next[pair] = current[pair]; next[pair + 1] = current[pair + 1];
          }
        }
    }
    if (!current.SequenceEqual(next))
    {
      for (int i = 0; i < current.Length; i++)
      {
        var (line, start) = locations[i];
        lines[line] = lines[line].Remove(start, current[i].Length).Insert(start, next[i]);
      }
      if (!ReadColors(lines, out _).SequenceEqual(next)) throw new InvalidDataException();
      if (accent.HasValue)
        Replace(journal, JsonSerializer.SerializeToUtf8Bytes(new Snapshot(original, current, next)), null);
      Replace(path, Utf8.GetBytes(string.Join('\n', lines)), bytes);
      if (accent.HasValue) Replace(journal, JsonSerializer.SerializeToUtf8Bytes(new Snapshot(original, next, next)), null);
    }
    if (!accent.HasValue && snapshot != null) File.Delete(journal);
    return complete;
  }

  private static void Replace(string path, byte[] data, byte[]? expected)
  {
    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
      try { stream.Write(data); stream.Flush(true); }
      catch { stream.Dispose(); File.Delete(temp); throw; }
    }
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      if (expected != null && !File.ReadAllBytes(path).SequenceEqual(expected)) throw new IOException();
      if (expected != null || File.Exists(path)) File.Replace(temp, path, null);
      else File.Move(temp, path);
    }
    finally { if (File.Exists(temp)) File.Delete(temp); }
  }
}
