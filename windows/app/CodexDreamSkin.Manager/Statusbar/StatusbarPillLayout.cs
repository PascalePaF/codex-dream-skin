using System.Drawing.Drawing2D;

namespace CodexDreamSkin.Manager;

internal enum StatusbarChip { Context, Session }

internal sealed record StatusbarPalette(Color Surface, Color Border, Color Key, Color Muted, Color Fresh,
  Color Green, Color ChartFill, Color SpeedFill, Color Hover)
{
  internal static readonly StatusbarPalette Dark = new(
    Color.FromArgb(28, 30, 35), Color.FromArgb(69, 73, 81), Color.FromArgb(243, 244, 246),
    Color.FromArgb(174, 181, 179), Color.FromArgb(54, 114, 82), Color.FromArgb(163, 222, 149),
    Color.FromArgb(37, 42, 39), Color.FromArgb(19, 19, 23), Color.FromArgb(37, 37, 40));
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
  internal readonly Font Normal, Strong, Small, Heading, Readout;
  internal readonly float Scale;
  internal readonly int DigitWidth;

  internal StatusbarType(uint dpi)
  {
    Scale = (dpi == 0 ? 96 : Math.Clamp(dpi, 96, 768)) / 96f;
    Normal = new Font("Segoe UI", 12 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Strong = new Font("Segoe UI", 12 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
    Small = new Font("Segoe UI", 11 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Heading = new Font("Segoe UI", 20 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
    Readout = new Font("Segoe UI Semibold", 12 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    DigitWidth = Enumerable.Range('0', 10).Max(i => StatusbarDraw.TextWidth(((char)i).ToString(), Readout));
  }

  internal int Px(double logical) => (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
  public void Dispose() { Normal.Dispose(); Strong.Dispose(); Small.Dispose(); Heading.Dispose(); Readout.Dispose(); }
}

internal readonly record struct StatusbarPills(Rectangle Bounds, Rectangle Speed, Rectangle Cache,
  string SpeedText, string CacheText, int Padding, bool Icons)
{
  internal bool Available => Bounds.Width > 0 && Bounds.Height > 0;
  internal Rectangle Chip(StatusbarChip chip) => chip == StatusbarChip.Session ? Speed : Cache;

  internal static StatusbarPills Arrange(Rectangle slot, StatusbarType type, StatusbarDashboard data)
  {
    int h = Math.Min(type.Px(28), slot.Height);
    if (h < type.Px(18)) return default;
    var speed = data.SpeedValue;
    var cache = data.CachedInputValue;
    // Reserve the same cells throughout ordinary updates, including the first result after a missing sample.
    int rateWidth = Math.Max(StatusbarDraw.ReadoutWidth(speed, type), StatusbarDraw.ReadoutWidth("999.9 tok/s", type));
    int cacheWidth = Math.Max(StatusbarDraw.ReadoutWidth(cache, type), StatusbarDraw.ReadoutWidth("99.9%", type));
    foreach (var (padding, icons) in new[] { (10, true), (5, true), (2, true), (2, false) })
    {
      int pad = type.Px(padding);
      int extra = pad * 2 + (icons ? type.Px(21) : 0);
      int left = rateWidth + extra + type.Px(1);
      int right = cacheWidth + extra;
      int gap = type.Px(2);
      int total = left + gap + right;
      if (total > slot.Width) continue;
      return new(new Rectangle(slot.X, slot.Y + (slot.Height - h) / 2, total, h),
        new Rectangle(0, 0, left, h), new Rectangle(left + gap, 0, right, h),
        speed, cache, pad, icons);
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

  internal static int ReadoutWidth(string text, StatusbarType type)
  {
    int total = 0;
    for (int i = 0; i < text.Length;)
    {
      if (char.IsAsciiDigit(text[i])) { total += type.DigitWidth; i++; continue; }
      int start = i++;
      while (i < text.Length && !char.IsAsciiDigit(text[i])) i++;
      total += TextWidth(text[start..i], type.Readout);
    }
    return total;
  }

  internal static void PaintChip(Graphics g, Rectangle bounds, StatusbarChip chip, string text,
    int pad, bool icons, bool hot, StatusbarType type, StatusbarPalette colors, double? percent)
  {
    Color ink = colors == StatusbarPalette.Dark ? Color.FromArgb(122, 174, 102) : colors.Green;
    using var shape = Capsule(bounds);
    var background = colors == StatusbarPalette.Dark && chip == StatusbarChip.Session ?
      hot ? Color.FromArgb(44, 44, 47) : colors.Hover : hot ? colors.Hover : colors.SpeedFill;
    using var fill = new SolidBrush(background);
    g.FillPath(fill, shape);
    if (SystemInformation.HighContrast)
    {
      using var edge = new Pen(ink, Math.Max(1, type.Scale));
      g.DrawPath(edge, shape);
    }
    int x = bounds.Left + pad;
    if (icons)
    {
      float u = 16 * type.Scale / 24f;
      var icon = new RectangleF(x + 1.8f * u, bounds.Top + bounds.Height / 2f - 10.9f * u, 19.2f * u, 19.2f * u);
      using var pen = new Pen(ink, Math.Max(1.4f, 2.4f * u))
      { StartCap = LineCap.Round, EndCap = LineCap.Round };
      if (chip == StatusbarChip.Session)
      {
        g.DrawEllipse(pen, icon);
        using var arc = new Pen(Color.FromArgb(130, ink), Math.Max(1, 1.55f * u));
        var inside = RectangleF.Inflate(icon, -2.8f * u, -2.8f * u);
        g.DrawArc(arc, inside, 166, 157);
        var center = new PointF(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
        g.DrawLine(pen, center, new PointF(center.X + 3.4f * u, center.Y - 4.2f * u));
        using var dot = new SolidBrush(ink);
        g.FillEllipse(dot, center.X - 1.5f * u, center.Y - 1.5f * u, 3 * u, 3 * u);
      }
      else
      {
        using var track = new Pen(Color.FromArgb(115, ink), pen.Width);
        g.DrawEllipse(track, icon);
        if (percent is > 0 and <= 100) g.DrawArc(pen, icon, -90, (float)(percent.Value * 3.6));
        using var dot = new SolidBrush(ink);
        g.FillEllipse(dot, icon.X + icon.Width / 2 - type.Scale, icon.Y + icon.Height / 2 - type.Scale, 2 * type.Scale, 2 * type.Scale);
      }
      x += type.Px(21);
    }
    // GDI's default Segoe numerals are proportional. Place digits on equal advances in both readings.
    for (int i = 0; i < text.Length;)
    {
      bool digit = char.IsAsciiDigit(text[i]);
      int start = i++;
      if (!digit) while (i < text.Length && !char.IsAsciiDigit(text[i])) i++;
      string run = text[start..i];
      int width = digit ? type.DigitWidth : TextWidth(run, type.Readout);
      TextRenderer.DrawText(g, run, type.Readout, new Rectangle(x, bounds.Top, width, bounds.Height), ink,
        (TextFlags & ~TextFormatFlags.EndEllipsis) | (digit ? TextFormatFlags.HorizontalCenter : 0));
      x += width;
    }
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
