using System.Drawing.Imaging;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Exercises manager behavior against private fixtures and a fake service runner.
// This never displays a window, starts Codex, or changes the user's shortcuts.
internal static class ManagerA2SelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
    var fixture = Path.Combine(temporaryRoot, "codex-a2-self-test-" + Guid.NewGuid().ToString("N"));
    var logPath = Path.Combine(temporaryRoot, "codex-a2-self-test.log");
    Directory.CreateDirectory(fixture);
    File.WriteAllText(logPath, "A2 manager self-test\r\n");
    try
    {
      Check("responsive grid and splitter geometry", Geometry);
      Check("latest wallpaper request queue", () => WithoutSynchronizationContext(() =>
        QueueAsync().GetAwaiter().GetResult()));
      Check("complete image thumbnails and unlocked sources", () => Thumbnails(fixture));
      // WPF layout, saved pane proportions and hidden rendering are exercised
      // together with the UI transactions in ManagerA5UiSelfTest.
      Check("legacy shortcut restoration, rollback and user edits", () => Shortcuts(fixture));
      Check("ordinary-client native wallpaper, opacity preferences and recovery", () => WithoutSynchronizationContext(() =>
        ServiceAsync(runtime, fixture).GetAwaiter().GetResult()));
      Check("late native video failure restores previous wallpaper metadata", () => WithoutSynchronizationContext(() =>
        NativeMetadataFallbackAsync(runtime, fixture, 2).GetAwaiter().GetResult()));
      Check("late native video failure after another replacement restores the immediate predecessor", () => WithoutSynchronizationContext(() =>
        NativeMetadataFallbackAsync(runtime, fixture, 3).GetAwaiter().GetResult()));
    }
    finally
    {
      var fullFixture = Path.GetFullPath(fixture);
      var prefix = temporaryRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!fullFixture.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(fullFixture).StartsWith("codex-a2-self-test-", StringComparison.Ordinal) ||
          (File.GetAttributes(fullFixture) & FileAttributes.ReparsePoint) != 0)
      {
        throw new IOException("Refusing to clean an unexpected self-test path.");
      }
      Directory.Delete(fullFixture, recursive: true);
    }

    void Check(string name, Action action)
    {
      try
      {
        action();
        File.AppendAllText(logPath, "PASS " + name + "\r\n");
      }
      catch (Exception exception)
      {
        File.AppendAllText(logPath, "FAIL " + name + "\r\n" + exception + "\r\n");
        throw;
      }
    }
  }

  private static void Geometry()
  {
    foreach (var scale in new[] { 0.75, 1, 1.25, 1.5, 2, 3 })
    {
      var minimum = (int)Math.Round(210 * scale);
      var gap = (int)Math.Round(14 * scale);
      foreach (var width in new[] { 1, 100, 209, 210, 431, 640, 901, 1920, 3840 })
      {
        var grid = ManagerLayout.CalculateGrid(width, minimum, gap);
        Require(grid.Columns >= 1 && grid.CardWidth >= 1, "Grid has empty or negative cells.");
        var row = Enumerable.Range(0, grid.Columns).Sum(grid.WidthAt) + gap * (grid.Columns - 1);
        Require(row == width, "Grid row does not exactly fill the available width.");
        Require(Enumerable.Range(0, grid.Columns).All(index => grid.WidthAt(index) <= width),
          "A card overflows a narrow column.");
        if (grid.Columns > 1)
          Require(grid.CardWidth >= minimum, "Grid squeezed a card below its minimum instead of reducing columns.");
      }
    }

    foreach (var width in new[] { 8, 100, 500, 1060, 1920, 3840 })
    {
      foreach (var fraction in new[] { 0.18, 0.75, double.NaN, double.PositiveInfinity, -2, 2 })
      {
        var split = ManagerLayout.CalculateSplit(width, 8, 180, 553, fraction, 0.18);
        var available = Math.Max(0, width - 8);
        Require(split.FirstMinimum + split.SecondMinimum <= available, "Splitter minima exceed the pane.");
        Require(split.Distance >= split.FirstMinimum && split.Distance <= available - split.SecondMinimum,
          "Splitter distance is outside its legal range.");
        if (!double.IsFinite(fraction) || fraction <= 0 || fraction >= 1)
          Require(split == ManagerLayout.CalculateSplit(width, 8, 180, 553, 0.18, 0.18),
            "Invalid saved splitter proportion did not use the default.");
      }
    }
  }

  private static async Task QueueAsync()
  {
    var applied = new List<string>();
    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var active = 0;
    var maximumActive = 0;
    var queue = new LatestRequestQueue<string>(() => true, async item =>
    {
      active++;
      maximumActive = Math.Max(maximumActive, active);
      applied.Add(item);
      if (item == "first")
      {
        firstStarted.SetResult();
        await releaseFirst.Task;
      }
      active--;
    });
    var drain = queue.EnqueueAsync("first");
    await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await queue.EnqueueAsync("middle");
    await queue.EnqueueAsync("last");
    releaseFirst.SetResult();
    await drain.WaitAsync(TimeSpan.FromSeconds(5));
    Require(applied.SequenceEqual(new[] { "first", "last" }) && maximumActive == 1,
      "Rapid clicks were lost, applied out of order, or executed concurrently.");

    var canRun = false;
    applied.Clear();
    var waiting = new LatestRequestQueue<string>(() => canRun, item =>
    {
      applied.Add(item);
      return Task.CompletedTask;
    });
    await waiting.EnqueueAsync("older");
    await waiting.EnqueueAsync("latest");
    Require(applied.Count == 0, "A request ran while another manager operation was busy.");
    canRun = true;
    await waiting.ResumeAsync();
    Require(applied.SequenceEqual(new[] { "latest" }), "The last request was not resumed after busy state.");
    canRun = false;
    await waiting.EnqueueAsync("cancelled");
    waiting.Clear();
    canRun = true;
    await waiting.ResumeAsync();
    Require(applied.Count == 1, "A cleared request was executed.");
  }

  private static void Thumbnails(string fixture)
  {
    foreach (var dimensions in new[] { new Size(640, 320), new Size(320, 640), new Size(400, 400) })
    {
      foreach (var format in new[] { ImageFormat.Png, ImageFormat.Gif })
      {
        var path = Path.Combine(fixture, $"image-{dimensions.Width}-{dimensions.Height}.{(format.Guid == ImageFormat.Png.Guid ? "png" : "gif")}");
        using (var source = new Bitmap(dimensions.Width, dimensions.Height))
        {
          using var graphics = Graphics.FromImage(source);
          graphics.Clear(Color.White);
          graphics.FillRectangle(Brushes.Red, 0, 0, source.Width / 8, source.Height);
          graphics.FillRectangle(Brushes.Blue, source.Width * 7 / 8, 0, source.Width / 8, source.Height);
          graphics.FillRectangle(Brushes.Lime, 0, 0, source.Width, source.Height / 8);
          graphics.FillRectangle(Brushes.Yellow, 0, source.Height * 7 / 8, source.Width, source.Height / 8);
          source.Save(path, format);
        }
        using var thumbnail = ShellThumbnail.Get(path, 120, 90)
          ?? throw new InvalidOperationException("A supported image did not produce a thumbnail.");
        using var bitmap = new Bitmap(thumbnail);
        Require(bitmap.Width <= 120 && bitmap.Height <= 90, "Thumbnail exceeded its requested bounds.");
        Require(Math.Abs(bitmap.Width / (double)bitmap.Height - dimensions.Width / (double)dimensions.Height) < 0.025,
          "Thumbnail changed the original aspect ratio.");
        var left = bitmap.GetPixel(2, bitmap.Height / 2);
        var right = bitmap.GetPixel(bitmap.Width - 3, bitmap.Height / 2);
        var top = bitmap.GetPixel(bitmap.Width / 2, 2);
        var bottom = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height - 3);
        Require(left.R > 180 && left.G < 70 && left.B < 70 && right.B > 180 && right.R < 70 &&
          top.G > 180 && top.R < 70 && bottom.R > 180 && bottom.G > 180 && bottom.B < 70,
          "Thumbnail cropped an image edge.");
        var renamed = path + ".renamed";
        File.Move(path, renamed);
        using (new FileStream(renamed, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.Move(renamed, path);
      }
    }
  }

  private static void Shortcuts(string fixture)
  {
    var routingRoot = Path.Combine(fixture, "routing");
    var roots = new[] { "Desktop", "Programs", "Taskbar" }.Select(name => Path.Combine(routingRoot, name)).ToArray();
    foreach (var root in roots) Directory.CreateDirectory(root);
    var storePath = Path.Combine(routingRoot, "state", "launcher-shortcuts.json");
    Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
    var originalPath = Path.Combine(roots[0], "Existing Codex.lnk");
    var pinnedPath = Path.Combine(roots[2], "Pinned Codex.lnk");
    var unrelatedPath = Path.Combine(roots[0], "Notes.lnk");
    // The migration treats link bytes as opaque backups, never executing or
    // parsing them. Synthetic bytes exercise that exact restore contract.
    byte[] original = { 1, 2, 3 };
    byte[] routed = { 4, 5, 6 };
    byte[] unrelated = { 7, 8, 9 };
    File.WriteAllBytes(originalPath, routed);
    File.WriteAllBytes(pinnedPath, routed);
    File.WriteAllBytes(unrelatedPath, unrelated);
    var userEditedPath = Path.Combine(roots[0], "Edited Codex.lnk");
    var deletedPath = Path.Combine(roots[1], "Deleted Codex.lnk");
    File.WriteAllBytes(userEditedPath, unrelated);
    var previous = new LegacyLauncherMigration.ShortcutManifest
    {
      Enabled = true,
      Entries = new[] { originalPath, pinnedPath, userEditedPath, deletedPath }.Select(path =>
        new LegacyLauncherMigration.ShortcutBackup { Path = path, Original = original, Routed = routed }).ToList(),
    };
    File.WriteAllText(storePath, JsonSerializer.Serialize(previous));

    // A locked destination forces a real mid-restore failure. Earlier restored
    // shortcuts must be rolled back, leaving every route and the manifest intact.
    using (new FileStream(pinnedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
      var failed = false;
      try { LegacyLauncherMigration.Restore(storePath, roots); }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      {
        failed = true;
      }
      Require(failed, "Disabling ignored a locked shortcut.");
    }
    Require(ReadManifest(storePath).Enabled && File.ReadAllBytes(originalPath).SequenceEqual(routed) &&
      File.ReadAllBytes(pinnedPath).SequenceEqual(routed),
      "A failed disable left partially restored shortcuts.");

    LegacyLauncherMigration.Restore(storePath, roots);
    Require(!ReadManifest(storePath).Enabled && File.ReadAllBytes(originalPath).SequenceEqual(original) &&
      File.ReadAllBytes(pinnedPath).SequenceEqual(original), "Original shortcut bytes were not restored.");
    Require(File.ReadAllBytes(userEditedPath).SequenceEqual(unrelated) &&
      File.ReadAllBytes(unrelatedPath).SequenceEqual(unrelated), "A user-edited or unrelated shortcut was overwritten.");
    Require(!File.Exists(deletedPath), "A deleted shortcut was recreated.");
    var restoredManifest = File.ReadAllBytes(storePath);
    LegacyLauncherMigration.Restore(storePath, roots);
    Require(File.ReadAllBytes(storePath).SequenceEqual(restoredManifest), "Repeated migration changed the backup.");
    var absentStore = Path.Combine(routingRoot, "absent.json");
    LegacyLauncherMigration.Restore(absentStore, roots);
    Require(!File.Exists(absentStore), "A new install created an unnecessary launcher manifest.");

    var outside = Path.Combine(routingRoot, "outside.lnk");
    File.WriteAllBytes(outside, original);
    File.WriteAllText(storePath, JsonSerializer.Serialize(new LegacyLauncherMigration.ShortcutManifest
    {
      Enabled = true,
      Entries = new() { new() { Path = outside, Original = unrelated, Routed = original } },
    }));
    Throws<IOException>(() => LegacyLauncherMigration.Restore(storePath, roots));
    Require(File.ReadAllBytes(outside).SequenceEqual(original), "An out-of-scope manifest path was modified.");
  }

  private static async Task ServiceAsync(RuntimeProvisioner runtime, string fixture)
  {
    var calls = new List<(string Script, string[] Arguments)>();
    var allCalls = new List<(string Script, string[] Arguments)>();
    var image = Path.Combine(fixture, "image-640-320.png");
    var otherImage = Path.Combine(fixture, "image-320-640.png");
    var video = Path.Combine(fixture, "native-fixture.mp4");
    File.WriteAllText(video, "Only a service routing fixture; no real media player reads this file.");
    var nativeRoot = Path.Combine(fixture, "native-service-cache");
    var officialPath = Path.Combine(fixture, "registered-package", "app", "ChatGPT.exe");
    var executableList = new[] { officialPath, officialPath.ToUpperInvariant() };
    var running = true;
    var failSave = false;
    var responseName = "Original native wallpaper";
    var responseId = "native-original";
    var responsePath = image;
    var responseType = "image";
    var host = new FakeWallpaperHost();

    Task<ProcessResult> Execute(string script, IReadOnlyList<string> arguments, CancellationToken cancellation)
    {
      cancellation.ThrowIfCancellationRequested();
      var call = (script, arguments.ToArray());
      calls.Add(call);
      allCalls.Add(call);
      Require(script == runtime.ManagerCommandScript, "The native service attempted to execute a client startup or restore script.");
      var index = arguments.ToList().IndexOf("-Action");
      var action = index >= 0 && index + 1 < arguments.Count ? arguments[index + 1] : string.Empty;
      return action switch
      {
        "NativeClientInfo" => Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(new
        {
          codexRunning = running, executables = executableList,
        }), string.Empty)),
        "SetWallpaper" or "UseTheme" or "UseWallpaperEngine" => Task.FromResult(failSave
          ? new ProcessResult(1, string.Empty, "fixture save failure")
          : new ProcessResult(0, JsonSerializer.Serialize(new
          {
            themeId = responseId, name = responseName, mediaPath = responsePath, mediaType = responseType,
          }), string.Empty)),
        "Pause" => Task.FromResult(new ProcessResult(0, "{}", string.Empty)),
        _ => throw new InvalidOperationException($"Unexpected command in native wallpaper service: {action}"),
      };
    }

    using var service = new DreamSkinService(runtime, Execute, host, nativeRoot);
    Require(host.RevealPercent == 25 && service.GetStatus().RevealPercent == 25 && !Directory.Exists(nativeRoot),
      "A new native service did not start at 25%, or wrote preferences before a user change.");

    await service.ApplyWallpaperAsync(image);
    Require(calls.Count == 3 && calls[0].Arguments.Contains("NativeClientInfo") &&
      calls[1].Arguments.Contains("SetWallpaper") && calls[2].Arguments.Contains("Pause"),
      "An ordinary client did not use the native wallpaper path.");
    Require(host.ApplyAttempts == 1 && host.SuccessfulApplications == 1 && host.IsActive &&
      host.MediaPath == image && host.Kind == WallpaperKind.Image &&
      host.Executables.SequenceEqual(new[] { officialPath }),
      "The native host did not receive the image and deduplicated official executable allowlist.");
    var originalStatus = service.GetStatus();
    var originalGeneration = host.ActiveGeneration;
    Require(originalStatus.WatcherRunning && originalStatus.ActiveTheme == responseName && originalStatus.MediaPath == image,
      "A successful native application was not reflected in manager status.");

    calls.Clear();
    running = false;
    try
    {
      await service.ApplyWallpaperAsync(otherImage);
      throw new InvalidOperationException("A closed client must not be started or have a wallpaper saved.");
    }
    catch (WallpaperConnectionPendingException exception)
    {
      Require(exception.Message.StartsWith("壁纸未应用", StringComparison.Ordinal), "A closed client was reported as applied.");
    }
    Require(calls.Count == 1 && calls[0].Arguments.Contains("NativeClientInfo") && host.ApplyAttempts == 1,
      "Clicking wallpaper with a closed client saved or applied it.");
    Require(service.GetStatus().ActiveTheme == originalStatus.ActiveTheme, "A rejected application replaced the previous theme status.");

    calls.Clear();
    running = true;
    var invalidInput = Path.Combine(fixture, "unsupported.txt");
    File.WriteAllText(invalidInput, "not wallpaper");
    foreach (var path in new[] { invalidInput, Path.Combine(fixture, "missing.png") })
    {
      await ThrowsAsync<InvalidOperationException>(() => service.ApplyWallpaperAsync(path));
    }
    Require(calls.Count == 0 && host.ApplyAttempts == 1, "Invalid input reached the importer or native window host.");

    foreach (var invalidExecutables in new[] { Array.Empty<string>(), new[] { "relative\\ChatGPT.exe" } })
    {
      calls.Clear();
      executableList = invalidExecutables;
      await ThrowsAsync<InvalidOperationException>(() => service.ApplyWallpaperAsync(image));
      Require(calls.Count == 1 && host.ApplyAttempts == 1, "Invalid official executable information authorized a wallpaper change.");
    }
    executableList = new[] { officialPath };

    calls.Clear();
    failSave = true;
    try
    {
      await service.ApplyWallpaperAsync(image);
      throw new InvalidOperationException("A failed save must be surfaced.");
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("fixture save failure", StringComparison.Ordinal)) { }
    Require(calls.Count == 2 && calls[1].Arguments.Contains("SetWallpaper") && host.ApplyAttempts == 1,
      "A failed import reached the native wallpaper host.");
    Require(service.GetStatus().ActiveTheme == originalStatus.ActiveTheme, "A failed import replaced the previous theme status.");
    failSave = false;

    foreach (var invalidMedia in new[]
    {
      (Path: "relative.png", Type: "image"),
      (Path: Path.Combine(fixture, "gone.png"), Type: "image"),
      (Path: image, Type: "unknown"),
      (Path: image, Type: "scene"),
    })
    {
      calls.Clear();
      responsePath = invalidMedia.Path;
      responseType = invalidMedia.Type;
      await ThrowsAsync<InvalidOperationException>(() => service.ApplyWallpaperAsync(image));
      Require(calls.Count == 2 && host.ApplyAttempts == 1,
        "An invalid prepared media response reached a pause or native application.");
    }

    calls.Clear();
    responsePath = otherImage;
    responseType = "image";
    responseName = "Candidate that must fail";
    responseId = "native-failed";
    host.FailApply = true;
    await ThrowsAsync<IOException>(() => service.ApplyWallpaperAsync(otherImage));
    Require(host.ApplyAttempts == 2 && host.SuccessfulApplications == 1 && host.MediaPath == image && host.IsActive &&
      host.ActiveGeneration == originalGeneration,
      "A failed native application removed or replaced the previous live wallpaper.");
    var failedStatus = service.GetStatus();
    Require(failedStatus.ActiveTheme == originalStatus.ActiveTheme && failedStatus.MediaPath == originalStatus.MediaPath &&
      failedStatus.WatcherRunning, "A failed native application was reported as the active theme.");
    host.FailApply = false;

    calls.Clear();
    responseName = "Saved native wallpaper";
    responseId = "saved-native";
    var saved = await service.ApplySavedThemeAsync("saved-native");
    Require(saved.Name == responseName && calls.Any(call => call.Arguments.Contains("UseTheme")) &&
      host.MediaPath == otherImage && service.GetStatus().ActiveTheme == responseName,
      "A saved theme did not follow the same native application path.");

    calls.Clear();
    responseName = "Workshop native video";
    responseId = "workshop-native";
    responsePath = video;
    responseType = "video";
    await service.ApplyWallpaperEngineAsync(video);
    Require(calls.Any(call => call.Arguments.Contains("UseWallpaperEngine")) && host.MediaPath == video &&
      host.Kind == WallpaperKind.Video, "A Workshop video did not reach the native host as a video.");

    calls.Clear();
    var revealUpdates = host.RevealUpdates;
    foreach (var percent in new[] { 0, 45, 60, 100, 27 })
    {
      await service.SetRevealAsync(percent);
      Require(host.RevealPercent == percent && service.GetStatus().RevealPercent == percent,
        "Changing reveal did not update the native host and manager status.");
      using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(nativeRoot, "preferences.json")));
      Require(json.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
        json.RootElement.GetProperty("revealPercent").GetInt32() == percent, "Reveal preference was not persisted.");
    }
    Require(host.RevealUpdates == revealUpdates + 5 && calls.Count == 0,
      "Opacity changes ran a client command or failed to update the host.");
    var preferencesPath = Path.Combine(nativeRoot, "preferences.json");
    var preferences = File.ReadAllBytes(preferencesPath);
    revealUpdates = host.RevealUpdates;
    foreach (var percent in new[] { -1, 101 })
      await ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetRevealAsync(percent));
    Require(host.RevealUpdates == revealUpdates && File.ReadAllBytes(preferencesPath).SequenceEqual(preferences),
      "An out-of-range reveal value changed the host or preferences.");

    var restoredHost = new FakeWallpaperHost();
    using (var restored = new DreamSkinService(runtime, Execute, restoredHost, nativeRoot))
    {
      Require(restoredHost.RevealPercent == 27 && restored.GetStatus().RevealPercent == 27,
        "A new manager service did not restore the saved reveal preference.");
    }
    Require(restoredHost.Disposed && calls.Count == 0, "Preference loading or service disposal ran a client command.");

    host.FailReveal = true;
    await ThrowsAsync<IOException>(() => service.SetRevealAsync(31));
    host.FailReveal = false;
    Require(host.RevealPercent == 27 && File.ReadAllBytes(preferencesPath).SequenceEqual(preferences) &&
      !Directory.EnumerateFiles(nativeRoot, "*.tmp").Any(), "A failed opacity update changed preferences or leaked a staging file.");
    using (new FileStream(preferencesPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
      var failed = false;
      try { await service.SetRevealAsync(32); }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failed = true; }
      Require(failed, "A locked preference file did not reject its replacement.");
    }
    Require(host.RevealPercent == 27 && File.ReadAllBytes(preferencesPath).SequenceEqual(preferences) &&
      !Directory.EnumerateFiles(nativeRoot, "*.tmp").Any(), "A failed preference commit did not restore the previous live opacity.");

    foreach (var invalidPreference in new[]
    {
      "{\"schemaVersion\":1,\"revealPercent\":101}",
      "{\"schemaVersion\":1,\"revealPercent\":-1}",
      "{\"schemaVersion\":2,\"revealPercent\":10}",
      "{\"schemaVersion\":1,\"revealPercent\":\"invalid\"}",
      "not json",
    })
    {
      var root = Path.Combine(fixture, "invalid-native-pref-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(root);
      File.WriteAllText(Path.Combine(root, "preferences.json"), invalidPreference);
      var invalidHost = new FakeWallpaperHost();
      using var invalid = new DreamSkinService(runtime, Execute, invalidHost, root);
      Require(invalidHost.RevealPercent == 25, "An invalid persisted preference did not fall back to 25%.");
    }

    calls.Clear();
    await service.SetPausedAsync(true);
    Require(host.PauseCalls == 1 && host.IsPaused && !host.IsActive && service.GetStatus().Paused &&
      !service.GetStatus().WatcherRunning, "Pausing did not suspend the native wallpaper.");
    await service.SetPausedAsync(false);
    Require(host.ResumeCalls == 1 && !host.IsPaused && host.IsActive, "Resuming did not restore the native wallpaper.");
    await service.RemoveWallpaperAsync();
    Require(host.RemoveCalls == 1 && !host.IsActive && !host.IsPaused && !service.GetStatus().WatcherRunning && calls.Count == 0,
      "Pause, resume or removal ran a client command instead of controlling the native wallpaper only.");
    Require(allCalls.All(call => call.Script == runtime.ManagerCommandScript &&
      !call.Arguments.Contains("ConnectionStatus") && !call.Arguments.Contains("-RestartExisting") &&
      !call.Arguments.Contains("-AttachOnly")), "Native wallpaper invoked a CDP connection or client restart path.");
  }

  private static async Task NativeMetadataFallbackAsync(RuntimeProvisioner runtime, string fixture, int applicationCount)
  {
    var video = Path.Combine(fixture, "metadata-video-fixture.mp4");
    File.WriteAllText(video, "Fake host routing fixture; never decoded or displayed.");
    var wallpapers = new List<(string Name, string Path, string Type)>
    {
      ("First metadata image", Path.Combine(fixture, "image-640-320.png"), "image"),
    };
    if (applicationCount == 3)
      wallpapers.Add(("Second metadata image", Path.Combine(fixture, "image-320-640.png"), "image"));
    wallpapers.Add(("Video that fails after application", video, "video"));
    var selected = 0;
    var commandCount = 0;
    var host = new FakeWallpaperHost();
    using var service = new DreamSkinService(runtime, (script, arguments, cancellation) =>
    {
      cancellation.ThrowIfCancellationRequested();
      Require(script == runtime.ManagerCommandScript, "Metadata recovery attempted a client startup or restore script.");
      commandCount++;
      var index = arguments.ToList().IndexOf("-Action");
      var action = index >= 0 && index + 1 < arguments.Count ? arguments[index + 1] : string.Empty;
      var item = wallpapers[selected];
      return action switch
      {
        "NativeClientInfo" => Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(new
        {
          codexRunning = true,
          executables = new[] { Path.Combine(fixture, "registered-package", "app", "ChatGPT.exe") },
        }), string.Empty)),
        "SetWallpaper" => Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(new
        {
          themeId = "metadata-" + selected, name = item.Name, mediaPath = item.Path, mediaType = item.Type,
        }), string.Empty)),
        "Pause" => Task.FromResult(new ProcessResult(0, "{}", string.Empty)),
        _ => throw new InvalidOperationException($"Metadata recovery issued an unexpected command: {action}"),
      };
    }, host, Path.Combine(fixture, "metadata-cache-" + applicationCount));

    var generations = new List<long>();
    for (selected = 0; selected < wallpapers.Count; selected++)
    {
      var previousGeneration = host.ActiveGeneration;
      await service.ApplyWallpaperAsync(wallpapers[selected].Path);
      Require(host.ActiveGeneration > previousGeneration && host.FallbackGeneration == previousGeneration,
        "The fake native host did not retain the prior generation on successful replacement.");
      generations.Add(host.ActiveGeneration);
      Require(service.GetStatus().ActiveTheme == wallpapers[selected].Name,
        "The newly applied wallpaper did not receive its own metadata generation.");
    }

    selected = wallpapers.Count - 1;
    var beforeFallbackCommands = commandCount;
    const string playbackError = "fixture: video playback failed after the new wallpaper became active";
    host.SimulateLateFallback(playbackError);
    var expected = wallpapers[^2];
    var restored = service.GetStatus();
    Require(host.ActiveGeneration == generations[^2] && host.FallbackGeneration == 0 &&
      restored.ActiveTheme == expected.Name && restored.MediaPath == expected.Path &&
      restored.MediaKind == WallpaperKind.Image && restored.WatcherRunning,
      "Late video failure kept the failed video metadata instead of the restored predecessor's name and path.");
    Require(restored.RuntimeError == playbackError,
      "The native playback failure was not surfaced alongside the restored wallpaper metadata.");

    await service.SetPausedAsync(true);
    var paused = service.GetStatus();
    Require(paused.Paused && !paused.WatcherRunning && paused.ActiveTheme == expected.Name && paused.MediaPath == expected.Path,
      "Pausing after native fallback lost the restored wallpaper metadata.");
    await service.SetPausedAsync(false);
    Require(service.GetStatus().WatcherRunning && service.GetStatus().ActiveTheme == expected.Name,
      "Resuming after native fallback selected stale video metadata.");
    await service.RemoveWallpaperAsync();
    Require(!service.GetStatus().WatcherRunning && !service.GetStatus().Paused && host.RemoveCalls == 1 &&
      host.PauseCalls == 1 && commandCount == beforeFallbackCommands,
      "Fallback, pause or removal implicitly executed a client script.");
  }

  private sealed class FakeWallpaperHost : IWallpaperHost
  {
    private long _nextGeneration;
    private (long Generation, string Path, WallpaperKind Kind, string[] Executables)? _fallback;
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public int RevealPercent { get; private set; } = -1;
    public string? LastError { get; private set; }
    public long ActiveGeneration { get; private set; }
    public long FallbackGeneration => _fallback?.Generation ?? 0;
    public string? MediaPath { get; private set; }
    public WallpaperKind Kind { get; private set; }
    public string[] Executables { get; private set; } = Array.Empty<string>();
    public int ApplyAttempts { get; private set; }
    public int SuccessfulApplications { get; private set; }
    public int RevealUpdates { get; private set; }
    public int PauseCalls { get; private set; }
    public int ResumeCalls { get; private set; }
    public int RemoveCalls { get; private set; }
    public bool FailApply { get; set; }
    public bool FailReveal { get; set; }
    public bool Disposed { get; private set; }

    public Task ApplyAsync(string mediaPath, WallpaperKind kind,
      IReadOnlyCollection<string> officialExecutables, CancellationToken cancellationToken,
      WallpaperPresentation? presentation = null)
    {
      cancellationToken.ThrowIfCancellationRequested();
      ApplyAttempts++;
      if (FailApply) throw new IOException("fixture native apply failure");
      if (presentation is not null) { presentation.Validate(); RevealPercent = presentation.RevealPercent; }
      _fallback = ActiveGeneration > 0 && MediaPath is not null
        ? (ActiveGeneration, MediaPath, Kind, Executables.ToArray()) : null;
      ActiveGeneration = ++_nextGeneration;
      LastError = null;
      SuccessfulApplications++;
      MediaPath = mediaPath;
      Kind = kind;
      Executables = officialExecutables.ToArray();
      IsActive = true;
      IsPaused = false;
      return Task.CompletedTask;
    }

    public void SimulateLateFallback(string message)
    {
      var fallback = _fallback ?? throw new InvalidOperationException("No previous native wallpaper generation to restore.");
      ActiveGeneration = fallback.Generation;
      MediaPath = fallback.Path;
      Kind = fallback.Kind;
      Executables = fallback.Executables;
      _fallback = null;
      LastError = message;
      IsActive = true;
      IsPaused = false;
    }

    public void SetReveal(int percent)
    {
      if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
      RevealUpdates++;
      if (FailReveal) throw new IOException("fixture native reveal failure");
      RevealPercent = percent;
    }

    public void Pause()
    {
      PauseCalls++;
      IsPaused = MediaPath is not null;
      IsActive = false;
    }

    public void Resume()
    {
      if (MediaPath is null) throw new InvalidOperationException("No fixture wallpaper to resume.");
      ResumeCalls++;
      IsPaused = false;
      IsActive = true;
      LastError = null;
    }

    public void Remove()
    {
      RemoveCalls++;
      IsActive = IsPaused = false;
      MediaPath = null;
      ActiveGeneration = 0;
      _fallback = null;
      LastError = null;
    }

    public void Dispose()
    {
      Disposed = true;
      IsActive = IsPaused = false;
      MediaPath = null;
      ActiveGeneration = 0;
      _fallback = null;
      LastError = null;
    }
  }

  private static LegacyLauncherMigration.ShortcutManifest ReadManifest(string path) =>
    JsonSerializer.Deserialize<LegacyLauncherMigration.ShortcutManifest>(File.ReadAllText(path))
      ?? throw new InvalidOperationException("Missing fixture shortcut manifest.");

  private static void WithoutSynchronizationContext(Action action)
  {
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(null);
    try { action(); }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  private static void Throws<T>(Action action) where T : Exception
  {
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name} was not thrown.");
  }

  private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
  {
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name} was not thrown.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
