using System.Globalization;
using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

// Product versions deliberately do not use the upstream assembly version or
// SemVer's prerelease ordering: V1.0.0 -> A1 -> A2 -> B1 -> V1.0.1.
internal readonly record struct GitHubUpdateVersion(int Major, int Minor, int Patch, int Phase, int Revision) : IComparable<GitHubUpdateVersion>
{
  private static readonly Regex Pattern = new(@"^V(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(?:\.([AB])([1-9][0-9]{0,8}))?$", RegexOptions.CultureInvariant);
  public static bool TryParse(string? text, out GitHubUpdateVersion version)
  {
    version = default;
    if (text is null || text.Length > 48) return false;
    var match = Pattern.Match(text);
    if (!match.Success || match.Length != text.Length) return false;
    int Part(int index) => int.Parse(match.Groups[index].Value, CultureInfo.InvariantCulture);
    version = new(Part(1), Part(2), Part(3), match.Groups[4].Value switch { "A" => 1, "B" => 2, _ => 0 },
      match.Groups[5].Success ? Part(5) : 0);
    return true;
  }
  public static GitHubUpdateVersion Parse(string text) => TryParse(text, out var version)
    ? version : throw new InvalidDataException("无法识别产品版本。");
  public int CompareTo(GitHubUpdateVersion other)
  {
    foreach (var pair in new[] { (Major, other.Major), (Minor, other.Minor), (Patch, other.Patch), (Phase, other.Phase), (Revision, other.Revision) })
    { var comparison = pair.Item1.CompareTo(pair.Item2); if (comparison != 0) return comparison; }
    return 0;
  }
  public override string ToString() => $"V{Major}.{Minor}.{Patch}" + (Phase == 0 ? "" : $".{(Phase == 1 ? "A" : "B")}{Revision}");
}
