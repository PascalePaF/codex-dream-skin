using System.Security.Cryptography;
using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class ManagerCacheReviewSelfTest
{
  private static void VerifyLongLocalPaths(string fixture)
  {
    var edge = @"D:\" + new string('a', 128) + "\\" + new string('b', 127);
    Require(LocalStoragePath.ForHandle(edge) == edge &&
      LocalStoragePath.ForHandle(edge + "0") == @"\\?\" + edge + "0", "Incorrect native path threshold.");
    foreach (var invalid in new[] { @"relative\foo", @"\\server\share", @"\\?\D:\file", @"D:\x\..\file", @"D:\file:extra" })
    {
      try { LocalStoragePath.ForHandle(invalid); throw new InvalidOperationException("Invalid storage path accepted."); }
      catch (InvalidDataException) { }
    }
    var deep = Path.Combine(fixture, "长路径测试");
    while (deep.Length < 268) deep = Path.Combine(deep, "wallpaper-0123456789");
    var root = Path.Combine(deep, "cache");
    var proxies = Directory.CreateDirectory(Path.Combine(root, "playback-proxies")).FullName;
    var scenes = Directory.CreateDirectory(Path.Combine(root, "scene-renders")).FullName;
    var bytes = "deep cache fixture"u8.ToArray();
    var digest = Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var proxy = Path.Combine(proxies, $"v1-{new string('a', 43)}-1280x720-{digest}.mp4");
    var temp = Path.Combine(scenes, $".capture-{Guid.NewGuid():N}.tmp");
    var unknown = Path.Combine(proxies, "keep-this.mp4");
    foreach (var file in new[] { proxy, temp, unknown })
    {
      File.WriteAllBytes(file, bytes);
      File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8));
    }
    var cache = new WallpaperCacheMaintenance(root);
    CacheReview Review(params string[] pinned) =>
      cache.Review(cache.Inspect(pinned, default), new(false, 7), () => [], default);
    var plan = Review();
    Require(plan.Estimate == 2L * bytes.Length && plan.Candidates.Length == 2 &&
      plan.Candidates.All(entry => entry.Path.Length > 260 && !entry.Path.StartsWith(@"\\", StringComparison.Ordinal)),
      "Cache review lost a deep local file or exposed a device path.");
    var pinned = Review(proxy);
    Require(pinned.Protected == bytes.Length && pinned.Candidates.Single().Path == temp, "Long playback pin lost.");
    Reject(() => pinned.Confirm(plan));
    using (File.OpenRead(proxy))
      Require(Review().Candidates.Single().Path == temp, "An in-use deep proxy became eligible.");
    var cleanup = cache.Delete(Review().Confirm(plan), default);
    Require(cleanup.DeletedFiles == 2 && !File.Exists(temp) && !File.Exists(proxy) && File.Exists(unknown),
      "Deep cleanup did not respect the approved files.");

    var target = Directory.CreateDirectory(Path.Combine(deep, "导出")).FullName;
    File.WriteAllText(Path.Combine(target, "样例.txt"), "keep");
    using (var destination = new WallpaperHealthStorage.Destination(target, root))
      destination.Write("样例", ".txt", output => output.Write(bytes), default);
    Require(File.ReadAllText(Path.Combine(target, "样例.txt")) == "keep" &&
      File.ReadAllBytes(Path.Combine(target, "样例 (2).txt")).SequenceEqual(bytes),
      "A long export did not preserve the existing file.");
  }

  private static void VerifyInventoryChanges()
  {
    var empty = new WallpaperCacheMaintenance.Plan(new(0, 0, 0, 0, 0, 0), [], []);
    var calls = 0;
    WallpaperCacheMaintenance.Plan Read() => (++calls) switch
    {
      1 => throw new System.ComponentModel.Win32Exception(2),
      2 => throw new DirectoryNotFoundException(),
      _ => empty,
    };
    Require(ReferenceEquals(WallpaperCacheMaintenance.ReadStableInventory(Read, default), empty) && calls == 3,
      "Missing cache entry did not cause a complete re-read.");
    calls = 0;
    try
    {
      WallpaperCacheMaintenance.ReadStableInventory(() => { calls++; throw new FileNotFoundException(); }, default);
      throw new InvalidOperationException("Unstable cache inventory was accepted.");
    }
    catch (IOException error) when (error.InnerException is FileNotFoundException)
    { Require(calls == 4, "Unexpected inventory retry budget."); }
    calls = 0;
    try
    {
      WallpaperCacheMaintenance.ReadStableInventory(() => { calls++; throw new System.ComponentModel.Win32Exception(5); }, default);
      throw new InvalidOperationException("An access error was ignored.");
    }
    catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
    { Require(calls == 1, "An access error was retried."); }
    using var cancellation = new CancellationTokenSource();
    calls = 0;
    try
    {
      WallpaperCacheMaintenance.ReadStableInventory(() =>
      { calls++; cancellation.Cancel(); throw new FileNotFoundException(); }, cancellation.Token);
      throw new InvalidOperationException("Inventory read ignored cancellation.");
    }
    catch (OperationCanceledException) { Require(calls == 1, "Cancelled inventory ran again."); }
  }

  // Share the valid package fixture with the real renderer validator.
  internal static void ReviewValidRender(string cache, string image, string project, string descriptor)
  {
    var root = Path.GetDirectoryName(cache)!;
    var work = Path.GetDirectoryName(project)!;
    var service = new WallpaperCacheMaintenance(root);
    CacheReview Inspect(bool include, string source) =>
      service.Review(service.Inspect([], default), new(include, 0), () => [source], default);
    var before = Inspect(true, work);
    Require(before.Candidates.Single().Path == image && before.Renders == new FileInfo(image).Length &&
      Inspect(false, work).Estimate == 0 && Inspect(true, root).Estimate == 0, "Unverified source or wrong opt-in scope.");
    var bytes = File.ReadAllBytes(descriptor);
    try
    {
      File.AppendAllText(descriptor, " ");
      Require(Inspect(true, work).Estimate == 0, "A stale scene package was treated as reproducible.");
      Reject(() => Inspect(true, work).Confirm(before));
    }
    finally { File.WriteAllBytes(descriptor, bytes); }
    Require(File.Exists(image) && Inspect(true, work).Confirm(before).Entries.Count == 1, "Rechecking a valid package removed it.");
  }

  internal static void Run(RuntimeProvisioner runtime)
  {
    var path = Directory.CreateTempSubdirectory("codex-cache-review-").FullName;
    var previous = SynchronizationContext.Current;
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      VerifyInventoryChanges();
      VerifyLongLocalPaths(path);
      var root = Directory.CreateDirectory(Path.Combine(path, "cache")).FullName;
      var dir = Directory.CreateDirectory(Path.Combine(root, "playback-proxies")).FullName;
      var scenes = Directory.CreateDirectory(Path.Combine(root, "scene-renders")).FullName;
      var native = Directory.CreateDirectory(Path.Combine(root, "source-videos")).FullName;
      var body = "fixture copy contents"u8.ToArray();
      var digest = SHA256.HashData(body);
      var encoded = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_');
      string Proxy(char id) => Path.Combine(dir, $"v1-{new string(id, 43)}-1280x720-{encoded}.mp4");
      var proxy = Proxy('a'); var damaged = Proxy('b');
      File.WriteAllBytes(proxy, body); File.SetLastWriteTimeUtc(proxy, DateTime.UtcNow.AddDays(-14));
      File.WriteAllBytes(damaged, "invalid copy"u8.ToArray());
      var temp = Path.Combine(scenes, ".capture-" + Guid.NewGuid().ToString("N") + ".tmp");
      var protectedTemp = Path.Combine(scenes, ".render-" + Guid.NewGuid().ToString("N") + ".tmp.png");
      File.WriteAllBytes(temp, body); File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddDays(-2));
      File.WriteAllBytes(protectedTemp, body);
      var orphan = Path.Combine(scenes, Convert.ToHexString(digest) + ".png");
      var original = Path.Combine(native, Convert.ToHexString(digest) + ".mp4");
      File.WriteAllBytes(orphan, body); File.WriteAllBytes(original, body);
      var huge = Path.Combine(native, new string('f', 64) + ".mp4");
      using (var big = File.Create(huge)) big.SetLength(128 * 1024 * 1024 + 1L);
      var store = new SettingsStore(Path.Combine(path, "settings.json"));
      var settings = new AppSettings { LibraryPath = Directory.CreateDirectory(Path.Combine(path, "library")).FullName };
      store.Save(settings);
      var cache = new WallpaperCacheMaintenance(root);
      CacheReview Review(int days, bool include = false) =>
        cache.Review(cache.Inspect([], default), new(include, days), () => [], default);
      var current = Path.Combine(root, "wallpaper-" + Guid.NewGuid().ToString("N") + ".mp4");
      var nested = Path.Combine(Directory.CreateDirectory(Path.Combine(scenes, "archive", "scene-renders")).FullName,
        Path.GetFileName(temp));
      var otherProxy = Path.Combine(dir, "not-owned.webm");
      var extra = new[] { current, nested, otherProxy };
      foreach (var file in extra) { File.WriteAllBytes(file, body); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30)); }
      var before = Review(0);
      var pinned = cache.Review(cache.Inspect([current], default), new(false, 0), () => [], default);
      var observed = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
      Require(before.Totals.TotalBytes == observed && WallpaperCacheUsage.Measure(root, default) == observed &&
        pinned.Protected == body.Length && pinned.Other == before.Other - body.Length &&
        pinned.Estimate == before.Estimate && !pinned.Candidates.Any(entry => extra.Contains(entry.Path)),
        "The monitor and maintenance page disagree on the full tree, or read-only files entered the plan.");
      using (var stop = new CancellationTokenSource())
      {
        using var files = WallpaperCacheUsage.Files(root, stop.Token).GetEnumerator();
        Require(files.MoveNext(), "Missing inventory fixture."); stop.Cancel();
        try { files.MoveNext(); throw new InvalidOperationException("Inventory ignored cancellation."); }
        catch (OperationCanceledException) { }
      }
      Require(before.Estimate == body.Length * 2 && before.Totals.ReclaimableBytes < 1024 &&
        before.Other + before.Estimate + before.Protected == before.Totals.TotalBytes &&
        Review(7).Candidates.Single().Path == proxy && Review(30).Candidates.Length == 0 &&
        Review(90).Candidates.Length == 0 && Review(0, true).Estimate == before.Estimate,
        "The file age, digest, managed roots or review totals are incorrect.");
      Reject(() => Review(7).Confirm(before));
      using (File.Open(proxy, FileMode.Open, FileAccess.Read, FileShare.Read))
      {
        var busy = Review(0);
        Require(busy.Protected >= body.Length, "An active playback lease went missing.");
        Reject(() => busy.Confirm(before));
      }
      var modified = File.GetLastWriteTimeUtc(proxy);
      File.Move(proxy, proxy + ".old");
      File.WriteAllBytes(proxy, body); File.SetLastWriteTimeUtc(proxy, modified);
      Reject(() => Review(0).Confirm(before));
      Require(File.Exists(temp) && File.Exists(proxy), "Identity rejection touched a candidate.");
      using var model = new ManagerViewModel(new DreamSkinService(runtime,
        (_, _, _) => throw new InvalidOperationException("Unexpected command"), new FixtureHost(), root, () => false), store, false);
      Pump(model.InitializeAsync());
      using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(path, "preview"));
      var view = window.RootView; window.Content = null; view.DataContext = model;
      using var visual = new OffscreenSource(view);
      model.IsSettingsPage = true;
      void Layout(string label)
      {
        var size = new Wpf.Size(1130, 880);
        for (var i = 0; i < 3; i++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
        RenderPlaylist(view, size, label);
      }
      Layout("codex-cache-start");
      Require(window.NavigateSettingsSection(2), "Cache section missing.");
      Pump(model.CleanCacheAsync());
      Require(File.Exists(temp) && File.Exists(proxy), "Cleaning without preview was allowed.");
      Pump(model.RefreshCacheAsync());
      Layout("codex-cache-confirmation");
      Require(model.HasCleanupPreview && window.CleanupConfirmation.Visibility == Wpf.Visibility.Visible &&
        window.ConfirmCleanupButton.IsEnabled && model.CleanupNotice.Contains("2 个"), "Cache confirmation is missing.");
      model.MinimumCacheAge = 7; Require(!model.HasCleanupPreview, "Changing scope retained approval.");
      Pump(model.RefreshCacheAsync()); model.DismissCachePreview(); Pump(model.CleanCacheAsync());
      Require(File.Exists(proxy), "Cancel did not revoke cleanup.");
      model.MinimumCacheAge = 0; Pump(model.RefreshCacheAsync());
      var external = File.ReadAllBytes(store.SettingsPath);
      File.AppendAllText(store.SettingsPath, " ");
      try { Pump(model.CleanCacheAsync()); Require(File.Exists(proxy) && File.Exists(temp), "Cleanup ignored concurrent settings."); }
      finally { File.WriteAllBytes(store.SettingsPath, external); }
      Pump(model.RefreshCacheAsync());
      File.SetLastWriteTimeUtc(temp, DateTime.UtcNow);
      Pump(model.CleanCacheAsync());
      Require(File.Exists(proxy) && File.Exists(temp) && !model.HasCleanupPreview, "Newer cache file deleted from stale preview.");
      Pump(model.RefreshCacheAsync()); Pump(model.CleanCacheAsync());
      Require(!File.Exists(proxy) && new[] { original, orphan, protectedTemp, damaged, huge, temp, proxy + ".old" }.Concat(extra).All(File.Exists) &&
        !model.HasCleanupPreview && !model.IsCacheBusy && model.CacheResult.Contains("已清理 1 个"), "Confirmed cleanup changed unrelated data.");
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-cache-review.log"),
        "PASS long local paths and export, stable re-enumeration, preview, cancellation, age, protected/unknown items, size, hash, lease, replacement, settings change, selective cleanup and offscreen confirmation");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(path);
      foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(entry);
      Directory.Delete(path, recursive: true);
    }
  }

  private static void Reject(Action action)
  {
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException("Stale cache confirmation was accepted.");
  }
  private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
}
