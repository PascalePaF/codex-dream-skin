namespace CodexDreamSkin.Manager;

internal static class LocalStoragePath
{
  // Only convert a canonical local path at the native handle boundary.
  // Keep ordinary paths in cache keys, approval records and final path checks.
  internal static string ForHandle(string path)
  {
    if (path.Length is < 3 or > 4096 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
        path[2] != '\\' || path.AsSpan(2).Contains(':') ||
        !path.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("需要规范的本地存储路径。");
    return path.Length >= 260 ? @"\\?\" + path : path;
  }
}
