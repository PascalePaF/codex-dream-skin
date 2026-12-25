using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Only private files and injected readers. No windows, network, autostart or client.
internal static class ManagerModuleSelfTest
{
  internal static async Task RunAsync(string root)
  {
    Directory.CreateDirectory(root);
    CheckSettings(root);
    CheckStatusbar();
    await CheckLibraryAsync(root);
    await CheckApplicationAsync(root);
  }

  private static void CheckSettings(string root)
  {
    var path = Path.Combine(root, "settings.json");
    var store = new SettingsStore(path);
    var startup = new List<bool>();
    var session = new ManagerSettingsSession(store, startup.Add);
    session.Save(settings =>
    {
      settings.LibraryPath = root;
      settings.CodexStatusbar.AtTop = true;
      settings.ExtensionData = new() { ["future"] = JsonSerializer.SerializeToElement(42) };
      WallpaperLibraryState.CreateGroup(settings, "original");
    });
    var prior = session.Current;
    var scan = session.Snapshot();
    scan.LibraryGroups.Clear();
    scan.CodexStatusbar.AtTop = false;
    Require(prior.LibraryGroups.Single().Name == "original" && prior.CodexStatusbar.AtTop,
      "A scan mutated the live settings.");

    var concurrent = new SettingsStore(path);
    var changed = concurrent.Load();
    changed.IsLightTheme = true;
    concurrent.Save(changed);
    var bytes = File.ReadAllBytes(path);
    try { session.SetStartup(true); throw new InvalidOperationException("A stale settings write succeeded."); }
    catch (IOException) { }
    Require(startup.SequenceEqual([true, false]) && ReferenceEquals(session.Current, prior) &&
      !prior.StartWithWindows && File.ReadAllBytes(path).SequenceEqual(bytes), "The startup transaction did not roll back.");
    session.Reload();
    session.SetStartup(true);
    var saved = new SettingsStore(path).Load();
    Require(startup.SequenceEqual([true, false, true]) && saved.StartWithWindows && saved.IsLightTheme &&
      saved.CodexStatusbar.AtTop && saved.ExtensionData?["future"].GetInt32() == 42,
      "Saving a preference lost an unrelated, legacy or unknown setting.");
  }

  private static void CheckStatusbar()
  {
    var displays = new List<StatusbarDisplay>();
    var surfaces = new List<Surface>();
    var prices = new List<Prices>();
    using var session = new StatusbarSession(
      publish => { surfaces.Add(new(publish)); return surfaces[^1]; },
      publish => { prices.Add(new(publish)); return prices[^1]; }, displays.Add);
    var enabled = new CodexStatusbarPreferences { Enabled = true };
    session.Update(new());
    Require(surfaces.Count == 0 && prices.Count == 0, "Disabled statusbar allocated live resources.");
    session.Update(enabled);
    session.Update(enabled with { TransparentBackground = true });
    session.RefreshPrices();
    Require(surfaces.Count == 1 && surfaces[0].Updates == 2 && prices.Single().Requests.SequenceEqual([false, true]) &&
      displays.Count == 2 && displays[^1].CanRefresh, "A style edit restarted readers or duplicate events refreshed bindings.");
    session.Update(new());
    Require(displays[^1] == StatusbarDisplay.Off && prices[0].Disposed == 1 && surfaces[0].Disposed == 1,
      "Disabling the statusbar failed to clear the last reading and both owners.");
    session.Update(enabled);
    var count = displays.Count;
    surfaces[0].Report("stale");
    prices[0].Publish();
    Require(displays.Count == count && surfaces[1].PriceUpdates == 1, "An old session updated its replacement.");
    session.Dispose(); session.Dispose();
    surfaces[1].Report("late");
    prices[1].Publish();
    session.Update(enabled);
    Require(displays.Count == count && prices.Count == 2 && prices.All(p => p.Disposed == 1) &&
      surfaces.All(s => s.Disposed == 1), "Shutdown leaked, restarted or double-disposed statusbar resources.");
  }

  private sealed class Surface(Action<string, string, StatusbarPreviewReading> publish) : IStatusbarSurface
  {
    internal int Updates, PriceUpdates, Disposed;
    internal void Report(string label) => publish(label, "summary", StatusbarPreviewReading.Example);
    public void Update(CodexStatusbarPreferences options) { Updates++; Report("ready"); }
    public void SetPrices(StatusbarPriceCatalog catalog, string? source) => PriceUpdates++;
    public void Dispose() => Disposed++;
  }

  private sealed class Prices(Action publish) : IStatusbarPrices
  {
    internal readonly List<bool> Requests = new();
    internal int Disposed;
    internal void Publish() => publish();
    public StatusbarPriceCatalog Catalog => StatusbarPriceCatalog.Bundled;
    public string DetailSource => "fixture";
    public string Label => "checked";
    public bool Busy => false;
    public Task RefreshAsync(bool force = false) { Requests.Add(force); Publish(); return Task.CompletedTask; }
    public void Dispose() => Disposed++;
  }

