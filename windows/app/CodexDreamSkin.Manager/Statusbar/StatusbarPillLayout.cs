using System.Buffers;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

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

  internal static StatusbarPalette ForTheme(bool light)
  {
    if (SystemInformation.HighContrast)
      return new(SystemColors.Window, SystemColors.WindowText, SystemColors.WindowText,
        SystemColors.WindowText, SystemColors.HotTrack, SystemColors.WindowText,
        SystemColors.Window, SystemColors.Window, SystemColors.Control);
    return light ? Light : Dark;
  }

  internal static StatusbarPalette ForWindow(IntPtr handle) => ForTheme(!SystemInformation.HighContrast &&
    NativeWallpaperWindows.DwmGetWindowAttribute(handle, 20, out var dark, 4) == 0 && dark == 0);
}

internal sealed class StatusbarType : IDisposable
{
  internal readonly Font Normal, Strong, Small, Heading, Readout;
  internal readonly float Scale;
  internal readonly int DigitWidth;
  private readonly int[] _digitAdvances;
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
  }

  internal int Px(double logical) => (int)Math.Round(logical * Scale, MidpointRounding.AwayFromZero);
  internal int IconGap => (int)Math.Floor(5 * Scale); // The anti-aliased ring and numeral supply the remaining optical space.
  internal int LeadingCellInset(string text) => text.Length > 0 && char.IsAsciiDigit(text[0])
    ? (DigitWidth - _digitAdvances[text[0] - '0']) / 2 : 0;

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

internal sealed class StatusbarReadout
{
  private readonly record struct Run(string Text, int Width, bool Digit);
  private readonly List<Run> _runs = [];
  internal string Text { get; }
  internal int Width { get; }

  internal StatusbarReadout(string text, StatusbarType type)
  {
    Text = text;
    int width = 0;
    for (int i = 0; i < text.Length;)
    {
      int start = i++;
      bool digit = char.IsAsciiDigit(text[start]);
      if (!digit) while (i < text.Length && !char.IsAsciiDigit(text[i])) i++;
      string run = text[start..i];
      int advance = digit ? type.DigitWidth : StatusbarDraw.TextWidth(run, type.Readout);
      _runs.Add(new(run, advance, digit));
      width += advance;
    }
    Width = width;
  }

  internal void Draw(Graphics g, int x, Rectangle bounds, Font font, Color ink)
  {
    const TextFormatFlags flags = StatusbarDraw.TextFlags & ~TextFormatFlags.EndEllipsis;
    foreach (var run in _runs)
    {
      TextRenderer.DrawText(g, run.Text, font, new Rectangle(x, bounds.Top, run.Width, bounds.Height),
        ink, flags | (run.Digit ? TextFormatFlags.HorizontalCenter : 0));
      x += run.Width;
    }
  }
}

