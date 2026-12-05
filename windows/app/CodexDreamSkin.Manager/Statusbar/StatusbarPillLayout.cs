using System.Drawing.Drawing2D;

namespace CodexDreamSkin.Manager;

internal enum StatusbarChip { Context, Session }

internal sealed record StatusbarPalette(Color Surface, Color Border, Color Key, Color Muted, Color Fresh,
  Color Green, Color ChartFill, Color ChipFill, Color Hover)
{
  internal static readonly StatusbarPalette Dark = new(
    Color.FromArgb(28, 30, 35), Color.FromArgb(69, 73, 81), Color.FromArgb(243, 244, 246),
    Color.FromArgb(174, 181, 179), Color.FromArgb(54, 114, 82), Color.FromArgb(163, 222, 149),
    Color.FromArgb(37, 42, 39), Color.FromArgb(37, 37, 40), Color.FromArgb(49, 49, 53));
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
  internal readonly int CompactRateWidth;
  private readonly int[] _digitAdvances;
  private readonly int _unitSpace;
  private int _measuredHeight;
  private float _digitMidline;

  internal StatusbarType(uint dpi)
  {
    Scale = (dpi == 0 ? 96 : Math.Clamp(dpi, 96, 768)) / 96f;
    Normal = new Font("Segoe UI", 12 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Strong = new Font("Segoe UI", 12 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
    Small = new Font("Segoe UI", 11 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    Heading = new Font("Segoe UI", 20 * Scale, FontStyle.Bold, GraphicsUnit.Pixel);
    Readout = new Font("Segoe UI Semibold", 12 * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    _digitAdvances = Enumerable.Range('0', 10).Select(i => StatusbarDraw.TextWidth(((char)i).ToString(), Readout)).ToArray();
    DigitWidth = _digitAdvances.Max();
    CompactRateWidth = StatusbarDraw.ReadoutWidth("99.9 tok/s", this);
    _unitSpace = StatusbarDraw.TextWidth(" tok/s", Readout) - StatusbarDraw.TextWidth("tok/s", Readout);
  }

  internal int Px(double logical) => (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
  internal int IconGap => (int)Math.Floor(5 * Scale); // The anti-aliased ring and numeral supply the remaining optical space.
  internal int LeadingCellInset(string text) => text.Length > 0 && char.IsAsciiDigit(text[0])
    ? (DigitWidth - _digitAdvances[text[0] - '0']) / 2 : 0;
  internal int UnitSpaceTrim(string text, int advance)
  {
    if (!text.EndsWith(" tok/s", StringComparison.Ordinal)) return 0;
    // GDI rounds advances at each scale. Borrow only spare space before the unit when needed
    // to keep the complete dial and the final glyph clear of the rounded ends of the chip.
    int padding = 2 * Px(1);
    int cell = advance <= CompactRateWidth ? Px(75) : Math.Max(Px(75), advance + Px(14) + IconGap + padding);
    int overflow = advance + Px(16) + IconGap - LeadingCellInset(text) + padding - cell;
    return Math.Clamp(overflow, 0, Math.Max(0, _unitSpace - 1));
  }

  internal float DigitMidline(int height)
  {
    if (_measuredHeight == height) return _digitMidline;
    // GDI centers the font line box. The visible numbers sit above that midpoint by a DPI-dependent fraction.
    using var sample = new Bitmap(3 * DigitWidth, height);
    using (var g = Graphics.FromImage(sample))
    {
      g.Clear(Color.Black);
      g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
      TextRenderer.DrawText(g, "08", Readout, new Rectangle(Point.Empty, sample.Size), Color.White, StatusbarDraw.TextFlags);
    }
    int top = height, bottom = -1;
    for (int y = 0; y < height; y++)
      for (int x = 0; x < sample.Width; x++)
        if (sample.GetPixel(x, y).G >= 56) { top = Math.Min(top, y); bottom = y; break; }
    _measuredHeight = height;
    return _digitMidline = bottom >= top ? (top + bottom) / 2f : (height - 1) / 2f;
  }
  public void Dispose() { Normal.Dispose(); Strong.Dispose(); Small.Dispose(); Heading.Dispose(); Readout.Dispose(); }
}

internal readonly record struct StatusbarPills(Rectangle Bounds, Rectangle Speed, Rectangle Cache,
  string SpeedText, string CacheText, int IconSize)
{
  internal bool Available => Bounds.Width > 0 && Bounds.Height > 0;
  internal bool Icons => IconSize > 0;
  internal Rectangle Chip(StatusbarChip chip) => chip == StatusbarChip.Session ? Speed : Cache;

  internal static StatusbarPills Arrange(Rectangle slot, StatusbarType type, StatusbarDashboard data)
  {
    int h = Math.Min(type.Px(28), slot.Height);
    if (h < type.Px(18)) return default;
    var speed = data.SpeedValue;
    var cache = data.CachedInputValue;
    int gap = type.Px(2);
    int halfSlot = (slot.Width - gap) / 2;
    int rateWidth = StatusbarDraw.ReadoutWidth(speed, type);
    int cacheWidth = StatusbarDraw.ReadoutWidth(cache, type);
    int content = Math.Max(rateWidth, cacheWidth);
    int visibleRate = rateWidth - type.UnitSpaceTrim(speed, rateWidth);
    int inset = type.Px(1);
    int iconGap = type.IconGap;
    int textAndGap = Math.Max(visibleRate - type.LeadingCellInset(speed), cacheWidth - type.LeadingCellInset(cache)) + iconGap;
    int desired = content <= type.CompactRateWidth ? type.Px(75) :
      Math.Max(Math.Max(type.Px(75), content + type.Px(14) + iconGap + 2 * inset), textAndGap + type.Px(16));
    int width = Math.Min(halfSlot, desired);
    if (width - 2 * inset < Math.Max(visibleRate, cacheWidth)) return default;
    // A normal row always has two full-sized icons; only an actually constrained slot reduces the shared icon canvas.
    int iconSize = width == desired ? type.Px(16) : Math.Min(type.Px(16), width - 2 * inset - textAndGap);
    if (iconSize < type.Px(12)) iconSize = 0;
    return new(new Rectangle(slot.X, slot.Y + (slot.Height - h) / 2, 2 * width + gap, h),
      new Rectangle(0, 0, width, h), new Rectangle(width + gap, 0, width, h), speed, cache, iconSize);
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
    int iconSize, bool hot, StatusbarType type, StatusbarPalette colors, double? percent)
  {
    Color ink = colors == StatusbarPalette.Dark ? Color.FromArgb(122, 174, 102) : colors.Green;
    using var shape = Capsule(bounds);
    using var fill = new SolidBrush(hot ? colors.Hover : colors.ChipFill);
    g.FillPath(fill, shape);
    if (SystemInformation.HighContrast)
    {
      using var edge = new Pen(ink, Math.Max(1, type.Scale));
      g.DrawPath(edge, shape);
    }
    // A narrow leading digit (notably 1) already has space on its tabular advance. Count it in the optical gap.
    int iconAdvance = iconSize == 0 ? 0 : iconSize + type.IconGap - type.LeadingCellInset(text);
    int advance = ReadoutWidth(text, type);
    int unitTrim = type.UnitSpaceTrim(text, advance);
    int x = bounds.Left + (bounds.Width - (advance - unitTrim) - iconAdvance) / 2;
    if (iconSize > 0)
    {
      float u = iconSize / 24f;
      var icon = new RectangleF(x + 2.4f * u, bounds.Top + type.DigitMidline(bounds.Height) - 9.6f * u,
        19.2f * u, 19.2f * u);
      using var pen = new Pen(ink, Math.Max(1.4f, 2.4f * u))
      { StartCap = LineCap.Round, EndCap = LineCap.Round };
      g.DrawEllipse(pen, icon);
      var inside = RectangleF.Inflate(icon, -2.8f * u, -2.8f * u);
      if (chip == StatusbarChip.Session)
      {
        using var arc = new Pen(Color.FromArgb(130, ink), Math.Max(1, 1.55f * u));
        g.DrawArc(arc, inside, 166, 157);
        var center = new PointF(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
        g.DrawLine(pen, center, new PointF(center.X + 3.4f * u, center.Y - 4.2f * u));
        using var dot = new SolidBrush(ink);
        g.FillEllipse(dot, center.X - 1.5f * u, center.Y - 1.5f * u, 3 * u, 3 * u);
      }
      else
      {
        if (percent is > 0 and <= 100) g.DrawArc(pen, inside, -90, (float)(percent.Value * 3.6));
        using var dot = new SolidBrush(ink);
        g.FillEllipse(dot, icon.X + icon.Width / 2 - type.Scale, icon.Y + icon.Height / 2 - type.Scale, 2 * type.Scale, 2 * type.Scale);
      }
      x += iconAdvance;
    }
    // GDI's default Segoe numerals are proportional. Place digits on equal advances in both readings.
    for (int i = 0; i < text.Length;)
    {
      bool digit = char.IsAsciiDigit(text[i]);
      int start = i++;
      if (!digit) while (i < text.Length && !char.IsAsciiDigit(text[i])) i++;
      string run = text[start..i];
      int width = digit ? type.DigitWidth : TextWidth(run, type.Readout);
      if (unitTrim > 0 && run == " tok/s") x -= unitTrim;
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
