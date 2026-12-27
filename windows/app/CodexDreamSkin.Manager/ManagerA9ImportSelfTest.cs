using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace CodexDreamSkin.Manager;

internal static class ManagerA9ImportSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var previousContext = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a9-import-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory); var report = new List<string>();
    try
    {
      var items = Fixtures(directory);
      CheckPreviewFiles(items, report);
      CheckFullPreview(directory, items, report);
      CheckWorkshopPreviews(runtime, directory, report);
      CheckFullRefreshCancellation(items, report);
      CheckInteraction(items, report);
      CheckCancellation(items, report);
      CheckStalePage(items, report);
      CheckImportTransaction(items, report);
      RenderThemes(items, report);
      report.Add("PASS no HWND, user input, actual import, official client access or source-file changes");
    }
    catch (Exception exception) { report.Add("FAIL " + exception); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-import-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previousContext);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a9-import-fixture-", StringComparison.Ordinal), "Unexpected fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(directory);
      Directory.Delete(directory, recursive: true);
    }
  }
  private static WallpaperEngineItem[] Fixtures(string root)
  {
    var wide = Path.Combine(root, "wide"); var portrait = Path.Combine(root, "portrait"); var missing = Path.Combine(root, "missing");
    Directory.CreateDirectory(wide); Directory.CreateDirectory(portrait); Directory.CreateDirectory(missing);
    Paint(Path.Combine(wide, "preview.png"), 960, 320);
    Paint(Path.Combine(portrait, "preview.png"), 320, 640);
    Directory.CreateDirectory(Path.Combine(wide, "nested"));
    File.WriteAllBytes(Path.Combine(wide, "nested", "scene.pkg"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(portrait, "video.mp4"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(missing, "scene.pkg"), new byte[] { 1, 2, 3 });
    var items = new List<WallpaperEngineItem>();
    for (var index = 0; index < 65; index++)
    {
      var path = index == 2 ? missing : index % 2 == 0 ? wide : portrait;
      var relative = index == 2 ? "scene.pkg" : index % 2 == 0 ? @"nested\scene.pkg" : "video.mp4";
      items.Add(new WallpaperEngineItem((10000 + index).ToString(), index == 0 ? "海风与天际线 · 横向完整构图" : index == 1 ? "森林里的光 · 纵向完整构图" :
        index == 2 ? "预览缺失的场景" : $"私有壁纸 {index + 1:00}", root, path, relative, Path.Combine(path, relative),
        index % 2 == 0 ? WallpaperKind.Scene : WallpaperKind.Video, 1024 * (index + 1)));
    }
    return items.ToArray();
  }
  private static void Paint(string path, int width, int height)
  {
    using var image = new Drawing.Bitmap(width, height);
    using var graphics = Drawing.Graphics.FromImage(image);
    graphics.Clear(Drawing.Color.FromArgb(38, 118, 168));
    graphics.FillRectangle(Drawing.Brushes.Gold, 0, 0, width * 0.12f, height);
    graphics.FillRectangle(Drawing.Brushes.Magenta, width * 0.88f, 0, width * 0.12f, height);
    graphics.FillRectangle(Drawing.Brushes.Lime, width * 0.12f, 0, width * 0.76f, height * 0.12f);
    graphics.FillRectangle(Drawing.Brushes.OrangeRed, width * 0.12f, height * 0.88f, width * 0.76f, height * 0.12f);
    image.Save(path, Drawing.Imaging.ImageFormat.Png);
  }
  private static void CheckPreviewFiles(WallpaperEngineItem[] items, List<string> report)
  {
    var wide = Pump(WallpaperImportPreview.LoadAsync(items[0], CancellationToken.None));
    var portrait = Pump(WallpaperImportPreview.LoadAsync(items[1], CancellationToken.None));
    Require(wide is { IsFrozen: true } && Math.Abs(wide.PixelWidth / (double)wide.PixelHeight - 3) < 0.03 &&
      portrait is { IsFrozen: true } && Math.Abs(portrait.PixelWidth / (double)portrait.PixelHeight - 0.5) < 0.01,
      "Project preview did not preserve portrait/landscape proportions.");
    Require(WallpaperImportPreview.FindProjectPreview(items[0]) == Path.Combine(items[0].ProjectDirectory, "preview.png"),
      "Scene thumbnail resolution followed a nested media directory instead of project preview.");
    Require(Pump(WallpaperImportPreview.LoadAsync(items[2], CancellationToken.None)) is null, "A scene without a preview was decoded as an image.");
    foreach (var item in items.Take(2))
      using (File.Open(Path.Combine(item.ProjectDirectory, "preview.png"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    report.Add("PASS project-root scene preview / video project preview / complete aspect ratio / frozen bitmaps / closed source handles");
  }
  private static WallpaperImportWindow Window(WallpaperEngineItem[] items, ManagerTheme? theme = null,
    Func<WallpaperEngineItem, CancellationToken, Task<Imaging.BitmapSource?>>? loader = null,
    Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview = null) =>
    new(null, theme ?? new ManagerTheme(false), _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(items),
      new ImportQueueUiFixture(), loader, fullPreview);
  private static void CheckFullPreview(string directory, WallpaperEngineItem[] items, List<string> report)
  {
    var project = Path.Combine(directory, "square-cover"); Directory.CreateDirectory(project);
    var coverPath = Path.Combine(project, "preview.png"); Paint(coverPath, 320, 320);
    var mediaPath = Path.Combine(project, "scene.pkg"); File.WriteAllBytes(mediaPath, new byte[] { 1, 2, 3 });
    var source = items[0] with { WorkshopId = "20000", Name = "场景夹具 · 已生成完整画面", ProjectDirectory = project,
      RelativePath = "scene.pkg", MediaPath = mediaPath };
    var pending = source with { WorkshopId = "20001", Name = "场景夹具 · 等待生成完整预览" };
    // A real non-16:9 canvas catches both square-cover reuse and forced widescreen sizing.
    var rendered = Path.Combine(directory, "rendered.png"); Paint(rendered, 1966, 1420);
    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(rendered))).ToLowerInvariant();
    var scene = new WallpaperRenderedScene(Path.Combine(directory, hash + ".png"), 1966, 1420, hash);
    File.Move(rendered, scene.Path);
    var full = Pump(WallpaperImportPreview.LoadRenderedSceneAsync(scene, CancellationToken.None));
    Require(full is { Kind: WallpaperImportPreviewKind.FullScene, Bitmap.IsFrozen: true } && full.IsComplete &&
      full.SourceSize == new Drawing.Size(1966, 1420) && full.Bitmap!.PixelWidth <= WallpaperThumbnailCache.PixelLimit &&
      Math.Abs(full.Bitmap!.PixelWidth / (double)full.Bitmap.PixelHeight - 1966d / 1420) < 0.005,
      "Verified full-scene decoding changed the source's original non-square aspect ratio.");
    var fallback = Pump(WallpaperImportPreview.LoadResultAsync(source, CancellationToken.None));
    Require(fallback.Kind == WallpaperImportPreviewKind.WorkshopCover && !fallback.IsComplete &&
      fallback.Bitmap!.PixelWidth == fallback.Bitmap.PixelHeight, "A square Workshop cover was misidentified as a complete scene.");
    var corruptMetadata = scene with { PixelWidth = scene.PixelWidth + 1 };
    var rejected = Pump(WallpaperImportPreview.LoadResultAsync(source, CancellationToken.None,
      async (_, token) => await WallpaperImportPreview.LoadRenderedSceneAsync(corruptMetadata, token)));
    Require(rejected.Kind == WallpaperImportPreviewKind.WorkshopCover && !rejected.IsComplete,
      "An invalid cached scene was labelled as complete instead of retaining its cover.");
    var legacyCalls = 0;
    var priority = Window(new[] { source, items[1] }, loader: (_, _) => { legacyCalls++; return Task.FromResult(fallback.Bitmap); },
      fullPreview: (item, _) => Task.FromResult<WallpaperImportPreviewResult?>(item.Kind == WallpaperKind.Scene ? full :
        new WallpaperImportPreviewResult(full.Bitmap, WallpaperImportPreviewKind.VideoFrame)));
    try
    {
      Pump(priority.InitializeAsync()); Pump(priority.PreviewsReady);
      Require(legacyCalls == 0 && priority.Cards[0].PreviewKind == WallpaperImportPreviewKind.FullScene &&
        priority.Cards[1].PreviewKind == WallpaperImportPreviewKind.VideoFrame && priority.Cards.All(card => card.HasCompletePreview),
        "A verified full provider did not take priority over the compatible legacy thumbnail provider.");
    }
    finally { Pump(priority.StopAsync()); }
    var videoThumbnail = new WallpaperImportCard(items[1]);
    videoThumbnail.SetPreview(new(full.Bitmap, WallpaperImportPreviewKind.VideoThumbnail));
    Require(!videoThumbnail.HasCompletePreview && videoThumbnail.Detail == "视频缩略预览" && videoThumbnail.PreviewLabel == "视频缩略预览",
      "A shell video thumbnail promised a complete frame or future frame generation.");

    var available = false; var calls = new List<string>(); var theme = new ManagerTheme(false);
    var window = Window(new[] { source, pending }, theme, fullPreview: async (item, token) =>
    {
      calls.Add(item.WorkshopId);
      if (!available || item.WorkshopId != source.WorkshopId) return null;
      return await WallpaperImportPreview.LoadRenderedSceneAsync(scene, token);
    });
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
      window.Cards[1].IsSelected = true; window.Cards[0].IsSelected = true;
      Require(window.Cards.All(card => card.PreviewKind == WallpaperImportPreviewKind.WorkshopCover) &&
        Named<Controls.TextBlock>(window, "ImportPreviewHint").Text == "工坊作者封面（临时） · 320×320",
        "The initial square cover was not explicitly identified as a pending complete preview.");
      window.ConstrainToWorkArea(800, 480); window.Width = 620;
      var size = new Wpf.Size(window.Width, window.Height); var root = window.RootView; window.Content = null;
      root.Measure(size); root.Arrange(new Wpf.Rect(size)); root.UpdateLayout(); Drain();
      SaveBitmap(root, size, "codex-a9-import-cover-pending-620x456-150dpi.png", 144);
      var controls = Named<Controls.ItemsControl>(window, "ImportCards").Items.Cast<object>().ToArray();
      var otherBitmap = window.Cards[1].Thumbnail; var selected = window.CaptureSelection(false).ToArray();
      var active = window.ActiveCard; var scroll = Named<Controls.ScrollViewer>(window, "ImportListScroll").VerticalOffset;
      var pageText = Named<Controls.TextBlock>(window, "ImportPageStatus").Text;
      var statusText = Named<Controls.TextBlock>(window, "ImportStatus").Text;
      available = true; calls.Clear(); Pump(window.RefreshCompletedPreviewsAsync());
      root.UpdateLayout(); Drain();
      Require(window.Cards[0].HasCompletePreview && window.Cards[0].PreviewKind == WallpaperImportPreviewKind.FullScene &&
        Math.Abs(window.Cards[0].Thumbnail!.PixelWidth / (double)window.Cards[0].Thumbnail!.PixelHeight - 1966d / 1420) < 0.005 &&
        ReferenceEquals(otherBitmap, window.Cards[1].Thumbnail) && window.Cards[1].PreviewKind == WallpaperImportPreviewKind.WorkshopCover,
        "Late full-scene completion failed to update only its matching card.");
      Require(controls.SequenceEqual(Named<Controls.ItemsControl>(window, "ImportCards").Items.Cast<object>()) &&
        selected.SequenceEqual(window.CaptureSelection(false)) && ReferenceEquals(active, window.ActiveCard) &&
        scroll == Named<Controls.ScrollViewer>(window, "ImportListScroll").VerticalOffset &&
        pageText == Named<Controls.TextBlock>(window, "ImportPageStatus").Text &&
        statusText == Named<Controls.TextBlock>(window, "ImportStatus").Text,
        "Refreshing a completed scene rebuilt the page, moved its viewport, lost selection or overwrote import status.");
      var large = Named<Controls.Image>(window, "ImportLargePreview");
      Require(ReferenceEquals(large.Source, window.Cards[0].Thumbnail) && large.Stretch == Media.Stretch.Uniform &&
        Named<Controls.TextBlock>(window, "ImportPreviewHint").Text == "完整场景 · 1966×1420" &&
        Descendants<Controls.TextBlock>((Wpf.DependencyObject)controls[0]).Any(text => text.Text == "完整场景 · 1966×1420") &&
        Descendants<Controls.TextBlock>((Wpf.DependencyObject)controls[1]).Any(text => text.Text == "临时工坊封面 · 320×320"),
        "The existing card label or active large preview did not update with the verified image.");
      AssertFullPreviewPixels(large, root);
      SaveBitmap(root, size, "codex-a9-import-full-preview-dark-620x456-150dpi.png", 144);
      theme.Apply(true); root.UpdateLayout(); Drain(); AssertFullPreviewPixels(large, root);
      SaveBitmap(root, size, "codex-a9-import-full-preview-light-620x456-150dpi.png", 144);
      calls.Clear(); Pump(window.RefreshCompletedPreviewsAsync());
      Require(calls.SequenceEqual(new[] { pending.WorkshopId }), "A completed full-scene image was repeatedly polled and hashed.");
      Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "The full-preview regression created a native window.");
    }
    finally { Pump(window.StopAsync()); }
    Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(scene.Path))).Equals(hash, StringComparison.OrdinalIgnoreCase),
      "Previewing modified the verified original PNG.");
    foreach (var path in new[] { coverPath, scene.Path })
      using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    report.Add("PASS square cover clearly labelled / verified non-16:9 scene takes priority / invalid cache retains cover / honest video thumbnail / in-place full preview without selection, controls, scroll or status reset / completed previews not polled / four edge pixels in dark and light 150-DPI offscreen renders / handles closed");
  }
  private static void CheckWorkshopPreviews(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var steam = Path.Combine(root, "steam"); var workshop = WorkshopDownloadCatalog.ContentRoot(steam);
    var native = Path.Combine(root, "native"); var cache = Path.Combine(native, "scene-renders");
    Directory.CreateDirectory(cache);
    static string Hash(string file)
    {
      using var input = File.OpenRead(file);
      return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }
    string Project(string id, string type, string file)
    {
      var directory = Path.Combine(workshop, id); Directory.CreateDirectory(directory);
      File.WriteAllText(Path.Combine(directory, "project.json"), JsonSerializer.Serialize(new { type, file, preview = "preview.png" }));
      Paint(Path.Combine(directory, "preview.png"), 160, 160);
      return directory;
    }
    var page = Path.Combine(Project("301", "web", "index.html"), "index.html");
    File.WriteAllText(page, "<canvas></canvas>");
    Project("302", "application", "never-run.exe");
    Require(WorkshopProjectedCover.TryRead(workshop, "301", out var web), "Missing private Web fixture.");
    Require(WorkshopProjectedCover.TryRead(workshop, "302", out var app), "Missing private application fixture.");
    var project = Project("303", "video", "movie.mp4"); var path = Path.Combine(project, "movie.mp4");
    const int width = 3840, height = 2160, seconds = 1;
    Task.Run(() =>
    {
      var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)192);
      WallpaperVideoEncoder.EncodeFixture(path, width, height, Enumerable.Repeat(pixels, 30).ToArray());
    }).GetAwaiter().GetResult();
    var video = new WallpaperEngineItem("303", "原片", workshop, project, "movie.mp4", path, WallpaperKind.Video, new FileInfo(path).Length);
    var hash = Hash(path); var movie = Path.Combine(cache, hash + ".mp4");
    File.Copy(path, movie);
    void Recording(WallpaperEngineItem item, string sourceHash)
    {
      var key = WallpaperSceneRenderer.VideoSourceKey(item.MediaPath, seconds);
      File.WriteAllText(Path.Combine(cache, key + ".video.json"), JsonSerializer.Serialize(new
      {
        Schema = 1, SourcePath = item.MediaPath, PackageSha256 = sourceHash,
        ProjectSha256 = Hash(Path.Combine(item.ProjectDirectory, "project.json")),
        SourceWidth = width, SourceHeight = height, Width = width, Height = height, Seconds = seconds, Fps = 30,
        WallpaperVideoEncoder.Bitrate, Format = WallpaperVideoEncoder.FormatVersion, VideoSha256 = hash
      }));
    }
    var host = new ManagerA14PlaylistSelfTest.FixtureHost();
    using var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected command."),
      host, native, () => false, engineRunningProbe: () => false, steamLibraries: () => new[] { steam })
      { IsTrustedVideoWorkshop = candidate => candidate == workshop };
    var calls = 0;
    Task<WallpaperImportPreviewResult?> Full(WallpaperEngineItem item, CancellationToken token)
    { calls++; return service.ReadImportPreviewAsync(item, seconds, token); }
    var lateDirectory = Project("305", "application", "never-run.exe");
    var lateCover = Path.Combine(lateDirectory, "preview.png"); File.Delete(lateCover);
    Require(WorkshopProjectedCover.TryRead(workshop, "305", out var late), "Missing private cover recovery fixture.");
    var window = Window(new[] { web.Item, app.Item, late.Item }, fullPreview: Full);
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
      var pending = window.Cards[0]; var application = window.Cards[1];
      Require(calls == 1 && pending.PreviewLabel == "工坊作者封面（临时） · 160×160" &&
        application.PreviewLabel == "工坊作者封面 · 160×160" && window.Cards[2].Thumbnail is null && window.Cards.All(card => !card.HasCompletePreview),
        "Web and application covers were mislabeled or the application was sent for video decoding.");
      pending.IsSelected = true;
      Recording(web.Item, WallpaperSceneRenderer.WebContentHash(web.Item.ProjectDirectory, default));
      Paint(lateCover, 320, 240);
      Pump(window.RefreshCompletedPreviewsAsync(automatic: true));
      Require(window.Cards[2].PreviewLabel == "工坊作者封面 · 320×240", "An offline cover did not appear after being restored.");
      Require(pending.PreviewKind == WallpaperImportPreviewKind.RecordingFrame && pending.IsSelected && pending.HasCompletePreview &&
        pending.Thumbnail is { IsFrozen: true, PixelWidth: 512, PixelHeight: 288 } && window.ActiveCard == pending &&
        Named<Controls.TextBlock>(window, "ImportPreviewHint").Text == "网页录像帧 · 3840×2160" &&
        ReferenceEquals(Named<Controls.Image>(window, "ImportLargePreview").Source, pending.Thumbnail),
        "A verified Web recording failed to upgrade the selected cover in place at its true dimensions.");
      Pump(window.RefreshCompletedPreviewsAsync());
      Require(calls == 2, "A complete Web frame or a cover-only application was repeatedly queried.");
    }
    finally { Pump(window.StopAsync()); }
    File.AppendAllText(page, " ");
    Require(Pump(WallpaperImportPreview.LoadResultAsync(web.Item, default, Full)).Kind == WallpaperImportPreviewKind.WorkshopCover,
      "A stale Web recording replaced the current author's cover.");
    File.WriteAllText(page, "<canvas></canvas>");

    var sceneDirectory = Project("304", "scene", "scene.json"); var package = Path.Combine(sceneDirectory, "scene.pkg");
    var sceneBytes = JsonSerializer.SerializeToUtf8Bytes(new { general = new { orthogonalprojection = new { width, height } } });
    using (var output = File.Create(package))
    using (var writer = new BinaryWriter(output))
    {
      writer.Write(8); writer.Write("PKGV0023"u8); writer.Write(1); writer.Write(10); writer.Write("scene.json"u8);
      writer.Write(0); writer.Write(sceneBytes.Length); writer.Write(sceneBytes);
    }
    var scene = new WallpaperEngineItem("304", "场景", workshop, sceneDirectory, "scene.pkg", package, WallpaperKind.Scene, new FileInfo(package).Length);
    Recording(scene, Hash(package));
    var recording = Pump(WallpaperImportPreview.LoadResultAsync(scene, default, Full));
    Require(recording is { Kind: WallpaperImportPreviewKind.RecordingFrame, IsComplete: true } && recording.SourceSize == new Drawing.Size(width, height),
      "A scene with only a verified recording fell back to its small cover.");
    var rendered = Path.Combine(root, "full-scene.png"); Paint(rendered, width, height);
    var pngHash = Hash(rendered); var still = Path.Combine(cache, pngHash + ".png"); File.Move(rendered, still);
    File.WriteAllText(Path.Combine(cache, WallpaperSceneRenderer.SourceKey(package) + ".json"), JsonSerializer.Serialize(new
    {
      Schema = 1, SourcePath = package, PackageSha256 = Hash(package),
      ProjectSha256 = Hash(Path.Combine(sceneDirectory, "project.json")), Width = width, Height = height, ImageSha256 = pngHash
    }));
    Require(Pump(WallpaperImportPreview.LoadResultAsync(scene, default, Full)).Kind == WallpaperImportPreviewKind.FullScene,
      "The verified full canvas did not take precedence over its letterbox-capable recording.");
    var original = Pump(WallpaperImportPreview.LoadResultAsync(video, default, Full));
    Require(!WorkshopOriginalStream.IsLargeVideo(video) && !WorkshopOriginalStream.TryDescribe(workshop, "303", out _) &&
      original is { Kind: WallpaperImportPreviewKind.VideoFrame, IsComplete: true } && original.SourceSize == new Drawing.Size(width, height),
      "A small original was not previewed or became eligible for large direct streaming.");
    Require(Pump(WallpaperImportPreview.TryFullAsync(video with { Length = video.Length + 1 }, default, Full)) is null,
      "A replaced or length-mismatched original was accepted.");
    service.IsTrustedVideoWorkshop = _ => false;
    Require(Pump(WallpaperImportPreview.TryFullAsync(video, default, Full)) is null, "An unregistered library supplied a movie frame.");
    service.IsTrustedVideoWorkshop = candidate => candidate == workshop;
    File.WriteAllText(Path.Combine(project, "project.json"), JsonSerializer.Serialize(new { type = "video", file = "../movie.mp4" }));
    Require(Pump(WallpaperImportPreview.LoadResultAsync(video, default, Full)).Kind == WallpaperImportPreviewKind.WorkshopCover,
      "A changed project declaration escaped its folder or hid a separate author cover.");
    // Change an MP4 brand byte, leaving the length, ftyp signature and local
    // data-reference structure intact. The digest must still fail.
    using (var output = new FileStream(movie, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      output.Position = 8; var brand = output.ReadByte();
      output.Position = 8; output.WriteByte((byte)(brand ^ 1));
      output.Position = 0; WorkshopOriginalStream.CheckContainer(output, ".mp4");
    }
    Require(Pump(WallpaperImportPreview.LoadResultAsync(web.Item, default, Full)).Kind == WallpaperImportPreviewKind.WorkshopCover &&
      Hash(path) == hash && Hash(still) == pngHash && host.Attempted.Count == 0 &&
      Directory.EnumerateFiles(native, "*.png", SearchOption.AllDirectories).SequenceEqual(new[] { still }),
      "A corrupt clip was used or previewing wrote a new still, changed an original, or applied a wallpaper.");
    report.Add("PASS Web author cover upgraded in place / application cover only / real 4K recording and original frames / scene without PNG / rejected stale, corrupt and untrusted sources / no temporary still files");
  }
  private static void CheckFullRefreshCancellation(WallpaperEngineItem[] items, List<string> report)
  {
    var bitmap = Pump(WallpaperImportPreview.LoadAsync(items[0], CancellationToken.None));
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var gated = false; var started = 0; var calls = new List<string>();
    var window = Window(items, loader: (_, _) => Task.FromResult(bitmap), fullPreview: async (item, _) =>
    {
      if (!gated) return null;
      calls.Add(item.WorkshopId);
      if (int.Parse(item.WorkshopId) >= 10060) return null;
      started++; await gate.Task; // Deliberately ignore cancellation to exercise the obsolete-page guard.
      return new WallpaperImportPreviewResult(bitmap, item.Kind == WallpaperKind.Scene ? WallpaperImportPreviewKind.FullScene : WallpaperImportPreviewKind.VideoFrame);
    });
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
      window.Cards[0].IsSelected = true; gated = true;
      var refresh = window.RefreshCompletedPreviewsAsync(); PumpUntil(() => started == 2);
      window.ChangePage(1); gate.SetResult(); Pump(refresh); Pump(window.PreviewsReady);
      Require(window.Cards.Take(WallpaperImportWindow.PageSize).All(card => card.Thumbnail is null) &&
        window.VisibleCards.All(card => card.Thumbnail is not null && !card.HasCompletePreview) && window.Cards[0].IsSelected,
        "A cancelled full-preview refresh repainted an obsolete page or lost its selection.");
      calls.Clear(); Pump(window.RefreshCompletedPreviewsAsync());
      Require(calls.Count == 5 && calls.All(id => window.VisibleCards.Any(card => card.Item.WorkshopId == id)),
        "Full-preview refresh read projects outside the current page.");
    }
    finally { gate.TrySetResult(); Pump(window.StopAsync()); }
    var active = 0; started = 0; gated = false;
    var closing = Window(items, loader: (_, _) => Task.FromResult(bitmap), fullPreview: async (_, token) =>
    {
      if (!gated) return null;
      started++; Interlocked.Increment(ref active);
      try { await Task.Delay(Timeout.Infinite, token); return null; }
      finally { Interlocked.Decrement(ref active); }
    });
    Pump(closing.InitializeAsync()); Pump(closing.PreviewsReady); gated = true;
    var closingRefresh = closing.RefreshCompletedPreviewsAsync(); PumpUntil(() => started == 2);
    Pump(closing.StopAsync());
    Require(active == 0 && started == 2 && closingRefresh.IsCompleted && closing.PreviewsReady.IsCompleted &&
      closing.Cards.All(card => card.Thumbnail is null), "Closing did not cancel and drain bounded full-preview work.");
    report.Add("PASS refresh only current pending page / obsolete full results ignored / selection retained on page change / close cancels and drains two workers without native input");
  }
  private static void AssertFullPreviewPixels(Controls.Image image, Wpf.FrameworkElement root)
  {
    Require(image.RenderSize.Width >= 70 && image.RenderSize.Height >= 70, "The large full preview has no usable layout.");
    var bounds = image.TransformToAncestor(root).TransformBounds(new Wpf.Rect(image.RenderSize));
    var frame = Descendants<Controls.Border>(root).Single(border => border.Name == "ImportPreviewFrame");
    var frameBounds = frame.TransformToAncestor(root).TransformBounds(new Wpf.Rect(frame.RenderSize));
    Require(new Wpf.Rect(root.RenderSize).Contains(bounds) && frameBounds.Contains(bounds),
      $"The full preview escaped its visible frame: image {bounds}, frame {frameBounds}, root {root.RenderSize}.");
    // Rendering the Image alone retains its parent-relative layout offset. A
    // bitmap sized only to RenderSize would then cut off its right/bottom edges.
    // Crop the real window render instead: this also exercises ancestor clipping.
    var rendered = new Imaging.RenderTargetBitmap((int)Math.Ceiling(root.RenderSize.Width),
      (int)Math.Ceiling(root.RenderSize.Height), 96, 96, Media.PixelFormats.Pbgra32);
    rendered.Render(root);
    var left = (int)Math.Floor(bounds.Left); var top = (int)Math.Floor(bounds.Top);
    var width = (int)Math.Ceiling(bounds.Right) - left; var height = (int)Math.Ceiling(bounds.Bottom) - top;
    var bitmap = new Imaging.CroppedBitmap(rendered, new Wpf.Int32Rect(left, top, width, height));
    var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
    var gold = 0; var magenta = 0; var green = 0; var orange = 0;
    for (var index = 0; index < pixels.Length; index += 4)
    {
      var b = pixels[index]; var g = pixels[index + 1]; var r = pixels[index + 2];
      if (r > 220 && g > 175 && b < 60) gold++;
      if (r > 220 && b > 220 && g < 60) magenta++;
      if (g > 220 && r < 60 && b < 60) green++;
      if (r > 220 && g > 35 && g < 100 && b < 60) orange++;
    }
    Require(gold > 30 && magenta > 30 && green > 30 && orange > 30,
      $"The full-preview image is blank or crops a source edge: {gold}/{magenta}/{green}/{orange}; image {bounds}, frame {frameBounds}.");
  }
  private static void CheckInteraction(WallpaperEngineItem[] items, List<string> report)
  {
    var window = Window(items); Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
    try
    {
      Require(window.Cards.Count == 65 && window.VisibleCards.Count == WallpaperImportWindow.PageSize, "The import list lost projects or its page bound.");
      Require(!Named<Controls.Button>(window, "ImportSelectedButton").IsEnabled && Named<Controls.Button>(window, "ImportAllButton").IsEnabled,
        "Import controls do not reflect the real selection.");
      window.Cards[0].IsSelected = true; window.Cards[1].IsSelected = true;
      var selected = window.CaptureSelection(false);
      Named<Controls.TextBox>(window, "ImportSearch").Text = "私有壁纸 65"; Pump(window.PreviewsReady);
      Require(window.VisibleCards.Count == 1 && window.CaptureSelection(false).Count == 2 && window.CaptureSelection(true).Count == 65,
        "Filtering lost selections or made import-all include only the filtered page.");
      Named<Controls.TextBox>(window, "ImportSearch").Text = ""; window.ChangePage(1); Pump(window.PreviewsReady);
      Require(window.VisibleCards.Count == 5 && window.CaptureSelection(false).Count == 2 &&
        window.Cards.Where(card => !window.VisibleCards.Contains(card)).All(card => card.Thumbnail is null),
        "Pagination lost selected references or retained off-page bitmap memory.");
      window.Cards[64].IsSelected = true;
      Require(selected.Count == 2 && selected[0] == items[0] && selected[1] == items[1], "Selection snapshots changed after further edits.");
      Require(window.ActiveCard == window.Cards[64] && Named<Controls.Image>(window, "ImportLargePreview").Stretch == Media.Stretch.Uniform,
        "The selected card did not drive a complete-ratio large preview.");
      Named<Controls.Button>(window, "ClearImportSelection").RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      Require(window.CaptureSelection(false).Count == 0, "Clear selection did not clear hidden pages.");
      Named<Controls.Button>(window, "SelectImportPage").RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      Require(window.CaptureSelection(false).Count == 5, "Select page selected unrelated pages.");
      report.Add("PASS multi-select / stable selection across search and pages / all means every project / immutable snapshot / bounded page images");
    }
    finally { Pump(window.StopAsync()); }
    Require(window.Cards.All(card => card.Thumbnail is null) && Named<Controls.Image>(window, "ImportLargePreview").Source is null, "Disposal retained preview images.");
  }
  private static void CheckCancellation(WallpaperEngineItem[] items, List<string> report)
  {
    var enumerationCancelled = false;
    var loading = new WallpaperImportWindow(null, new(false), async token =>
    {
      try { await Task.Delay(Timeout.Infinite, token); }
      finally { enumerationCancelled = token.IsCancellationRequested; }
      return items;
    }, new ImportQueueUiFixture());
    var initialize = loading.InitializeAsync(); Require(!initialize.IsCompleted, "Slow enumeration blocked window initialization.");
    var dispatched = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => dispatched = true));
    PumpUntil(() => dispatched);
    Pump(loading.StopAsync()); Require(enumerationCancelled && initialize.IsCompleted && loading.Cards.Count == 0, "Closing did not cancel catalog enumeration.");
    var active = 0; var started = 0; var maximum = 0;
    var window = Window(items, loader: async (_, token) =>
    {
      Interlocked.Increment(ref started); var count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count);
      try { await Task.Delay(Timeout.Infinite, token); return null; } finally { Interlocked.Decrement(ref active); }
    });
    Pump(window.InitializeAsync()); PumpUntil(() => started == 2);
    Pump(window.StopAsync());
    Require(maximum == 2 && active == 0 && started == 2 && window.PreviewsReady.IsCompleted, "Closing left queued decode work or exceeded bounded concurrency.");
    report.Add("PASS responsive asynchronous enumeration / close cancels scan and queued thumbnails / at most two decoders / fully drained disposal");
  }
  private static void CheckStalePage(WallpaperEngineItem[] items, List<string> report)
  {
    var late = new TaskCompletionSource<Imaging.BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var bitmap = Pump(WallpaperImportPreview.LoadAsync(items[0], CancellationToken.None)); var calls = 0;
    var window = Window(items, loader: (_, _) => ++calls <= 2 ? late.Task : Task.FromResult(bitmap));
    try
    {
      Pump(window.InitializeAsync()); Require(calls == 2, "The initial two requests did not start.");
      window.ChangePage(1); late.SetResult(bitmap); Pump(window.PreviewsReady);
      Require(window.Cards.Take(WallpaperImportWindow.PageSize).All(card => card.Thumbnail is null) &&
        window.VisibleCards.All(card => card.Thumbnail is not null), "A cancelled page's late thumbnails were assigned or the new page failed.");
      report.Add("PASS late cancelled preview results cannot repaint an obsolete page");
    }
    finally { Pump(window.StopAsync()); }
  }
  private static void CheckImportTransaction(WallpaperEngineItem[] items, List<string> report)
  {
    var queue = new ImportQueueUiFixture();
    var window = new WallpaperImportWindow(null, new(false),
      _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(items.Take(2).ToArray()), queue);
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
      window.Cards[0].IsSelected = window.Cards[1].IsSelected = true;
      Pump(window.BeginImportAsync(all: false)); Pump(window.BeginImportAsync(all: true));
      Require(window.IsImporting && queue.Submissions.Count == 2 && queue.Submissions[0].Count == 2 &&
        Named<Controls.Button>(window, "ImportAllButton").IsEnabled && Named<Controls.Button>(window, "ImportSelectedButton").IsEnabled &&
        Named<Controls.TextBox>(window, "ImportSearch").IsEnabled && Named<Controls.Button>(window, "CancelImportButton").IsEnabled,
        "A running queue blocked further selection/submission or closed its picker.");
      window.Cards[0].IsSelected = false;
      Require(queue.Submissions[0][0] == items[0] && queue.Submissions[0].Count == 2, "An enqueued snapshot changed with later selection edits.");
      queue.Publish(queue.ImportQueueStatus with { CurrentName = items[0].Name, Stage = "保存完成" }); Drain();
      Require(Named<Controls.TextBlock>(window, "ImportQueueStatus").Text.Contains(items[0].Name) &&
        Named<Controls.ProgressBar>(window, "ImportQueueProgress").IsIndeterminate, "The running queue did not display its real current item.");
      queue.Publish(queue.ImportQueueStatus with { BatchCompletedCount = 1, BatchTotalCount = 2 }); Drain();
      Require(Named<Controls.TextBlock>(window, "ImportQueueStatus").Text.Contains("已处理 1/2") &&
        Named<Controls.ProgressBar>(window, "ImportQueueProgress") is { Value: 50, IsIndeterminate: false },
        "Known queue totals did not produce determinate progress.");
      const string failureMessage = "私有夹具：渲染失败，源文件已保留。\n请检查场景渲染器是否可用，完成后可以返回选择再次导入。\n已经完成的项目仍保留在壁纸库中。";
      queue.Publish(new(0, 1, 1, 0, false, false, false, "", "", new[] { new WallpaperImportFailure(items[1].Name, failureMessage) })); Drain();
      Require(!window.IsImporting && window.LastResult is { ImportedCount: 1, Cancelled: false } &&
        Named<Controls.Grid>(window, "ImportOutcome").Visibility == Wpf.Visibility.Collapsed,
        "A terminal queue result replaced the still-usable selection page.");
      Named<Controls.Button>(window, "ImportFailuresButton").RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      Require(Named<Controls.ItemsControl>(window, "ImportFailures").Items.Count == 1 &&
        Named<Controls.TextBlock>(window, "ImportOutcomeSummary").Text.Contains("失败 1 个"),
        "The queue failure details omitted completed counts or the failed project.");
      window.ConstrainToWorkArea(800, 480); window.Width = 620;
      var root = window.RootView; window.Content = null; var size = new Wpf.Size(window.Width, window.Height);
      root.Measure(size); root.Arrange(new Wpf.Rect(size)); root.UpdateLayout(); Drain();
      var back = Named<Controls.Button>(window, "ReturnToImportSelection");
      var bounds = back.TransformToAncestor(root).TransformBounds(new Wpf.Rect(back.RenderSize));
      Require(bounds.Bottom <= size.Height && bounds.Width > 50 && Descendants<Controls.TextBlock>(root).Any(text => text.Text.Contains("源文件已保留")),
        "The compact import failure view hides its failure or back action.");
      Require(Named<Controls.StackPanel>(window, "ImportHeading").Visibility == Wpf.Visibility.Collapsed &&
        Named<Controls.Grid>(window, "ImportSelectionTools").Visibility == Wpf.Visibility.Collapsed,
        "The failure view reserves space for redundant headings or unavailable selection tools.");
      var failureScroll = Named<Controls.ScrollViewer>(window, "ImportFailureScroll");
      var failureViewport = Descendants<Controls.ScrollContentPresenter>(failureScroll).First();
      var failureText = Descendants<Controls.TextBlock>(failureScroll).Single(text => text.Text == failureMessage);
      failureText.BringIntoView(); root.UpdateLayout(); Drain();
      var failureBounds = failureText.TransformToAncestor(failureViewport).TransformBounds(new Wpf.Rect(failureText.RenderSize));
      Require(failureViewport.ActualHeight >= 100 && failureBounds.Top >= 0 && failureBounds.Bottom <= failureViewport.ActualHeight + 1,
        $"The compact failure view clips its first multiline failure (viewport {failureViewport.ActualHeight:F1}, bottom {failureBounds.Bottom:F1}).");
      SaveBitmap(root, size, "codex-a9-import-outcome-dark-620x456.png", 144);
      window.ReturnToSelection(); Pump(window.PreviewsReady);
      Require(Named<Controls.Grid>(window, "ImportOutcome").Visibility == Wpf.Visibility.Collapsed &&
        Named<Controls.Button>(window, "ImportAllButton").IsEnabled && Named<Controls.TextBox>(window, "ImportSearch").IsEnabled &&
        Named<Controls.Grid>(window, "ImportSelectionTools").Visibility == Wpf.Visibility.Visible &&
        Named<Controls.StackPanel>(window, "ImportHeading").Visibility == Wpf.Visibility.Collapsed,
        "Returning to compact selection did not restore its usable toolbar.");
      window.ConstrainToWorkArea(1104, 764); size = new Wpf.Size(window.Width, window.Height);
      root.Measure(size); root.Arrange(new Wpf.Rect(size)); root.UpdateLayout(); Drain();
      Require(Named<Controls.StackPanel>(window, "ImportHeading").Visibility == Wpf.Visibility.Visible,
        "Growing the import window did not restore the full-size heading.");
      queue.SetReserved(true); Drain();
      Require(!Named<Controls.Button>(window, "ImportAllButton").IsEnabled &&
        Named<Controls.TextBox>(window, "ImportSearch").IsEnabled && Named<Controls.Button>(window, "CancelImportButton").IsEnabled,
        "Update reservation disabled observation/closing or still allowed new imports.");
      queue.SetReserved(false); Drain();
      report.Add("PASS immutable enqueue snapshot / active selection and repeated submissions / current queue item / explicit full failure details / compact return controls / update reservation");
    }
    finally { Pump(window.StopAsync()); }
    foreach (var close in new[] { false, true })
    {
      var current = new ImportQueueUiFixture();
      var pending = new WallpaperImportWindow(null, new(false),
        _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(items.Take(2).ToArray()), current);
      Pump(pending.InitializeAsync()); Pump(pending.BeginImportAsync(all: true));
      if (close)
      {
        Pump(pending.StopAsync());
        Require(current.CancelCalls == 0 && current.ImportQueueStatus.IsBusy, "Closing the picker cancelled the application queue.");
      }
      else
      {
        Pump(pending.CancelImportAsync());
        Require(current.CancelCalls == 1 && !current.ImportQueueStatus.IsBusy && pending.LastResult is { Cancelled: true },
          "The explicit stop action failed to cancel remaining queued work.");
      }
      Pump(pending.StopAsync());
    }
    report.Add("PASS closing only drains picker work / explicit stop remains distinct from close");
  }
  private static void RenderThemes(WallpaperEngineItem[] items, List<string> report)
  {
    foreach (var light in new[] { false, true })
    foreach (var compact in new[] { false, true })
    {
      var window = Window(items.Take(5).ToArray(), new ManagerTheme(light));
      try
      {
        Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
        window.Cards[0].IsSelected = true; window.Cards[1].IsSelected = true;
        if (compact) { window.ConstrainToWorkArea(800, 480); window.Width = 620; }
        var size = new Wpf.Size(window.Width, window.Height); var root = window.RootView; window.Content = null;
        root.Measure(size); root.Arrange(new Wpf.Rect(size)); root.UpdateLayout(); Drain();
        Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero && window.WindowStyle == Wpf.WindowStyle.None,
          "Import rendering created a native window or retained stock framing.");
        foreach (var name in new[] { "ImportAllButton", "CancelImportButton", "ImportSelectedButton", "SelectImportPage", "ClearImportSelection" })
        {
          var control = Named<Controls.Button>(window, name);
          var bounds = control.TransformToAncestor(root).TransformBounds(new Wpf.Rect(control.RenderSize));
          Require(bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= size.Width + 1 && bounds.Bottom <= size.Height + 1 && bounds.Height >= 30,
            "An import action escaped the compact window: " + name);
        }
        var images = Descendants<Controls.Image>(root).Where(image => image.Source is not null).ToArray();
        Require(images.Length >= 5 && images.All(image => image.Stretch == Media.Stretch.Uniform), "A card or detail image crops its source.");
        Require(Named<Controls.StackPanel>(window, "ImportHeading").Visibility == (compact ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible) &&
          Named<Controls.Grid>(window, "ImportSelectionTools").Visibility == Wpf.Visibility.Visible,
          "The import heading does not adapt to compact height or its selection toolbar is missing.");
        var listScroll = Named<Controls.ScrollViewer>(window, "ImportListScroll");
        var listViewport = Descendants<Controls.ScrollContentPresenter>(listScroll).First();
        var firstCard = Named<Controls.ItemsControl>(window, "ImportCards").Items.Cast<Controls.Primitives.ToggleButton>().First();
        var firstImage = Descendants<Controls.Image>(firstCard).Single(image => image.Source is not null);
        var imageBounds = firstImage.TransformToAncestor(listViewport).TransformBounds(new Wpf.Rect(firstImage.RenderSize));
        Require(imageBounds.Top >= 0 && imageBounds.Bottom <= listViewport.ActualHeight + 1 && imageBounds.Height >= 50,
          $"The first card preview is clipped by its scroll viewport (viewport {listViewport.ActualHeight:F1}, image {imageBounds}).");
        var detailImage = Named<Controls.Image>(window, "ImportLargePreview");
        Require(detailImage.RenderSize.Height >= 70 && detailImage.Stretch == Media.Stretch.Uniform,
          "The compact detail preview lost usable height or its complete aspect ratio.");
        var dpi = compact ? 144d : 96d; var width = (int)Math.Ceiling(size.Width * dpi / 96); var height = (int)Math.Ceiling(size.Height * dpi / 96);
        var bitmap = new Imaging.RenderTargetBitmap(width, height, dpi, dpi, Media.PixelFormats.Pbgra32); bitmap.Render(root);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
        var gold = 0; var magenta = 0; var green = 0; var orange = 0;
        for (var index = 0; index < pixels.Length; index += 4)
        {
          var b = pixels[index]; var g = pixels[index + 1]; var r = pixels[index + 2];
          if (r > 220 && g > 175 && b < 60) gold++;
          if (r > 220 && b > 220 && g < 60) magenta++;
          if (g > 220 && r < 60 && b < 60) green++;
          if (r > 220 && g > 35 && g < 100 && b < 60) orange++;
        }
        Require(gold > 100 && magenta > 100 && green > 100 && orange > 100, "Rendered previews were blank or lost a colored edge.");
        var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
        var path = Path.Combine(Path.GetTempPath(), $"codex-a9-import-{(light ? "light" : "dark")}-{(compact ? "620x456-150dpi" : "1080x740")}.png");
        using var stream = File.Create(path); encoder.Save(stream);
        report.Add($"PASS offscreen {(light ? "light" : "dark")} {(compact ? "compact 150 DPI" : "1080x740")} / visible footer and complete first-card bounds / usable uniform detail / four uncropped colored edges");
      }
      finally { Pump(window.StopAsync()); }
    }
  }
  private static IEnumerable<T> Descendants<T>(Wpf.DependencyObject root) where T : Wpf.DependencyObject
  {
    if (root is T match) yield return match;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var child in Descendants<T>(Media.VisualTreeHelper.GetChild(root, index))) yield return child;
  }
  private static T Named<T>(WallpaperImportWindow window, string name) where T : Wpf.FrameworkElement =>
    window.FindName(name) as T ?? throw new InvalidOperationException("Missing import control: " + name);
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private static void SaveBitmap(Wpf.FrameworkElement root, Wpf.Size size, string filename, double dpi)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96), (int)Math.Ceiling(size.Height * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
    bitmap.Render(root); var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var file = File.Create(Path.Combine(Path.GetTempPath(), filename)); encoder.Save(file);
  }
  private static void Pump(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
  private static T Pump<T>(Task<T> task) { Pump((Task)task); return task.GetAwaiter().GetResult(); }
  private static void PumpUntil(Func<bool> condition)
  {
    var timeout = Stopwatch.StartNew();
    while (!condition()) { if (timeout.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("A9 import fixture timed out."); Drain(); Thread.Sleep(2); }
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame);
  }
}
