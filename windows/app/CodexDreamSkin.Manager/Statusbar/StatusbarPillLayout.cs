using System.Drawing.Drawing2D;

namespace CodexDreamSkin.Manager;

internal enum StatusbarChip { Context, Session }

internal sealed record StatusbarPalette(Color Surface, Color Border, Color Key, Color Muted, Color Fresh,
  Color Green, Color ChartFill, Color SpeedFill, Color Hover)
{
  internal static readonly StatusbarPalette Dark = new(
    Color.FromArgb(28, 30, 35), Color.FromArgb(69, 73, 81), Color.FromArgb(243, 244, 246),
    Color.FromArgb(174, 181, 179), Color.FromArgb(54, 114, 82), Color.FromArgb(163, 222, 149),
    Color.FromArgb(37, 42, 39), Color.FromArgb(38, 47, 40), Color.FromArgb(48, 65, 52));
  internal static readonly StatusbarPalette Light = new(
    Color.FromArgb(252, 252, 253), Color.FromArgb(204, 211, 219), Color.FromArgb(32, 35, 39),
    Color.FromArgb(83, 93, 88), Color.FromArgb(137, 201, 158), Color.FromArgb(34, 99, 56),
    Color.FromArgb(241, 246, 241), Color.FromArgb(231, 242, 232), Color.FromArgb(210, 231, 213));

  internal static StatusbarPalette ForWindow(IntPtr handle)
  {
    if (SystemInformation.HighContrast)
      return new(SystemColors.Window, SystemColors.WindowText, SystemColors.WindowText,
        SystemColors.WindowText, SystemColors.HotTrack, SystemColors.WindowText,
        SystemColors.Window, SystemColors.Window, SystemColors.Control);
    return NativeWallpaperWindows.DwmGetWindowAttribute(handle, 20, out var dark, 4) == 0 && dark == 0
      ? Light : Dark;
  }
}

internal sealed class StatusbarType : IDisposable
{
  internal readonly Font Normal, Strong, Small, Heading;
  internal readonly float Scale;