internal readonly record struct StatusbarPills(Rectangle Bounds, Rectangle Speed, Rectangle Cache,
  StatusbarReadout SpeedReadout, StatusbarReadout CacheReadout, int IconSize)
{
  internal string SpeedText => SpeedReadout?.Text ?? "";
  internal string CacheText => CacheReadout?.Text ?? "";
  internal bool Available => Bounds.Width > 0 && Bounds.Height > 0;
  internal bool Icons => IconSize > 0;
  internal Rectangle Chip(StatusbarChip chip) => chip == StatusbarChip.Session ? Speed : Cache;

  internal static StatusbarPills Arrange(Rectangle slot, StatusbarType type, StatusbarDashboard data)
    => Arrange(slot, type, data.SpeedValue, data.CachedInputValue);

  internal static StatusbarPills Arrange(Rectangle slot, StatusbarType type, string speedText, string cacheText)
  {
    int h = Math.Min(type.Px(28), slot.Height);
    if (h < type.Px(18) || slot.Width <= 0) return default;
    var speed = new StatusbarReadout(speedText, type);
    var cache = new StatusbarReadout(cacheText, type);
    int gap = type.Px(2);
    int minPadding = type.Px(2), minTarget = type.Px(24);
    int spare = slot.Width - gap - speed.Width - cache.Width;
    // Both labels keep their native font and full units. Reserve their actual advances before sizing the artwork.
    int iconSize = Math.Min(type.Px(16), (spare - 4 * minPadding) / 2 - type.IconGap);
    if (iconSize < type.Px(12)) iconSize = 0;
    int iconSpace = iconSize == 0 ? 0 : iconSize + type.IconGap;
    int padding = Math.Clamp((spare - 2 * iconSpace) / 4, minPadding, type.Px(5));
    int TargetWidth(int textWidth) => Math.Max(minTarget, textWidth + iconSpace + 2 * padding);
    while (padding > minPadding && TargetWidth(speed.Width) + gap + TargetWidth(cache.Width) > slot.Width)
      padding--;
    int speedWidth = TargetWidth(speed.Width), cacheWidth = TargetWidth(cache.Width);
    int total = speedWidth + gap + cacheWidth;
    if (total > slot.Width) return default;
    return new(new Rectangle(slot.X, slot.Y + (slot.Height - h) / 2, total, h),
      new Rectangle(0, 0, speedWidth, h), new Rectangle(speedWidth + gap, 0, cacheWidth, h), speed, cache, iconSize);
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

  internal static Color ReadoutInk(StatusbarPalette palette) =>
    palette == StatusbarPalette.Dark ? Color.FromArgb(122, 174, 102) : palette.Green;

  internal static void PaintChip(Graphics g, Rectangle bounds, StatusbarChip chip, StatusbarReadout readout,
    int iconSize, bool hot, StatusbarType type, StatusbarPalette colors, double? percent, bool transparencyMask = false)
  {
    Color ink = transparencyMask ? Color.White : ReadoutInk(colors);
    using var shape = Capsule(bounds);
    using var fill = new SolidBrush(transparencyMask ? Color.Red : hot ? colors.Hover : colors.ChipFill);
    g.FillPath(fill, shape);
    if (!transparencyMask && SystemInformation.HighContrast)
    {
      using var edge = new Pen(ink, Math.Max(1, type.Scale));
      g.DrawPath(edge, shape);
    }
    // A narrow leading digit (notably 1) already has space on its tabular advance. Count it in the optical gap.
    int iconAdvance = iconSize == 0 ? 0 : iconSize + type.IconGap - type.LeadingCellInset(readout.Text);
    int x = bounds.Left + (bounds.Width - readout.Width - iconAdvance) / 2;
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
    readout.Draw(g, x, bounds, type.Readout, ink);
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

internal static class StatusbarPillRenderer
{
  internal static Bitmap? CreatePreview(uint dpi, StatusbarPalette palette, bool transparentBackground,
    string speedText, string cacheText, double? cachedInputPercent, int availableWidth = int.MaxValue)
  {
    using var type = new StatusbarType(dpi);
    var layout = StatusbarPills.Arrange(new Rectangle(0, 0, availableWidth, type.Px(28)), type, speedText, cacheText);
    if (!layout.Available) return null;
    var bitmap = new Bitmap(layout.Bounds.Width, layout.Bounds.Height, PixelFormat.Format32bppPArgb);
    try
    {
      Render(bitmap, layout, type, palette, cachedInputPercent, transparentBackground);
      return bitmap;
    }
    catch { bitmap.Dispose(); throw; }
  }

  internal static void Render(Bitmap image, StatusbarPills layout, StatusbarType type, StatusbarPalette palette,
    double? cachedInputPercent, bool transparentBackground, StatusbarChip? hover = null, StatusbarChip? open = null,
    bool nativeHitSurface = false)
  {
    using (var g = Graphics.FromImage(image))
    {
      // GDI text on a transparent bitmap does not preserve alpha. Draw independent coverage channels first.
      g.Clear(transparentBackground ? Color.Black : Color.Transparent);
      g.SmoothingMode = SmoothingMode.AntiAlias;
      g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
      StatusbarDraw.PaintChip(g, layout.Speed, StatusbarChip.Session, layout.SpeedReadout, layout.IconSize,
        hover == StatusbarChip.Session || open == StatusbarChip.Session, type, palette, null, transparentBackground);
      StatusbarDraw.PaintChip(g, layout.Cache, StatusbarChip.Context, layout.CacheReadout, layout.IconSize,
        hover == StatusbarChip.Context || open == StatusbarChip.Context, type, palette, cachedInputPercent, transparentBackground);
    }
    if (transparentBackground) ApplyCoverage(image, palette, nativeHitSurface);
  }

  private static void ApplyCoverage(Bitmap image, StatusbarPalette palette, bool nativeHitSurface)
  {
    Color ink = StatusbarDraw.ReadoutInk(palette);
    // Zero alpha passes pointer input through a layered HWND. Only its rounded padding uses 1/255 alpha.
    // The settings image has no hit plane. Gap and corner pixels stay completely transparent on both surfaces.
    int padding = nativeHitSurface ? (palette.ChipFill.GetBrightness() >= .5f ? 0x01010101 : 0x01000000) : 0;
    int width = image.Width, height = image.Height;
    int[] row = ArrayPool<int>.Shared.Rent(width);
    try
    {
      var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
      try
      {
        for (int y = 0; y < height; y++)
        {
          var address = bits.Scan0 + y * bits.Stride;
          Marshal.Copy(address, row, 0, width);
          for (int x = 0; x < width; x++)
          {
            int mask = row[x], alpha = (mask >> 8) & 255;
            if (alpha == 0) row[x] = (mask & 0xFF0000) != 0 ? padding : 0;
            else row[x] = (alpha << 24) | (((ink.R * alpha + 127) / 255) << 16) |
              (((ink.G * alpha + 127) / 255) << 8) | ((ink.B * alpha + 127) / 255);
          }
          Marshal.Copy(row, 0, address, width);
        }
      }
      finally { image.UnlockBits(bits); }
    }
    finally { ArrayPool<int>.Shared.Return(row); }
  }
}
