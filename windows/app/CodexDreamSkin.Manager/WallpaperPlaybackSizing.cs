namespace CodexDreamSkin.Manager;

internal sealed record WallpaperPlaybackDiagnostics(Size SourceSize, Size DecodedSize, Size TargetSize,
  bool IsProxy, bool IsPreparing, bool SourceHasAudio, bool IsShared, string Reason)
{
  internal bool HighMemoryDecode { get; init; }
  internal bool InStandby { get; init; }
  internal bool Resuming { get; init; }
  internal WallpaperBorders Borders { get; init; }
}

internal static class WallpaperPlaybackSizing
{
  private static readonly int[] LongEdges = [480, 640, 960, 1280, 1600, 1728, 1920, 2560, 3200, 3840, 5120, 7680];
  internal const int LowGpuLongEdge = 1280;

  internal static bool UseReducedSize(bool lowGpu, bool adaptive, bool highMemory) =>
    lowGpu || (adaptive && highMemory);

  // A preview's forced silence and the host's temporary preparation mute are
  // not the user's playback choice. Both cache lookup and encoding use this rule.
  internal static bool AllowMutedAudio(WallpaperPresentation presentation, bool lowGpu) =>
    lowGpu && presentation.IsMuted;

  // Dimensions refer to physical pixels. Geometry is always computed from the original,
  // even when a decoder supplies a smaller frame for this particular screen.
  internal static Size Required(Size source, Size viewport, WallpaperPresentation presentation, WallpaperBorders borders = default)
  {
    if (source.Width <= 0 || source.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0) return source;
    var artwork = WallpaperFraming.Artwork(source, presentation, borders).Size;
    var projected = NativeWallpaperHost.PresentationRectangle(artwork, viewport, presentation);
    // The decoder still supplies the whole frame including embedded padding.
    return new((int)Math.Ceiling(projected.Width * (source.Width / (double)artwork.Width)),
      (int)Math.Ceiling(projected.Height * (source.Height / (double)artwork.Height)));
  }

  internal static Size Choose(Size source, Size viewport, WallpaperPresentation presentation, bool lowGpu = false,
    WallpaperBorders borders = default)
  {
    if (source.Width <= 0 || source.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0 ||
        presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile) return source;
    var required = Required(source, viewport, presentation, borders);
    double scale = Math.Max(required.Width / (double)source.Width, required.Height / (double)source.Height);
    int sourceEdge = Math.Max(source.Width, source.Height);
    double requested = sourceEdge * scale;
    if (lowGpu) requested = Math.Min(LowGpuLongEdge, requested);
    var edge = Array.Find(LongEdges, x => x >= requested);
    if (edge == 0 || edge >= sourceEdge || (edge >= sourceEdge * .86 && (!lowGpu || sourceEdge <= LowGpuLongEdge))) return source;
    int Dimension(int original) => 2 * (int)Math.Ceiling(original * (edge / (double)sourceEdge) / 2);
    var sized = new Size(Dimension(source.Width), Dimension(source.Height));
    return lowGpu || sized.Width >= required.Width && sized.Height >= required.Height ? sized : source;
  }
}