  internal StatusbarType(uint dpi)
  {
    Scale = (dpi == 0 ? 96 : Math.Clamp(dpi, 96, 768)) / 96f;
    Normal = new Font("Segoe UI", 12 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Strong = new Font("Segoe UI", 12 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
    Small = new Font("Segoe UI", 11 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Heading = new Font("Segoe UI", 20 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
  }

  internal int Px(double logical) => (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
  public void Dispose() { Normal.Dispose(); Strong.Dispose(); Small.Dispose(); Heading.Dispose(); }
}

internal readonly record struct StatusbarPills(Rectangle Bounds, Rectangle Output, Rectangle Session,
  string OutputText, string SessionText, bool Icons)
{
  internal bool Available => Bounds.Width > 0 && Bounds.Height > 0;
  internal Rectangle Chip(StatusbarChip chip) => chip == StatusbarChip.Context ? Output : Session;

  internal static string SessionLabel(StatusbarDashboard? data) =>
    data is { SpeedHistory.Count: >= 2, AverageSpeedValue.Length: > 0 } &&
    data.AverageSpeedValue != data.SpeedValue ? "会话统计 · 均速 " + data.AverageSpeedValue : "会话统计";

  internal static StatusbarPills Arrange(Rectangle slot, StatusbarType type, StatusbarDashboard data)
  {
    var h = Math.Min(type.Px(26), slot.Height);
    if (h < type.Px(18) || slot.Width < type.Px(42)) return default;
    var speed = data.SpeedValue;
    const string stats = "会话统计";
    var choices = new (string Output, string Session, bool Icons)[] {
      ("输出速度 " + speed, SessionLabel(data), true),
      ("输出速度 " + speed, stats, true),
      (speed, stats, true),
      (speed, stats, false),
      (speed, "统计", false)
    };
    foreach (var item in choices)
    {
      int pad = type.Px(item.Icons ? 8 : 5);
      int extra = pad * 2 + (item.Icons ? type.Px(17) : 0);
      int left = StatusbarDraw.TextWidth(item.Output, type.Strong) + extra;
      int right = StatusbarDraw.TextWidth(item.Session, type.Normal) + extra;
      int gap = type.Px(4);
      int total = left + gap + right;
      if (total > slot.Width) continue;
      return new(new Rectangle(slot.X, slot.Y + (slot.Height - h) / 2, total, h),
        new Rectangle(0, 0, left, h), new Rectangle(left + gap, 0, right, h),
        item.Output, item.Session, item.Icons);
    }
    return default;
  }
}

internal static class StatusbarDraw
{
  internal const TextFormatFlags TextFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
    TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping |
    TextFormatFlags.VerticalCenter;

  internal static int TextWidth(string text, Font font) =>
    TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
      TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;

  internal static GraphicsPath Capsule(Rectangle rect, int maxRadius = int.MaxValue)
  {
    var p = new GraphicsPath();
    var b = new RectangleF(rect.X + .5f, rect.Y + .5f, rect.Width - 1, rect.Height - 1);
    var radius = Math.Min(Math.Min(b.Width, b.Height) / 2f, maxRadius);
    if (radius <= 0) { p.AddRectangle(rect); return p; }
    float d = radius * 2;
    p.AddArc(b.Left, b.Top, d, d, 180, 90);
    p.AddArc(b.Right - d, b.Top, d, d, 270, 90);
    p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
    p.AddArc(b.Left, b.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
  }

  internal static void PaintChip(Graphics g, Rectangle bounds, StatusbarChip chip, string text,
    bool icons, bool hot, StatusbarType type, StatusbarPalette colors)
  {
    bool session = chip == StatusbarChip.Session;
    Color ink = colors.Green;
    using var shape = Capsule(bounds);
    using var fill = new SolidBrush(hot ? colors.Hover : colors.SpeedFill);
    using var line = new Pen(hot ? ink : colors.Border, Math.Max(1, type.Scale));
    g.FillPath(fill, shape);
    g.DrawPath(line, shape);
    var pad = type.Px(icons ? 8 : 5);
    var textBounds = Rectangle.FromLTRB(bounds.Left + pad, bounds.Top, bounds.Right - pad, bounds.Bottom);
    if (icons)
    {
      int n = type.Px(11);
      var icon = new RectangleF(textBounds.Left + type.Px(1), bounds.Top + (bounds.Height - n) / 2f, n, n);
      using var pen = new Pen(ink, Math.Max(1.5f, 1.45f * type.Scale))
      { StartCap = LineCap.Round, EndCap = LineCap.Round };
      if (!session)
      {
        g.DrawArc(pen, icon, 134, 272);
        g.DrawLine(pen, icon.Left + icon.Width * .5f, icon.Top + icon.Height * .57f,
          icon.Left + icon.Width * .71f, icon.Top + icon.Height * .30f);
      }
      else
      {
        g.DrawLine(pen, icon.Left + n * .14f, icon.Top + n * .63f, icon.Left + n * .14f, icon.Bottom);
        g.DrawLine(pen, icon.Left + n * .49f, icon.Top + n * .24f, icon.Left + n * .49f, icon.Bottom);
        g.DrawLine(pen, icon.Left + n * .84f, icon.Top + n * .42f, icon.Left + n * .84f, icon.Bottom);
      }
      textBounds.X += type.Px(17); textBounds.Width -= type.Px(17);
    }
    TextRenderer.DrawText(g, text, session ? type.Normal : type.Strong, textBounds, ink, TextFlags);
  }

  internal static void Band(Graphics g, Rectangle bounds, double percent, Color track, Color ink)
  {
    if (bounds.Width < 2 || bounds.Height < 1 || !double.IsFinite(percent)) return;
    bool contrast = SystemInformation.HighContrast;
    using var basePaint = new SolidBrush(contrast ? SystemColors.Window : track);
    using var used = new SolidBrush(contrast ? SystemColors.WindowText : ink);
    g.FillRectangle(basePaint, bounds);
    int width = (int)Math.Round(bounds.Width * Math.Clamp(percent, 0, 100) / 100d);
    if (width > 0) g.FillRectangle(used, bounds.X, bounds.Y, width, bounds.Height);
    if (contrast && bounds.Height > 2)
    {
      using var outline = new Pen(SystemColors.WindowText);
      g.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
    }
  }
}
