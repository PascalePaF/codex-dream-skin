using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14PlaylistSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a14-playlist-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
    var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      ValidateOrderAndTimes();
      report.Add("PASS inclusive 30 seconds / 7 days, exact fractional units, loop, sequential stop, shuffle without boundary repeats, and one-item loop");
      var library = Path.Combine(root, "media");
      Directory.CreateDirectory(library);
      var paths = new[] { "A · 雪原", "B · 霞光", "C · 深海" }.Select(name => Path.Combine(library, name + ".png")).ToArray();
      for (var i = 0; i < paths.Length; i++)
      {
        WriteImage(paths[i], i);
        File.SetLastWriteTimeUtc(paths[i], new DateTime(2025, 1, 10 - i, 12, 0, 0, DateTimeKind.Utc));
      }
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      var settings = new AppSettings { LibraryPath = library };
      var group = WallpaperLibraryState.CreateGroup(settings, "冬日轮播");
      group.WallpaperKeys.AddRange(paths);
      store.Save(settings);
      var host = new FixtureHost();
      var connected = true;
      Task<ProcessResult> Execute(string _, IReadOnlyList<string> args, CancellationToken token)
      {
        token.ThrowIfCancellationRequested();
        var action = args[args.ToList().IndexOf("-Action") + 1];
        object response = action switch {
          "NativeClientInfo" => new { codexRunning = connected, executables = new[] { Path.Combine(root, "official-fixture.exe") } },
          "SetWallpaper" => new { themeId = "private", name = "Private", mediaType = "image", mediaPath = args[args.ToList().IndexOf("-Path") + 1] },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected playlist fixture command: " + action)
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
      }
      using var model = new ManagerViewModel(new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => connected), store, false);
      var clock = new FixtureClock();
      model.PlaylistClock = clock;
      Pump(model.InitializeAsync());
      model.SelectedGroup = model.Groups.Single(item => item.Id == group.Id);
      Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
      model.SelectedWallpaper = model.Wallpapers.Single(card => card.Item.Path == paths[0]);
      model.Brightness = 19;
      Pump(model.ApplyAsync());
      Require(host.Played.Count == 1, "Private manual apply did not complete.");
      var profilesPath = Path.Combine(root, "native", "wallpaper-presentations.json");
      var manuallySaved = File.ReadAllBytes(profilesPath);
      var draftCard = model.Wallpapers.Single(card => card.Item.Path == paths[2]);
      model.SelectedWallpaper = draftCard; model.Exposure = .7;
      var draft = model.DraftPresentation;
      using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
      var view = window.RootView; window.Content = null; view.DataContext = model;
      using var visual = new OffscreenSource(view);
      window.SetAdvancedOpen(true);
      Click(window.AdvancedPanel.PlaylistPaneButton);
      Pump(model.PlaylistListingReady);
      model.PlaylistMode = PlaylistMode.Sequential;
      Require(model.CommitPlaylistInterval("30 秒") && !model.CommitPlaylistInterval("29 秒") &&
        model.CommitMemberInterval(model.PlaylistEntries[1], "1 分钟"), "Interval validation or per-item override failed.");
      model.PlaylistEntries[2].Included = false;
      model.PlaylistDetail = model.PlaylistEntries[1];
      CheckLayout(window, view);
      report.Add("PASS real wide and compact WPF playback controls, closed drawer restoration, and offscreen preview with advanced settings");
      model.SearchText = "霞光"; Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
      Require(model.Wallpapers.Count == 1 && model.PlaylistEntries.Count == 3 &&
        !model.PlaylistEntries.Single(row => row.Key == paths[2]).Included, "Library search changed full-group playlist membership.");
      Require(!new SettingsStore(store.SettingsPath).Load().GroupPlaylists.ContainsKey(group.Id), "A draft was persisted before Apply.");
      host.Played.Clear();
      Pump(model.ApplyPlaylistAsync());
      var saved = new SettingsStore(store.SettingsPath).Load().GroupPlaylists[group.Id];
      Require(saved.Mode == PlaylistMode.Sequential && saved.IntervalSeconds == 30 && saved.Members!.Count == 2 &&
        saved.Durations![paths[1]] == 60, "Applied per-group choices did not survive reloading settings.");
      Require(model.PlaylistRunning && host.Played.SequenceEqual(new[] { paths[0] }) && host.Presentation.Brightness == 19,
        "Playlist did not use the saved profile of its first eligible member.");
      clock.Advance(29); Pump(model.TickPlaylistAsync());
      Require(host.Played.Count == 1, "Interval switched early.");
      Pump(model.TogglePauseAsync()); Pump(model.TickPlaylistAsync());
      clock.Advance(100); Pump(model.TickPlaylistAsync());
      Pump(model.TogglePauseAsync()); Pump(model.TickPlaylistAsync());
      host.AutomaticPauseReason = "电池供电"; model.RefreshStatus(); Pump(model.TickPlaylistAsync());
      clock.Advance(600); Pump(model.TickPlaylistAsync());
      host.AutomaticPauseReason = null; model.RefreshStatus(); Pump(model.TickPlaylistAsync());
      Require(host.Played.Count == 1, "Pause consumed playback time or changed media.");
      // A lock can cover every dispatcher tick, including across system sleep.
      model.DisplaySession.Update(locked: true);
      clock.Advance(15);
      model.DisplaySession.Update(locked: false);
      Pump(model.TickPlaylistAsync());
      Require(host.Played.Count == 1 && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1),
        "A lock and unlock between dispatcher ticks consumed the remaining second.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Require(host.Played.SequenceEqual(paths.Take(2)), "Sequential playback did not advance after the remaining second.");
      Require(model.LastPlaylistTiming is { } timing && timing.Suspended == TimeSpan.FromSeconds(715) &&
        timing.Budget == TimeSpan.FromSeconds(30) && timing.DispatchDelay == TimeSpan.Zero,
        "Manual, automatic and session pauses were charged as dispatch lateness.");
      clock.Advance(59); Pump(model.TickPlaylistAsync());
      Require(model.PlaylistRunning && host.Played.Count == 2, "Single-item interval override was ignored.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Require(!model.PlaylistRunning && host.Played.Count == 2 && ReferenceEquals(draftCard, model.SelectedWallpaper) &&
        model.DraftPresentation == draft && model.CanUndo, "Sequence wrapped or disturbed the active editor.");
      Require(File.ReadAllBytes(profilesPath).SequenceEqual(manuallySaved),
        "Scheduled playback wrote new profile data for a wallpaper that had never been applied manually.");
      report.Add("PASS actual shared apply path, per-item saved parameters, complete-group selections independent of search, default and per-item duration, pause/resume and untouched editor history");
      model.PlaylistMode = PlaylistMode.Loop;
      connected = false; model.RefreshStatus(); Pump(model.ApplyPlaylistAsync());
      clock.Advance(150); Pump(model.TickPlaylistAsync());
      Require(model.PlaylistRunning && host.Played.Count == 2, "Offline client triggered automatic apply.");
      connected = true; model.RefreshStatus(); Pump(model.TickPlaylistAsync());
      Require(host.Played.Count == 3, "Playlist did not resume when the fixture client returned.");
      window.SetPlaylistOpen(false);
      Pump(model.ApplyAsync()); clock.Advance(90); Pump(model.TickPlaylistAsync());
      Require(!model.PlaylistRunning && host.Played.Last() == paths[2], "Manual apply did not take over.");
      window.SetPlaylistOpen(true); Pump(model.PlaylistListingReady);
      Pump(model.ApplyPlaylistAsync()); File.Delete(paths[1]);
      clock.Advance(30); Pump(model.TickPlaylistAsync());
      Require(host.Played.Last() == paths[0], "A removed source was applied from a stale playlist.");
      model.SelectedGroup = model.Groups.First(item => item.Id == WallpaperLibraryState.AllGroupId);
      Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
      Require(model.PlaylistRunning, "Browsing another group interrupted the applied playlist.");
      model.StopPlaylist();
      host.Fail = true; Pump(model.ApplyPlaylistAsync()); host.Fail = false;
      Require(!model.PlaylistRunning && model.PlaylistStatus.Contains("fixture failure"), "A failed item kept retrying or hid its diagnostic.");
      host.Hold();
      var pending = model.ApplyPlaylistAsync(); Pump(host.Entered);
      var concurrent = model.TickPlaylistAsync();
      Pump(model.RestoreAsync()); Pump(Task.WhenAll(pending, concurrent));
      Require(!model.PlaylistRunning && !model.IsApplying && !host.IsActive && host.MaxConcurrent == 1,
        "Restore left an overlapping or uncancelled playlist transaction.");
      report.Add("PASS manual apply, missing file, group change, offline/resume, failed media, restore/cancel and overlap prevention with a private host");
      CheckWindowTransitions(model, host, clock);
      report.Add("PASS live pause state, a transiently unavailable target, exact retry, manual pause and permanent errors");
      ValidateLargeCatalog(root, paths[0]);
      report.Add("PASS the physical library and playback see all 505 files in the same order; no official process, real input or desktop HWND");
      Require(!window.IsVisible && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "Playlist test created a real window.");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a14-playlist-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var expected = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(expected, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a14-playlist-", StringComparison.Ordinal), "Unexpected fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void CheckWindowTransitions(ManagerViewModel model, FixtureHost host, FixtureClock clock)
  {
    model.PlaylistMode = PlaylistMode.Loop;
    model.SelectPlaylistMembers(true);
    model.CommitPlaylistInterval("30");
    Pump(model.ApplyPlaylistAsync());
    var count = host.Played.Count;
    Require(model.PlaylistRunning && model.PlaylistEntries.Count == 2, "Expected a two-item loop.");
    host.PauseAfterWindowError(); model.RefreshStatus();
    Require(model.WallpaperHasError && model.IsPaused, "A runtime pause was not reported.");
    Pump(model.TogglePauseAsync());
    Require(!model.WallpaperHasError && !model.IsPaused && model.PlaylistRunning &&
      host.Played.Count == count && model.ApplyState != WallpaperApplyState.Failed, "Successful resume retained a stale playback error.");
    host.AutomaticPauseReason = NativeWallpaperHost.PinReason;
    Pump(model.TickPlaylistAsync()); clock.Advance(90); Pump(model.TickPlaylistAsync()); model.RefreshStatus();
    Require(model.WallpaperAutomaticallyPaused && model.PlaylistRunning && !model.WallpaperHasError &&
      host.Played.Count == count && model.WallpaperStatus.Contains(NativeWallpaperHost.PinReason), "Pin advanced the playlist.");
    host.AutomaticPauseReason = null;
    Pump(model.TickPlaylistAsync()); model.RefreshStatus();
    var next = model.PlaylistEntries.Single(row => row.Key != host.Played[^1]).Key;
    clock.Advance(19); Pump(model.TickPlaylistAsync());
    Pump(model.LocateCurrentWallpaperAsync());
    Require(model.PlaylistRunning && model.SelectedWallpaper?.Key == host.Played[^1] && host.Played.Count == count,
      "Locating a playlist member restarted playback or selected the wrong card.");
    // Playlist ticks every second, whereas UI status is refreshed every four.
    // A native pause must take effect even before the next UI refresh.
    host.AutomaticPauseReason = "窗口不可见";
    clock.Advance(70); Pump(model.TickPlaylistAsync());
    Require(model.PlaylistRunning && host.Played.Count == count, "Hidden time advanced the playlist before the UI refreshed.");
    model.RefreshStatus();
    host.AutomaticPauseReason = null;
    Pump(model.TickPlaylistAsync());
    clock.Advance(10); Pump(model.TickPlaylistAsync());
    Require(host.Played.Count == count, "Restoring discarded the rest of the item's time.");
    host.WindowPending = true;
    clock.Advance(1); Pump(model.TickPlaylistAsync());
    Require(model.PlaylistRunning && !model.WallpaperHasError && host.Played.Count == count && host.Deferred == 1,
      "A target disappearing during apply failed or stopped the playlist.");
    host.WindowPending = false;
    Pump(model.TickPlaylistAsync());
    Require(host.Played.Count == count + 1 && host.Played[^1] == next, "Lost or skipped the deferred item.");
    Pump(model.LocateCurrentWallpaperAsync());
    Require(model.PlaylistRunning && model.SelectedWallpaper?.Key == next && host.Played.Count == count + 1,
      "Locate kept the previous playlist item after a transition.");
    host.Hold();
    clock.Advance(30); var switching = model.TickPlaylistAsync(); Pump(host.Entered);
    Pump(model.TogglePauseAsync()); Pump(switching);
    clock.Advance(120); Pump(model.TickPlaylistAsync());
    Require(model.PlaylistRunning && model.IsPaused && host.Played.Count == count + 1, "Manual pause was lost during a switch.");
    Pump(model.TogglePauseAsync()); Pump(model.TickPlaylistAsync());
    Require(host.Played.Count == count + 2 && host.Played[^1] != next, "Explicit resume skipped a cancelled switch.");
    host.Fail = true;
    clock.Advance(30); Pump(model.TickPlaylistAsync());
    Require(!model.PlaylistRunning && model.WallpaperHasError && model.PlaylistStatus.Contains("fixture failure"),
      "A media error was misclassified as window unavailability.");
    Pump(model.TogglePauseAsync()); Pump(model.TogglePauseAsync());
    Require(model.WallpaperHasError, "Resuming an older wallpaper concealed an unrelated apply failure.");
  }
  private static void ValidateOrderAndTimes()
  {
    foreach (var (input, expected) in new[] { ("30", 30), ("0.5 分钟", 30), ("1.5h", 5400), ("7 天", 604800), ("168小时", 604800) })
      Require(WallpaperGroupPlaylist.TryParseInterval(input, out var value) && value == expected &&
        WallpaperGroupPlaylist.TryParseInterval(WallpaperGroupPlaylist.FormatInterval(value), out var roundTrip) && roundTrip == value, "Interval: " + input);
    foreach (var invalid in new[] { "29", "7.1d", "-50", "1e8", "0.51分钟", "Infinity", "1.5", "", "31 秒 rubbish" })
      Require(!WallpaperGroupPlaylist.TryParseInterval(invalid, out _), "Invalid interval accepted: " + invalid);
    string[] keys = ["a", "b", "c"];
    var loop = new PlaylistOrder(PlaylistMode.Loop, null, new Random(2));
    Require(Enumerable.Range(0, 6).Select(_ => loop.Next(keys)).SequenceEqual(keys.Concat(keys)), "Loop did not wrap.");
    var once = new PlaylistOrder(PlaylistMode.Sequential, null, new Random(2));
    Require(Enumerable.Range(0, 3).Select(_ => once.Next(keys)).SequenceEqual(keys) && once.Next(keys) is null, "Sequence did not finish.");
    var shuffle = new PlaylistOrder(PlaylistMode.Shuffle, null, new Random(42));
    string? previous = null;
    for (var i = 0; i < 30; i++)
    {
      var round = Enumerable.Range(0, 3).Select(_ => shuffle.Next(keys)).ToArray();
      Require(round.Distinct().Count() == 3 && round[0] != previous, "Random repeated an entry too soon.");
      previous = round[^1];
    }
    var single = new PlaylistOrder(PlaylistMode.RepeatOne, "b", new Random(2));
    Require(single.Next(keys) == "b" && single.Next(keys) == "b" && single.Next(["a","c"]) is null, "Single loop failed to pin current selection.");
  }
  private static void ValidateLargeCatalog(string root, string source)
  {
    var big = Path.Combine(root, "large"); Directory.CreateDirectory(big);
    for (var i = 0; i < 505; i++) File.Copy(source, Path.Combine(big, i + ".png"));
    var catalog = new WallpaperCatalog();
    var normal = catalog.LoadAsync(big, null); var complete = catalog.LoadForPlaylistAsync(big, null, default);
    Pump(Task.WhenAll(normal, complete));
    Require(normal.Result.Count == 505 && complete.Result.Count == 505 &&
      normal.Result.Select(item => item.Path).SequenceEqual(complete.Result.Select(item => item.Path)) &&
      normal.Result.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Directory.GetFiles(big)),
      "Physical library and playback disagreed or dropped files beyond the old 500-card boundary.");
  }
  private static void CheckLayout(ManagerWindow window, Wpf.FrameworkElement view)
  {
    foreach (var size in new[] { new Wpf.Size(1700, 850), new Wpf.Size(1280, 680), new Wpf.Size(1040, 680), new Wpf.Size(820, 680) })
    {
      for (var pass = 0; pass < 3; pass++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
      var panel = window.PlaylistPanel;
      var bounds = panel.TransformToAncestor(view).TransformBounds(new Wpf.Rect(panel.RenderSize));
      Require(panel.Visibility == Wpf.Visibility.Visible && bounds.Width >= 245 && bounds.Right <= size.Width + 1 &&
        panel.MembersList.ActualHeight >= 85 && panel.PlayButton.ActualHeight >= 35,
        $"Playback drawer overflow at {size}, bounds={bounds}, list={panel.MembersList.ActualHeight}, button={panel.PlayButton.ActualHeight}.");
      Require(panel.IntervalEditor.ActualWidth is >= 90 and <= 120 && panel.IntervalEditor.ActualHeight is >= 28 and <= 36 &&
        panel.MemberIntervalEditor.ActualWidth is >= 90 and <= 120 && panel.MemberIntervalEditor.ActualHeight is >= 28 and <= 36,
        "Group and per-wallpaper duration inputs should stay compact at " + size);
      foreach (var action in new[] { window.ApplyButton, window.RemoveButton, window.RestoreButton, window.StatusbarTabButton,
        window.ManagerThemeButton, panel.DiscardDraftButton, panel.PlayButton })
      {
        var h = action.ActualHeight; var w = action.ActualWidth;
        var caption = new Controls.TextBlock { Text = action.Content as string, FontFamily = action.FontFamily,
          FontWeight = action.FontWeight, FontSize = action.FontSize };
        caption.Measure(new Wpf.Size(double.PositiveInfinity, double.PositiveInfinity));
        var icon = action.ContentTemplate is null ? 0 : 23;
        Require(h >= 26 && w + 1 >= caption.DesiredSize.Width + action.Padding.Left + action.Padding.Right + icon,
          $"Clipped command at {size}, {action.Name}={w} by {h}.");
      }
      if (size.Width >= 1280)
      {
        var advancedBounds = window.AdvancedPage.TransformToAncestor(view).TransformBounds(new Wpf.Rect(window.AdvancedPage.RenderSize));
        Require(window.AdvancedPage.Visibility == Wpf.Visibility.Visible && advancedBounds.Right + 4 <= bounds.Left, "Wide drawer did not open to the right of advanced settings.");
      }
      else Require(window.AdvancedPage.Visibility == Wpf.Visibility.Collapsed, "Compact drawer obscured the advanced controls.");
      RenderPlaylist(view, size, "codex-a14-playlist");
    }
    window.SetExpandedPreview(true);
    Require(window.ExpandedPreviewPage.Visibility == Wpf.Visibility.Visible && window.PlaylistPanel.Visibility == Wpf.Visibility.Visible,
      "Expanded preview hid playback choices.");
    Click(window.PlaylistPanel.ClosePlaylistButton);
    Require(window.AdvancedPage.Visibility == Wpf.Visibility.Visible && window.PlaylistColumn.Width.Value == 0, "Close did not restore advanced.");
    window.SetExpandedPreview(false); window.SetPlaylistOpen(true); Pump(window.ViewModel.PlaylistListingReady);
  }
  internal static void RenderPlaylist(Wpf.FrameworkElement view, Wpf.Size size, string prefix)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(view); var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var output = File.Create(Path.Combine(Path.GetTempPath(), $"{prefix}-{size.Width}.png")); encoder.Save(output);
  }
  internal static void WriteImage(string path, int seed)
  {
    var colors = new[] { System.Drawing.Color.SteelBlue, System.Drawing.Color.IndianRed, System.Drawing.Color.Teal };
    using var image = new System.Drawing.Bitmap(288, 160);
    using var canvas = System.Drawing.Graphics.FromImage(image);
    using var sky = new System.Drawing.Drawing2D.LinearGradientBrush(new System.Drawing.Point(0,0), new System.Drawing.Point(288,160),
      colors[seed], System.Drawing.Color.FromArgb(216, 233, 244));
    canvas.FillRectangle(sky, 0, 0, 288, 160);
    using var mountain = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(160, 32, 69, 104));
    canvas.FillPolygon(mountain, new System.Drawing.Point[] { new(0,132), new(65,70), new(110,104), new(175,55), new(288,123), new(288,160), new(0,160) });
    image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
  }
  internal sealed class FixtureClock : TimeProvider
  {
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    public void AdvanceMilliseconds(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
  }
  internal sealed class FixtureHost : IWallpaperHost
  {
    public WallpaperAdaptiveStatus? PlaybackStatus { get; set; }
    public List<string> Played { get; } = new();
    internal List<string> Attempted { get; } = new();
    private TaskCompletionSource? _gate;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Hold() { _gate = new(TaskCreationOptions.RunContinuationsAsynchronously); _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Release() => _gate?.TrySetResult();
    public Task Entered => _entered.Task;
    private int _concurrent;
    public int MaxConcurrent { get; private set; }
    public bool Fail { get; set; }
    internal Func<string, bool>? RejectVideo { get; set; }
    public WallpaperVideoFailure? VideoFailure { get; private set; }
    internal void InterruptVideo(bool rollback)
    {
      VideoFailure = new(ActiveGeneration, !rollback && !IsPaused);
      if (rollback) RollBack();
      else { Pause(); LastError = "fixture paused after decoder failure"; }
    }
    public bool WindowPending { get; set; }
    public int Deferred { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    private long _nextGeneration;
    private (long Generation, WallpaperPresentation Presentation)? _fallback;
    public long ActiveGeneration { get; private set; }
    public long FallbackGeneration => _fallback?.Generation ?? 0;
    public string? LastError { get; private set; }
    internal void RollBack()
    {
      var fallback = _fallback ?? throw new InvalidOperationException("Missing fixture fallback.");
      ActiveGeneration = fallback.Generation;
      Presentation = fallback.Presentation;
      _fallback = null;
      LastError = "fixture decoder failure";
    }
    public string? AutomaticPauseReason { get; set; }
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public int RevealPercent => Presentation.RevealPercent;
    public async Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    {
      MaxConcurrent = Math.Max(MaxConcurrent, ++_concurrent);
      try
      {
        token.ThrowIfCancellationRequested();
        Attempted.Add(path);
        if (WindowPending) { Deferred++; throw new WallpaperConnectionPendingException("fixture: temporary window loss"); }
        _entered.TrySetResult(); if (_gate is not null) await _gate.Task.WaitAsync(token);
        if (Fail) throw new IOException("fixture failure");
        if (kind == WallpaperKind.Video && RejectVideo?.Invoke(path) == true)
          throw new WallpaperVideoException("fixture video decoder failed");
        token.ThrowIfCancellationRequested();
        VideoFailure = null;
        _fallback = ActiveGeneration == 0 ? null : (ActiveGeneration, Presentation);
        Played.Add(path); Presentation = presentation!;
        IsActive = true; IsPaused = false; ActiveGeneration = ++_nextGeneration; LastError = null;
      }
      finally { _gate = null; _concurrent--; }
    }
    // A decoder fault can invoke Pause again while manually paused.
    public void Pause() { IsPaused |= IsActive; IsActive = false; }
    internal void PauseAfterWindowError() { Pause(); LastError = "fixture window unavailable"; }
    public void Resume() { IsActive = IsPaused; IsPaused = false; LastError = null; }
    public void SetReveal(int value) => Presentation = Presentation with { RevealPercent = value };
    public void Remove() { IsActive = false; IsPaused = false; ActiveGeneration = 0; _fallback = null; LastError = null; VideoFailure = null; }
    public void Dispose() { }
  }
  internal static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  internal static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  internal static void Pump(Task task)
  {
    var timeout = Stopwatch.StartNew();
    while (!task.IsCompleted) { if (timeout.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("Playlist fixture timed out."); Drain(); Thread.Sleep(2); }
    task.GetAwaiter().GetResult();
  }
  private static void Require(bool value, string why) { if (!value) throw new InvalidOperationException("A14 playlist: " + why); }
  internal sealed class OffscreenSource : Wpf.PresentationSource, IDisposable
  {
    private Media.Visual? _root;
    private bool _disposed;
    internal OffscreenSource(Media.Visual root) { AddSource(); RootVisual = root; }
    public override Media.Visual RootVisual { get => _root!; set { var previous = _root; _root = value; RootChanged(previous, value); } }
    protected override Media.CompositionTarget? GetCompositionTargetCore() => null;
    public override bool IsDisposed => _disposed;
    public void Dispose() { RootVisual = null!; RemoveSource(); _disposed = true; }
  }
}