  private static async Task CheckLibraryAsync(string root)
  {
    var settings = new AppSettings { LibraryPath = root };
    var group = WallpaperLibraryState.CreateGroup(settings, "other");
    var item = new WallpaperItem(Path.Combine(root, "active.png"), "active", ".png", WallpaperKind.Image, 1, DateTime.Today);
    var scope = new LibraryScope("hidden", group.Id, LibraryKindFilter.Video, LibraryOriginFilter.Local, LibrarySortOrder.Name, true);
    var stalled = new TaskCompletionSource<IReadOnlyList<WallpaperItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var scans = 0;
    using var browser = new WallpaperLibraryBrowser((_, query, _) =>
    {
      scans++;
      return query == "hidden" ? stalled.Task : Task.FromResult<IReadOnlyList<WallpaperItem>>([item]);
    }, () => throw new InvalidOperationException("Unrelated workshop scan."), root, default);
    var old = browser.BeginRead();
    var delayed = browser.ReadAsync(ManagerSettingsSession.Copy(settings), scope, null, old);
    var latest = browser.BeginRead();
    var listing = await browser.ReadAsync(ManagerSettingsSession.Copy(settings), scope, item, latest);
    stalled.SetResult([item]);
    try { await delayed; throw new InvalidOperationException("A superseded read returned a stale listing."); }
    catch (OperationCanceledException) when (old.IsCancellationRequested) { }
    Require(scans == 2 && listing.Entries.Single().Item == item &&
      listing.Scope == scope with { Search = "", Kind = LibraryKindFilter.All, Group = WallpaperLibraryState.AllGroupId, FavoritesOnly = false } &&
      !listing.Scope.CompleteGroup && !latest.IsCancellationRequested,
      "Locating playback changed an unrelated constraint or allowed a cancelled listing to win.");
    browser.Dispose();
    Require(latest.IsCancellationRequested, "Shutdown left a library request alive.");
  }

  private static async Task CheckApplicationAsync(string root)
  {
    using var pixels = new MemoryStream();
    using (var bitmap = new Bitmap(16, 9)) bitmap.Save(pixels, System.Drawing.Imaging.ImageFormat.Png);
    var bytes = pixels.ToArray();
    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    var image = Path.Combine(root, hash + ".png");
    File.WriteAllBytes(image, bytes);
    var item = new WallpaperItem(Path.Combine(root, "scene.pkg"), "scene", ".pkg", WallpaperKind.Scene, 1, DateTime.Today,
      WallpaperSource.WallpaperEngine, new WallpaperEngineReference { RenderedImagePath = image, RenderedImageSha256 = hash,
        RenderedWidth = 16, RenderedHeight = 9 });
    var calls = new List<bool>();
    var progress = new List<double>();
    IProgress<WallpaperApplyProgress>? late = null;
    var suspended = false;
    var app = new WallpaperApplication((_, _, _, observer, cover) =>
    {
      calls.Add(cover);
      if (!cover)
      {
        late = observer;
        observer.Report(new(60, "decoder"));
        throw new WallpaperVideoException("fixture");
      }
      late!.Report(new(97, "late"));
      observer.Report(new(4, "cover"));
      observer.Report(new(100, "pending"));
      return Task.CompletedTask;
    }, () => suspended);
    var options = WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Auto };
    var outcome = await app.RunAsync(item, options, ApplySource.Playlist, default, step => progress.Add(step.Value));
    late!.Report(new(99, "stale"));
    Require(outcome is { Result: ApplyResult.Succeeded, UsedCover: true } && calls.SequenceEqual([false, true]) &&
      progress.SequenceEqual([60d, 60d, 99d]), "Decoder fallback, progress isolation or success boundary changed.");
    suspended = true;
    var rejected = await app.RunAsync(item, options, ApplySource.Playlist, default, _ => { });
    var cancelled = await app.RunAsync(item, options, ApplySource.Manual, new CancellationToken(true), _ => { });
    Require(calls.Count == 3 && rejected.Result == ApplyResult.VideoFailed && cancelled.Result == ApplyResult.Cancelled,
      "Suspension started a cover or cancellation submitted a new apply.");
    var pending = new WallpaperApplication((_, _, _, _, _) => throw new WallpaperConnectionPendingException("fixture"), () => false);
    Require((await pending.RunAsync(item, options, ApplySource.Schedule, default, _ => { })).Result == ApplyResult.WindowPending &&
      (await pending.RunAsync(item, options, ApplySource.Manual, default, _ => { })).Result == ApplyResult.Failed,
      "An automatic wait and a manual connection failure became indistinguishable.");
  }

  private static void Require(bool valid, string message)
  { if (!valid) throw new InvalidOperationException("Manager modules: " + message); }
}
