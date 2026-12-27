using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal static class ManagerA16PerformanceSelfTest
{
  internal static void Run()
  {
    var root = Directory.CreateTempSubdirectory("codex-a16-performance-").FullName;
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
    try
    {
      CheckImageDecoding(root);
      CheckOrientation(root);
      CheckPlaybackOwnership(root);
      CheckVideoRestore(root);
      CheckLateOneSidedVideo(root);
      CheckVideoSizing();
      CheckLibraryWorkingSet(root);
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(root);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckImageDecoding(string root)
  {
    var path = Path.Combine(root, "landscape.png");
    using (var image = new Bitmap(2400, 1200))
    {
      using (var graphics = Graphics.FromImage(image)) graphics.Clear(Color.CornflowerBlue);
      image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    var compact = WallpaperImageSource.Read(path, new Size(320, 180), cover: true);
    Require(compact.Pixels.IsFrozen && compact.OriginalSize == new Size(2400, 1200) &&
      compact.Pixels.PixelWidth == 360 && compact.Pixels.PixelHeight == 180, "Compact preview lost its logical source geometry.");
    var complete = WallpaperImageSource.Read(path);
    Require(complete.Pixels.PixelWidth == 2400 && complete.Pixels.PixelHeight == 1200, "Applied or expanded wallpaper lost full resolution.");
    using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
  }

  private static void CheckOrientation(string root)
  {
    // Four corner markers, including mirrored EXIF orientations 5 and 7.
    const int width = 120, height = 60;
    var pixels = new byte[width * height * 4];
    var markers = new[] { Color.Red, Color.Lime, Color.Blue, Color.Yellow };
    for (var y = 0; y < height; y++)
      for (var x = 0; x < width; x++)
      {
        var color = markers[(x >= width / 2 ? 1 : 0) + (y >= height / 2 ? 2 : 0)];
        var i = 4 * (y * width + x);
        pixels[i] = color.B; pixels[i + 1] = color.G; pixels[i + 2] = color.R; pixels[i + 3] = 255;
      }
    var initial = BitmapSource.Create(width, height, 96, 96, Media.PixelFormats.Bgra32, null, pixels, 4 * width);
    // Expected first (upper-left) source marker followed by the upper-right marker.
    var corners = new[] { "01", "10", "32", "23", "02", "20", "31", "13" };
    for (ushort orientation = 1; orientation <= 8; orientation++)
    {
      var path = Path.Combine(root, "orientation-" + orientation + ".jpg");
      var metadata = new BitmapMetadata("jpg");
      metadata.SetQuery("/app1/ifd/{ushort=274}", orientation);
      var encoder = new JpegBitmapEncoder { QualityLevel = 96 };
      encoder.Frames.Add(BitmapFrame.Create(initial, null, metadata, null));
      using (var output = File.Create(path)) encoder.Save(output);
      var image = WallpaperImageSource.Read(path, new Size(48, 48));
      Require(image.OriginalSize == (orientation < 5 ? new Size(width, height) : new Size(height, width)), "EXIF dimensions changed.");
      var bgr = new FormatConvertedBitmap(image.Pixels, Media.PixelFormats.Bgr32, null, 0);
      for (var corner = 0; corner <= 1; corner++)
      {
        var sample = new byte[4];
        bgr.CopyPixels(new System.Windows.Int32Rect(corner == 0 ? 2 : bgr.PixelWidth - 3, 2, 1, 1), sample, 4, 0);
        var color = markers[corners[orientation - 1][corner] - '0'];
        Require(Math.Abs(color.B - sample[0]) + Math.Abs(color.G - sample[1]) + Math.Abs(color.R - sample[2]) < 50,
          "EXIF corner orientation mismatch: " + orientation);
      }
    }
  }

  private static void CheckPlaybackOwnership(string root)
  {
    var player = new Media.MediaPlayer { SpeedRatio = 1, IsMuted = false, Volume = .65 };
    using var surface = new WallpaperPreviewSurface(root) { AllowAudio = false };
    try
    {
      surface.DisplaySharedVideo(new SharedWallpaperVideo(player, new Size(1920, 1080), Path.Combine(root, "fixture.mp4")));
      Require(surface.HasVideo && surface.IsReady && surface.IsPlaying && surface.SharePlayingVideo() is null,
        "The silent preview took ownership of the wallpaper player.");
      surface.Pause();
      surface.SetPresentation(WallpaperPresentation.Default with { IsMuted = true, PlaybackSpeed = 1.5 });
      surface.Play();
      var cover = WallpaperImageSource.Read(Path.Combine(root, "landscape.png"), new Size(256, 128)).Pixels;
      surface.SuspendToStill(cover);
      Require(surface.HasRestoreStill && !surface.HasVideo && !surface.IsPlaying &&
        ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 18).ToArgb() == Color.CornflowerBlue.ToArgb(),
        "Releasing a borrowed video failed to retain the wallpaper cover.");
      surface.CloseMedia();
      Require(!surface.IsReady && player.SpeedRatio == 1 && !player.IsMuted && player.Volume == .65,
        "Hiding, editing or releasing the preview modified wallpaper playback.");
    }
    finally { player.Close(); }
  }

  private static void CheckVideoRestore(string root)
  {
    var movie = Path.Combine(root, "restore.mp4");
    var pixels = new byte[320 * 180 * 4];
    var artwork = new byte[320 * 116 * 4];
    Array.Fill(artwork, (byte)200);
    WallpaperVideoEncoder.CopyLetterboxed(artwork, 320, 116, pixels, 320, 180);
    Wait(Task.Run(() => WallpaperVideoEncoder.EncodeFixture(movie, 320, 180, Enumerable.Repeat(pixels, 60).ToArray())));
    using var surface = new WallpaperPreviewSurface(Path.Combine(root, "restore-cache")) { AllowAudio = false };
    var item = new WallpaperItem(movie, "restore", ".mp4", WallpaperKind.Video, new FileInfo(movie).Length, File.GetLastWriteTime(movie));
    Wait(surface.SetSourceAsync(item));
    Wait(surface.ConfirmPlaybackAsync(CancellationToken.None));
    var position = surface.SharePlayingVideo()!.Player.Position;
    var unrelated = BitmapSource.Create(1, 1, 96, 96, Media.PixelFormats.Pbgra32, null, new byte[] { 0, 0, 255, 255 }, 4);
    unrelated.Freeze();
    surface.SuspendToStill(unrelated);
    var still = ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 18);
    Require(surface.HasRestoreStill && !surface.HasVideo && !surface.IsPlaying && still.G > 130 && Math.Abs(still.G - still.R) < 12 &&
      surface.SourcePixelSize == new Size(320, 180) &&
      !Directory.EnumerateFiles(Path.Combine(root, "restore-cache"), "wallpaper-*.mp4").Any(),
      $"The widescreen movie did not retain its decoded frame over an unrelated square cover and release its cache file ({still}).");
    var reopen = surface.SetSourceAsync(item);
    Require(ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 18).ToArgb() == still.ToArgb(),
      "Reopening the movie cleared the retained frame before playback was ready.");
    Wait(reopen);
    Require(surface.IsReady && surface.HasVideo && !surface.HasRestoreStill && surface.IsPlaying &&
      surface.SharePlayingVideo()!.Player.Position >= position,
      "The reopened video failed to resume its timeline and replace the still.");
    surface.SuspendToStill(null);
    Require(surface.HasRestoreStill && surface.SourcePixelSize == new Size(320, 180) &&
      ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 18).G > 130,
      "A movie without a library thumbnail lost its visible frame.");
    surface.SetPresentation(WallpaperPresentation.Default with { Fit = WallpaperFitMode.SmartFill });
    Wait(surface.SetSourceAsync(item));
    var shared = surface.SharePlayingVideo()!;
    Wait(Until(() => shared.ReadBorders?.Invoke() is not null));
    Require(shared.ReadBorders?.Invoke() is { X: 0, Y: >= 21 and <= 26 } &&
      ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 2).G > 130,
      "The video retained embedded bars after stable decoded frames.");
    using var preview = new WallpaperPreviewSurface(root) { AllowAudio = false };
    preview.SetPresentation(surface.Presentation with { Fit = WallpaperFitMode.MirrorFit });
    preview.DisplaySharedVideo(shared);
    Require(ManagerA7PresentationSelfTest.RenderPixel(preview, 64, 36, 32, 2).G > 130 &&
      surface.SharePlayingVideo()!.CurrentPlayer == shared.CurrentPlayer,
      "The mirrored preview lost the shared movie crop or restarted playback.");
    ManagerStandbyProbe.CheckLifetime(surface, preview);
  }

  private static void CheckLateOneSidedVideo(string root)
  {
    // Use a real H.264 stream. Its first three seconds are entirely black,
    // followed by a visible scene with a strip on the left only.
    const int width = 320, height = 180;
    var dark = new byte[width * height * 4];
    var padded = new byte[dark.Length];
    for (var i = 0; i < dark.Length; i += 4)
    {
      dark[i + 3] = padded[i + 3] = 255;
      if ((i / 4) % width >= 40) padded[i + 1] = 210;
    }
    var frames = Enumerable.Repeat(dark, 90).Concat(Enumerable.Repeat(padded, 60)).ToArray();
    var path = Path.Combine(root, "late-left.mp4");
    Wait(Task.Run(() => WallpaperVideoEncoder.EncodeFixture(path, width, height, frames)));
    using var host = new WallpaperPreviewSurface(root) { AllowAudio = false };
    host.SetPresentation(WallpaperPresentation.Default with { Fit = WallpaperFitMode.SmartFill });
    Wait(host.SetSourceAsync(new WallpaperItem(path, "late", ".mp4", WallpaperKind.Video,
      new FileInfo(path).Length, File.GetLastWriteTime(path))));
    var stream = host.SharePlayingVideo()!;
    using var preview = new WallpaperPreviewSurface(root) { AllowAudio = false };
    preview.SetPresentation(host.Presentation);
    preview.DisplaySharedVideo(stream);
    Wait(Until(() => host.MeasuredBorders is not null && preview.MeasuredBorders is not null));
    Require(host.MeasuredBorders is { Left: >= 14 and <= 18, Right: 0, Top: 0, Bottom: 0 } &&
      host.MeasuredBorders == preview.MeasuredBorders && host.SharePlayingVideo()!.CurrentPlayer == stream.Player &&
      host.IsPlaying && preview.IsPlaying && stream.BorderProbe is { Running: false },
      $"Blank intro or single-edge movie failed to converge on one shared crop ({host.MeasuredBorders}).");
    var manual = host.Presentation with { CropRightPercent = 10 };
    preview.SetPresentation(manual);
    Require(WallpaperFraming.Artwork(stream.Size, manual, preview.MeasuredBorders.GetValueOrDefault()) ==
      new Rectangle(0, 0, 288, 180) && host.Presentation != manual,
      "A preview draft changed live playback or stacked manual and automatic cuts.");
    preview.SetPresentation(host.Presentation);
    Require(preview.MeasuredBorders == host.MeasuredBorders && stream.BorderProbe is { Running: false },
      "Resetting manual framing re-probed a shared movie.");
  }

  private static void CheckVideoSizing()
  {
    var original = new Size(3840, 2160);
    var window = new Size(1477, 951);
    var fill = WallpaperPresentation.Default;
    Require(WallpaperPlaybackSizing.Choose(original, window, fill) == new Size(1728, 972),
      "A window-sized decode must cover each actual output pixel while preserving the original aspect.");
    Require(WallpaperPlaybackSizing.Choose(original, window, fill with { Fit = WallpaperFitMode.Center }) == original &&
      WallpaperPlaybackSizing.Choose(original, window, fill with { Fit = WallpaperFitMode.Tile }) == original &&
      WallpaperPlaybackSizing.Choose(original, new Size(3400, 2000), fill) == original &&
      WallpaperPlaybackSizing.Choose(original, window, fill with { ZoomPercent = 240 }) == original,
      "Pixel-size, tiled, large and high-zoom layouts must select the original movie.");
    Require(WallpaperPlaybackSizing.Choose(original, new Size(400, 225), fill) == new Size(480, 270) &&
      WallpaperPlaybackSizing.Choose(original, window, fill, lowGpu: true) == new Size(1280, 720) &&
      WallpaperPlaybackSizing.Choose(original, window, fill with { Fit = WallpaperFitMode.Tile }, lowGpu: true) == original &&
      WallpaperPlaybackSizing.Choose(new Size(800, 450), window, fill, lowGpu: true) == new Size(800, 450),
      "Preview and economical video sizes must respect source pixels and explicit original-pixel layouts.");
    var portrait = new Size(2160, 3840);
    foreach (var mode in new[] { WallpaperFitMode.Fit, WallpaperFitMode.Fill, WallpaperFitMode.Stretch })
    {
      var presentation = fill with { Fit = mode };
      var wanted = WallpaperPlaybackSizing.Required(portrait, new Size(520, 860), presentation);
      var decoded = WallpaperPlaybackSizing.Choose(portrait, new Size(520, 860), presentation);
      Require(decoded.Width >= wanted.Width && decoded.Height >= wanted.Height &&
        Math.Abs((double)decoded.Width / decoded.Height - (double)portrait.Width / portrait.Height) < .002,
        "A non-landscape source must keep sufficient pixels on both physical axes.");
    }
  }

  private static void CheckLibraryWorkingSet(string root)
  {
    var items = Enumerable.Range(0, 100).Select(index => new WallpaperItem(Path.Combine(root, index + ".png"),
      index.ToString("D3"), ".png", WallpaperKind.Image, 10, DateTime.UnixEpoch)).ToArray();
    var pixels = BitmapSource.Create(1, 1, 96, 96, Media.PixelFormats.Pbgra32, null, new byte[4], 4);
    pixels.Freeze();
    using var cache = new WallpaperThumbnailCache((_, _) => pixels);
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(new AppSettings { LibraryPath = root, AutoCheckUpdates = false });
    using var service = new DreamSkinService(new RuntimeProvisioner(Path.Combine(root, "runtime")),
      (_, _, _) => throw new InvalidOperationException("Unexpected client call."), nativeDataRoot: Path.Combine(root, "native"), clientRunningProbe: () => false);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, thumbnailCache: cache,
      loadLibrary: (_, _, _) => Task.FromResult<IReadOnlyList<WallpaperItem>>(items));
    model.SetLibraryThumbnailVisibility(false);
    Wait(model.ReloadLibraryAsync());
    model.PrioritizeWallpaperThumbnails(model.Wallpapers.Take(5).ToArray());
    Wait(model.ThumbnailsReady);
    Require(model.Wallpapers.Count == 100 && model.ThumbnailStatistics.Decodes == 0,
      "The tray must index wallpapers without decoding gallery thumbnails.");
    Require(model.SetLibraryThumbnailVisibility(true), "Restoring the library must request its viewport.");
    Wait(model.ThumbnailsReady);
    Require(model.ThumbnailStatistics.Decodes == 12, "Restoring did not warm the original viewport.");
    Wait(model.ReloadLibraryAsync());
    Wait(model.ThumbnailsReady);
    Require(model.Wallpapers.Count == 100 && model.ThumbnailStatistics.Decodes == 12, "Opening a large library decoded distant rows.");
    var first = model.Wallpapers.Take(8).ToArray();
    var last = model.Wallpapers.TakeLast(8).ToArray();
    model.PrioritizeWallpaperThumbnails(last);
    Wait(Until(() => last.All(card => card.Thumbnail is not null)));
    Require(first.All(card => card.Thumbnail is null) && model.Wallpapers.Count(card => card.Thumbnail is not null) == 8,
      "Offscreen image controls kept distant rows alive.");
    var count = model.ThumbnailStatistics.Decodes;
    model.PrioritizeWallpaperThumbnails(first);
    Require(first.All(card => card.Thumbnail is not null) && model.ThumbnailStatistics.Decodes == count,
      "Scrolling back decoded warm thumbnails again.");
  }

  private static async Task Until(Func<bool> condition)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    while (!condition()) await Task.Delay(10, timeout.Token);
  }

  internal static void Wait(Task task)
  {
    var dispatcher = Dispatcher.CurrentDispatcher;
    var frame = new DispatcherFrame();
    var bounded = task.WaitAsync(TimeSpan.FromSeconds(12));
    _ = bounded.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
    Dispatcher.PushFrame(frame);
    bounded.GetAwaiter().GetResult();
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A16 media performance: " + message); }
}
