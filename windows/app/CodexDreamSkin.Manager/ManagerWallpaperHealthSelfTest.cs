using System.Security.Cryptography;
using System.Windows.Threading;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class ManagerWallpaperHealthSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var temp = Path.GetFullPath(Path.GetTempPath());
    var root = Path.Combine(temp, "health-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root);
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
      Exercise(runtime, root);
      Task.Run(() => CheckStreamingProbe(root)).GetAwaiter().GetResult();
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      Require(Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(temp) &&
        Path.GetFileName(root).StartsWith("health-", StringComparison.Ordinal), "Unexpected health fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(entry);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void Exercise(RuntimeProvisioner runtime, string root)
  {
    var cache = Path.Combine(root, "cache");
    var renders = Directory.CreateDirectory(Path.Combine(cache, "scene-renders")).FullName;
    var library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
    var dest = Directory.CreateDirectory(Path.Combine(root, "backup")).FullName;
    var workshop = WorkshopDownloadCatalog.ContentRoot(root);
    var settings = new AppSettings { LibraryPath = library, LibrarySchemaVersion = 1 };
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    var (image, imageHash) = Image(renders, Color.Coral);
    var (dark, darkHash) = Image(renders, Color.Black);
    var (video, videoHash) = Movie(renders);
    var badHash = new string('a', 64);
    var bad = Path.Combine(renders, badHash + ".png");
    File.Copy(image, bad);
    var escaped = Path.Combine(root, imageHash + ".png");
    File.Copy(image, escaped);
    for (int i = 0; i < 505; i++) File.Copy(image, Path.Combine(library, $"local{i:D3}.png"));
    var excluded = Path.Combine(library, "not-listed.png");
    File.Copy(image, excluded); settings.ExcludedWallpaperKeys.Add(excluded);
    settings.LocalWallpaperPaths.AddRange([Path.Combine(library, "local001.png"), Path.Combine(root, "lost.png")]);
    settings.LibraryGroups.Add(new() { Name = "Private group", Id = "private", WallpaperKeys =
      [Path.Combine(root, "dangling.jpg"), Path.Combine(workshop, "914321", "scene.pkg")] });
    settings.FavoriteWallpaperKeys.Add(Path.Combine(workshop, "914321", "scene.pkg"));
    var broken = Path.Combine(library, "damaged.jpg");
    File.WriteAllBytes(broken, [0x00, 0x01]);
    File.Copy(dark, Path.Combine(library, "black.png"));

    WallpaperEngineReference Add(string id, string file, string name)
    {
      var item = new WallpaperEngineReference { WorkshopRoot = workshop, WorkshopId = id,
        RelativePath = file, Name = name, RenderedImagePath = image, RenderedImageSha256 = imageHash, RenderedWidth = 64, RenderedHeight = 40 };
      settings.WallpaperEngineImports.Add(item);
      return item;
    }
    var lost = Add("914321", "scene.pkg", "Private:wallpaper?");
    lost.RenderedVideoPath = video; lost.RenderedVideoSha256 = videoHash;
    var web = Add("914322", "project.json", "still only"); web.ProjectType = WorkshopProjectType.Web;
    web.RenderedImagePath = dark; web.RenderedImageSha256 = darkHash;
    var corrupt = Add("914323", "scene.pkg", "movie only");
    corrupt.RenderedImagePath = bad; corrupt.RenderedImageSha256 = badHash;
    corrupt.RenderedVideoPath = video; corrupt.RenderedVideoSha256 = videoHash;
    Add("914324", "scene.pkg", "escaped").RenderedImagePath = escaped;
    var current = Add("914325", "source.mp4", "original");
    var project = Directory.CreateDirectory(Path.Combine(workshop, current.WorkshopId)).FullName;
    var original = Path.Combine(project, "source.mp4");
    File.Copy(video, original);
    var sources = Directory.CreateDirectory(Path.Combine(cache, "source-videos")).FullName;
    var preserved = Path.Combine(sources, videoHash + ".mp4");
    File.Copy(video, preserved);
    current.RenderedVideoPath = preserved; current.RenderedVideoSha256 = videoHash;
    var legacy = Add("914326", "scene.pkg", "manifest only");
    legacy.RenderedImagePath = legacy.RenderedImageSha256 = null;
    var legacySource = Path.Combine(workshop, legacy.WorkshopId, legacy.RelativePath);
    File.WriteAllBytes(Path.Combine(renders, WallpaperSceneRenderer.SourceKey(legacySource) + ".json"),
      System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
      {
        Schema = 1, SourcePath = legacySource, PackageSha256 = badHash, ProjectSha256 = badHash,
        Width = 64, Height = 40, ImageSha256 = imageHash
      }));
    var pendingScene = Add("914327", "scene.pkg", "new scene");
    pendingScene.RenderedImagePath = pendingScene.RenderedImageSha256 = null;
    var pendingFolder = Directory.CreateDirectory(Path.Combine(workshop, pendingScene.WorkshopId)).FullName;
    using (var archive = new BinaryWriter(File.Create(Path.Combine(pendingFolder, "scene.pkg"))))
    {
      var scene = "{\"general\":{\"orthogonalprojection\":{\"width\":1920,\"height\":1080}}}"u8;
      archive.Write(8); archive.Write("PKGV0001"u8); archive.Write(1); archive.Write(10); archive.Write("scene.json"u8);
      archive.Write(0); archive.Write(scene.Length); archive.Write(scene);
    }
    store.Save(settings);
    var before = Digest(store.SettingsPath);
    var host = new ManagerA14PlaylistSelfTest.FixtureHost();
    DreamSkinService Service() => new(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected script."),
      host, cache, () => false, engineRunningProbe: () => throw new InvalidOperationException("Unexpected live engine lookup."),
      steamLibraries: () => [root]);
    using var model = new ManagerViewModel(Service(), store, enableStartupIntegration: false);
    var view = model.Health;
    var panel = new WallpaperHealthPanel { DataContext = model };
    panel.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
      { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    var check = view.CheckAsync();
    Require(view.Busy && model.IsCacheBusy && !model.CanReserveUpdate && !model.CanManageCache && !model.CanEditLibrary,
      "Health scan did not reserve the maintenance lease.");
    Pump(check);
    var report = view.Report ?? throw new InvalidOperationException("No health report.");
    Require(report.Rows.Count == 516 && report.Rows.Count(row => row.Name.StartsWith("local", StringComparison.Ordinal)) == 505 &&
      report.Rows.All(row => row.Name != "not-listed"), "Full inventory, exclusions or deduplication failed.");
    Require(view.Filter == WallpaperHealthFilter.Problems && view.Rows.All(row => row.Problem) && view.CanBackup &&
      view.Rows.Any(row => row.Name == "damaged" && row.Source.Mark == WallpaperHealthMark.Invalid) &&
      view.Rows.Any(row => row.Name == "black" && row.Source.Mark == WallpaperHealthMark.Blank) &&
      view.Rows.Any(row => row.Name == "dangling" && row.Source.Mark == WallpaperHealthMark.Missing) &&
      view.Rows.Any(row => row.Name == "lost" && row.Source.Mark == WallpaperHealthMark.Missing),
      "Problem filters lost a damaged, black, detached or unavailable source.");
    var pair = report.Rows.Single(row => row.Name == lost.Name);
    Require(report.Rows.Single(row => row.Name == legacy.Name) is { Remaining: true, Still.File: not null } &&
      report.Rows.Single(row => row.Name == pendingScene.Name) is
        { Source.Detail: "1920×1080", Still.Mark: WallpaperHealthMark.Pending, Motion.Mark: WallpaperHealthMark.Pending },
      "A checked legacy manifest or a scene waiting for generation was omitted.");
    Require(pair.Source.Mark == WallpaperHealthMark.Missing && pair.Files.Count() == 2 && pair.GroupCount == 2 &&
      pair.Still.Detail == "64×40" && pair.Motion.Detail == "320×180" && pair.Remaining, "Missing-source pair was not recoverable.");
    Require(report.Rows.Single(row => row.Name == web.Name).Still.Mark == WallpaperHealthMark.Blank &&
      report.Rows.Single(row => row.Name == corrupt.Name) is { Still.Mark: WallpaperHealthMark.Invalid, Motion.File: not null } &&
      !report.Rows.Single(row => row.Name == "escaped").Exportable &&
      report.Rows.Single(row => row.Name == current.Name) is { Source.Mark: WallpaperHealthMark.Ready, Motion.File: not null, Remaining: false },
      "Bad hash, suspicious cover, unowned cache or workshop video classification failed.");

    view.Filter = WallpaperHealthFilter.All;
    var size = new Wpf.Size(410, 720);
    panel.Measure(size); panel.Arrange(new Wpf.Rect(size)); panel.UpdateLayout(); Pump(Task.CompletedTask);
    Require(panel.Results.Items.Count == report.Rows.Count && panel.Results.ActualHeight is > 0 and <= 244 &&
      panel.Results.ItemContainerGenerator.ContainerFromIndex(0) != null &&
      panel.Results.ItemContainerGenerator.ContainerFromIndex(490) == null, "The long list was not bounded and virtualized.");
    view.Filter = WallpaperHealthFilter.Remaining; view.Query = "Private group";
    Require(view.Rows.Count == 1 && view.Selected == pair && view.CanExport && report.Remaining == 4, "Group and orphan filters failed.");
    string? Pick()
    {
      Require(!model.CanReserveUpdate && !model.CanManageCache, "Export picker allowed an update or concurrent cleanup.");
      return dest;
    }
    Pump(view.ExportAsync(WallpaperHealthExport.Selected, Pick));
    var first = Directory.GetFiles(dest);
    Require(first.Length == 2 && first.Select(Digest).ToHashSet().SetEquals([imageHash, videoHash]), "Exported files differ from verified bytes.");
    var sentinel = first.Single(path => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    File.WriteAllText(sentinel, "preserve");
    Pump(view.ExportAsync(WallpaperHealthExport.Remaining, Pick));
    Require(File.ReadAllText(sentinel) == "preserve" && Directory.GetFiles(dest).Length == 7 &&
      Directory.GetFiles(dest).Select(Digest).Contains(darkHash), "Batch missed an independent artifact or overwrote a file.");
    Pump(view.ExportAsync(WallpaperHealthExport.Report, Pick));
    var text = File.ReadAllText(Directory.GetFiles(dest, "*.txt").Single());
    Require(text.Contains("320×180") && !text.Contains("Private") && !text.Contains(root) && !text.Contains(lost.WorkshopId) &&
      !text.Contains(imageHash) && !text.Contains("local001"), "Report leaked private metadata.");
    foreach (var forbidden in new[] { cache, renders, project })
    {
      var files = Directory.GetFiles(forbidden);
      Pump(view.ExportAsync(WallpaperHealthExport.Selected, () => forbidden));
      Require(view.Status.Contains("未完成") && files.SequenceEqual(Directory.GetFiles(forbidden)), "Unsafe destination accepted.");
    }
    Require(before == Digest(store.SettingsPath) && host.Played.Count == 0 && imageHash == Digest(image) && videoHash == Digest(video) &&
      videoHash == Digest(original), "The scan modified settings, media, or the active wallpaper.");

    // Replace a checked artifact with same-length bytes after the scan. The
    // independent video must still export and no partial PNG may survive.
    var changed = File.ReadAllBytes(image); changed[^1] ^= 1; File.WriteAllBytes(image, changed);
    var stale = Directory.CreateDirectory(Path.Combine(root, "stale")).FullName;
    Pump(view.ExportAsync(WallpaperHealthExport.Selected, () => stale));
    Require(Directory.GetFiles(stale).Length == 1 && Digest(Directory.GetFiles(stale).Single()) == videoHash,
      "Stale or partial data escaped after the check.");
    using (var cancellation = new CancellationTokenSource())
    using (var destination = new WallpaperHealthStorage.Destination(stale, cache))
    {
      try
      {
        destination.Write("cancel", ".png", stream => { stream.WriteByte(1); cancellation.Cancel(); }, cancellation.Token);
        throw new InvalidOperationException("Cancelled output was published.");
      }
      catch (OperationCanceledException) { }
      Require(Directory.GetFiles(stale).Length == 1, "Cancelled operation retained a temporary file.");
    }

    using var held = new ManagerViewModel(Service(), store, enableStartupIntegration: false, loadLibrary: async (_, _, token) =>
      { await Task.Delay(Timeout.Infinite, token); return []; });
    var pending = held.Health.CheckAsync();
    held.Health.Cancel(); Pump(pending);
    Require(!held.IsCacheBusy && held.CanManageCache && held.CanReserveUpdate && !held.Health.HasReport,
      "Cancelled scan retained the maintenance lease.");
    Require(held.ReserveUpdate(), "Could not reserve an update.");
    Pump(held.Health.CheckAsync()); Require(!held.Health.Busy, "Scan bypassed an update reservation.");
    held.ReleaseUpdateReservation();
    pending = held.Health.CheckAsync();
    Pump(held.StopAutoRenderAsync());
    Require(pending.IsCompleted && !held.IsCacheBusy && !held.Health.Busy, "Shutdown abandoned an active scan.");
    panel.DataContext = null;
  }

  private static void CheckStreamingProbe(string root)
  {
    Require(WallpaperStill.BlankRgb32([8, 8, 8, 255, 0, 0, 0, 43]) &&
      !WallpaperStill.BlankRgb32([0, 0, 0, 255, 0, 9, 0, 0]), "RGB padding was treated as opacity or the black threshold changed.");
    const int width = 1280, height = 720;
    var empty = new byte[width * height * 4];
    var lit = (byte[])empty.Clone();
    Array.Fill(lit, (byte)235, lit.Length - width * 16 * 4, width * 16 * 4);
    foreach (var fade in new[] { false, true })
    {
      var file = Path.Combine(root, fade ? "fade.mp4" : "black.mp4");
      WallpaperVideoEncoder.EncodeFixture(file, width, height, Enumerable.Range(0, 30).Select(i => fade && i >= 6 ? lit : empty).ToArray());
      var before = GC.GetAllocatedBytesForCurrentThread();
      var probe = WallpaperVideoEncoder.InspectStillFrame(file, default);
      var cost = GC.GetAllocatedBytesForCurrentThread() - before;
      var full = WallpaperVideoEncoder.ReadStillFrame(file, default);
      Require(probe == (width, height, !fade) && probe.Blank == WallpaperStill.Blank(full) && cost < empty.Length,
        $"Video probe disagreed with the full frame or allocated an entire frame ({cost} bytes).");
      using var cancelled = new CancellationTokenSource();
      cancelled.Cancel();
      try { WallpaperVideoEncoder.InspectStillFrame(file, cancelled.Token); throw new InvalidOperationException("Cancelled video probe ran."); }
      catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
    }
  }

  private static (string Path, string Hash) Image(string dir, Color color)
  {
    var file = Path.Combine(dir, "fixture.png");
    using (var bitmap = new Bitmap(64, 40))
    { using var graphics = Graphics.FromImage(bitmap); graphics.Clear(color); bitmap.Save(file, System.Drawing.Imaging.ImageFormat.Png); }
    return Store(file);
  }

  private static (string Path, string Hash) Movie(string dir)
  {
    var file = Path.Combine(dir, "fixture.mp4");
    var pixels = Enumerable.Repeat((byte)160, 320 * 180 * 4).ToArray();
    Task.Run(() => WallpaperVideoEncoder.EncodeFixture(file, 320, 180, Enumerable.Repeat(pixels, 30).ToArray())).GetAwaiter().GetResult();
    return Store(file);
  }

  private static (string Path, string Hash) Store(string file)
  {
    var hash = Digest(file);
    var path = Path.Combine(Path.GetDirectoryName(file)!, hash + Path.GetExtension(file));
    File.Move(file, path); return (path, hash);
  }

  private static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

  private static void Pump(Task task)
  {
    var deadline = DateTime.UtcNow.AddSeconds(30);
    do
    {
      var frame = new DispatcherFrame();
      Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
      Dispatcher.PushFrame(frame);
      if (!task.IsCompleted) Thread.Sleep(2);
    } while (!task.IsCompleted && DateTime.UtcNow < deadline);
    Require(task.IsCompleted, "Health operation timed out.");
    task.GetAwaiter().GetResult();
  }

  private static void Require(bool condition, string error)
  { if (!condition) throw new InvalidOperationException(error); }
}
