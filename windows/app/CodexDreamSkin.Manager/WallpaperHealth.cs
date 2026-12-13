namespace CodexDreamSkin.Manager;

// Only verified managed media can become an export. Source and group keys never
// leave the scanner. A black sample is a warning, not permission to discard it.
internal enum WallpaperHealthMark { None, Ready, Pending, Missing, Invalid, Blank, Unknown }
internal sealed record WallpaperHealthFile(string Path, string Sha256, long Length, WallpaperKind Kind);
internal sealed record WallpaperHealthMedia(WallpaperHealthMark Mark, string Detail, WallpaperHealthFile? File = null)
{
  internal static readonly WallpaperHealthMedia None = new(WallpaperHealthMark.None, "—");
  internal static readonly WallpaperHealthMedia Pending = new(WallpaperHealthMark.Pending, "待生成");
  internal static readonly WallpaperHealthMedia Missing = new(WallpaperHealthMark.Missing, "缺失");
  internal static readonly WallpaperHealthMedia Invalid = new(WallpaperHealthMark.Invalid, "校验失败");
  internal static readonly WallpaperHealthMedia Unknown = new(WallpaperHealthMark.Unknown, "未能读取");
  internal static WallpaperHealthMedia Sample(bool blank, int width, int height) => new(
    blank ? WallpaperHealthMark.Blank : WallpaperHealthMark.Ready, (blank ? "疑似空黑 " : "") + $"{width}×{height}");
}

internal enum WallpaperHealthFilter { Problems, All, Remaining, Missing, Invalid, Blank, Unknown, Pending, Exportable }
internal sealed record WallpaperHealthRow(int Number, string Name, string Groups, int GroupCount, string Origin,
  WallpaperHealthMedia Source, WallpaperHealthMedia Still, WallpaperHealthMedia Motion)
{
  internal IEnumerable<WallpaperHealthFile> Files
  {
    get { if (Still.File is { } image) yield return image; if (Motion.File is { } video) yield return video; }
  }
  internal bool Has(WallpaperHealthMark mark) => Source.Mark == mark || Still.Mark == mark || Motion.Mark == mark;
  public bool Exportable => Still.File != null || Motion.File != null;
  internal bool Remaining => Exportable && Source.Mark is WallpaperHealthMark.Missing or WallpaperHealthMark.Invalid or WallpaperHealthMark.Unknown;
  public bool Problem => Has(WallpaperHealthMark.Missing) || Has(WallpaperHealthMark.Invalid) ||
    Has(WallpaperHealthMark.Blank) || Has(WallpaperHealthMark.Unknown) ||
    (Still.Mark == WallpaperHealthMark.Pending && !Exportable);
  public string Status => Remaining ? "仅剩成品" : Has(WallpaperHealthMark.Invalid) ? "校验异常" :
    Has(WallpaperHealthMark.Missing) ? "有缺失" : Has(WallpaperHealthMark.Unknown) ? "未核实" :
    Has(WallpaperHealthMark.Blank) ? "疑似空黑" : Has(WallpaperHealthMark.Pending) ? "待生成" : "正常";
  public string Title => $"#{Number}   {Name}";
  public string Media => $"{Origin} · 来源 {Source.Detail}" +
    (Still.Mark == WallpaperHealthMark.None ? "" : $"   静态 {Still.Detail}") +
    (Motion.Mark == WallpaperHealthMark.None ? "" : $"   动态 {Motion.Detail}");
  public string Details => $"{Title}\n分组 · {Groups}\n{Media}";
  internal bool Matches(WallpaperHealthFilter filter) => filter switch
  {
    WallpaperHealthFilter.All => true,
    WallpaperHealthFilter.Remaining => Remaining,
    WallpaperHealthFilter.Missing => Has(WallpaperHealthMark.Missing),
    WallpaperHealthFilter.Invalid => Has(WallpaperHealthMark.Invalid),
    WallpaperHealthFilter.Blank => Has(WallpaperHealthMark.Blank),
    WallpaperHealthFilter.Unknown => Has(WallpaperHealthMark.Unknown),
    WallpaperHealthFilter.Pending => Has(WallpaperHealthMark.Pending),
    WallpaperHealthFilter.Exportable => Exportable,
    _ => Problem,
  };
}

internal sealed record WallpaperHealthReport(IReadOnlyList<WallpaperHealthRow> Rows, int GroupCount, string Warning)
{
  internal DateTime CompletedAt { get; } = DateTime.Now;
  internal int Problems { get; } = Rows.Count(row => row.Problem);
  internal int Remaining { get; } = Rows.Count(row => row.Remaining);
  internal int Exportable { get; } = Rows.Count(row => row.Exportable);
  internal string Summary => $"共 {Rows.Count} 项 · 需关注 {Problems} · 仅剩成品 {Remaining} · 可导出 {Exportable}" +
    (Warning.Length == 0 ? "" : "\n" + Warning);

  // Do not serialize the domain objects. They include private names, groups,
  // file paths and fingerprints. The row numbers correlate with the local UI.
  internal IEnumerable<string> AnonymousLines()
  {
    yield return "codex dream skin · 壁纸库检查简报";
    yield return Summary;
    yield return $"自定义分组 {GroupCount} 个。编号对应本次清单。视频抽帧检查，不代表每一帧均可播放。";
    yield return "编号\t状态\t分组数\t来源类别\t来源检查\t静态成品\t动态成品";
    foreach (var row in Rows)
      yield return $"#{row.Number}\t{row.Status}\t{row.GroupCount}\t{row.Origin}\t{row.Source.Detail}\t{row.Still.Detail}\t{row.Motion.Detail}";
  }
}

internal readonly record struct WallpaperHealthProgress(int Completed, int Total, string Stage)
{
  internal double Percent => Total > 0 ? 100d * Completed / Total : 0;
}

internal enum WallpaperHealthExport { Selected, Remaining, Report }
