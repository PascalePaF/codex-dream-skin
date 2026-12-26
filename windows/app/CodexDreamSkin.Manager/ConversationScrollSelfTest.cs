using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Synthetic visuals and coordinates only. No desktop or conversation is opened.
internal static class ConversationScrollSelfTest
{
  internal static void Run()
  {
    static void Assert(bool ok) { if (!ok) throw new InvalidOperationException("Conversation scroll decoration regression."); }
    var client = new Rectangle(-1400, 25, 1200, 820);
    var list = new Rectangle(-1340, 95, 260, 700);
    ConversationScrollLayout? Measure(double view, double pos) =>
      ConversationScrollLayout.Measure(client, list, 1.5, view, pos);
    var first = Measure(20, 0)!.Value;
    Assert(first.Start == 0 && first.Length == 140 && first.Track == new Rectangle(-1092, 95, 12, 700));
    Assert(Measure(20, 50)?.Start == 280 && Measure(20, 100)?.Start == 560);
    Assert(Measure(.1, 100)?.Start == 667 && Measure(100, 1) == null && Measure(50, -1) == null);
    Assert(Measure(double.NaN, 0) == null && Measure(50, double.PositiveInfinity) == null);
    Assert(ConversationScrollLayout.Measure(client, client, 1, 50, 0) == null);
    Assert(ConversationScrollLayout.Measure(client, new(-930, 90, 500, 630), 1, 50, 0) == null);
    Assert(ConversationScrollProbe.IsSidebar("flex group/sidebar") &&
      !ConversationScrollProbe.IsSidebar("thread-scroll-container bg-sidebar"));
    var source = new Media.DrawingVisual();
    using (var dc = source.RenderOpen())
    {
      dc.DrawRectangle(Media.Brushes.IndianRed, null, new Wpf.Rect(0, 0, 96, 100));
      dc.DrawRectangle(Media.Brushes.RoyalBlue, null, new Wpf.Rect(48, 0, 8, 100));
    }
    var accent = ConversationScrollVisual.AccentFor(source);
    Assert(accent.R > accent.B && accent.R > accent.G);
    var bar = new ConversationScrollVisual(source, accent);
    bar.Update(new(0, 0, 96, 100), new(new(48, 0, 8, 100), 20, 30));
    bar.Measure(new(8, 100)); bar.Arrange(new Wpf.Rect(0, 0, 8, 100));
    var image = new Imaging.RenderTargetBitmap(8, 100, 96, 96, Media.PixelFormats.Pbgra32);
    image.Render(bar);
    var pixels = new byte[8 * 100 * 4];
    image.CopyPixels(pixels, 32, 0);
    int At(int y) => 32 * y + 16;
    Assert(!bar.IsHitTestVisible && pixels[At(10)] > pixels[At(10) + 2] && pixels[At(35) + 2] > pixels[At(35)] &&
      pixels[At(75)] > pixels[At(75) + 2]);
  }
}
