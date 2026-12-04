using System.Drawing;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// Keep the normal size in DIPs. Anchors describe how much of the free space
// was to the left and above the window on its monitor, including negative-origin monitors.
internal sealed record ManagerWindowPlacement(string Monitor, double Width, double Height,
  double HorizontalAnchor, double VerticalAnchor, bool Maximized)
{
  [JsonIgnore]
  public bool IsValid => Monitor is { Length: > 0 and <= 128 } &&
    Width is >= 1 and <= 65536 && Height is >= 1 and <= 65536 &&
    HorizontalAnchor is >= 0 and <= 1 && VerticalAnchor is >= 0 and <= 1;

  internal static ManagerWindowPlacement DefaultFor(string monitor, Rectangle work, double scale, double width, double height)
  {
    static double Preferred(double baseline, double available) =>
      Math.Min(available, Math.Max(baseline, available * .84));
    return new(monitor, Preferred(width, work.Width / scale), Preferred(height, work.Height / scale), .5, .5, false);
  }

  internal static ManagerWindowPlacement Capture(string monitor, Rectangle outer, Rectangle work, double scale)
  {
    static double Anchor(int offset, int room) => room <= 0 ? .5 : Math.Clamp((double)offset / room, 0, 1);
    return new(monitor, outer.Width / scale, outer.Height / scale,
      Anchor(outer.Left - work.Left, work.Width - outer.Width),
      Anchor(outer.Top - work.Top, work.Height - outer.Height), false);
  }

  internal Rectangle Fit(Rectangle work, double scale, double minimumWidth, double minimumHeight)
  {
    static int Extent(double dip, double minimum, int available, double scale) =>
      Math.Clamp((int)Math.Round(Math.Max(minimum, dip) * scale), 1, available);
    var width = Extent(Width, minimumWidth, work.Width, scale);
    var height = Extent(Height, minimumHeight, work.Height, scale);
    return new(work.Left + (int)Math.Round((work.Width - width) * HorizontalAnchor),
      work.Top + (int)Math.Round((work.Height - height) * VerticalAnchor), width, height);
  }
}
