using System.Diagnostics;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal static class ManagerPlaybackStabilitySelfTest
{
  public static void Run()
  {
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var frame = new DispatcherFrame();
      var task = ExerciseAsync(TimeSpan.Zero);
      task.GetAwaiter().OnCompleted(() => frame.Continue = false);
      Dispatcher.PushFrame(frame);
      task.GetAwaiter().GetResult();
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  // CI runs a short sequence. A local soak can repeat the same transactions
  // for longer, with the same assertions and no real client or user library.
  internal static async Task<int> ExerciseAsync(TimeSpan minimum, Action<int>? record = null)
  {
    if (minimum < TimeSpan.Zero || minimum > TimeSpan.FromHours(4)) throw new ArgumentOutOfRangeException(nameof(minimum));
    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    SettingsStore.EnsureNoReparsePoints(temp);
    var root = Directory.CreateTempSubdirectory("ds30-").FullName;
    try
    {
      SettingsStore.EnsureNoReparsePoints(root);
      using var deadline = new CancellationTokenSource(minimum + TimeSpan.FromMinutes(2));
      var token = deadline.Token;
      var source = Path.Combine(root, "source.mp4");
      var missing = Path.Combine(root, "missing.mp4");
      var target = new Size(480, 270);
      await Task.Run(() => WallpaperVideoEncoder.EncodeAudioFixture(source, 960, 540), token);
      var prepared = await WallpaperPlaybackProxy.PrepareAsync(root, source, new Size(960, 540), target, true, token);
      string healthy;
      using (var lease = prepared.Lease ?? throw new IOException("No playback fixture."))
        healthy = lease.Name;
      var unavailable = healthy[..^47] + new string('-', 43) + ".mp4";
      using (var reserved = new FileStream(unavailable, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        reserved.SetLength(128);
      using var exclusive = new FileStream(unavailable, FileMode.Open, FileAccess.Read, FileShare.None);
      using var surface = new WallpaperPreviewSurface(root) { AllowAudio = false };
      surface.SetPlaybackViewport(target);
      surface.SetLowGpuPlayback(true);
      var timer = Stopwatch.StartNew();
      int cycles = 0;
      do
      {
        // Start two competing loads on the UI dispatcher. Only the second
        // owns the drawing; the first must relinquish any temporary lease.
        var obsolete = surface.LoadAsync(source, WallpaperKind.Video, token, confirmPlayback: true);
        var current = surface.LoadAsync(source, WallpaperKind.Video, token, confirmPlayback: true);
        try { await obsolete; throw new InvalidOperationException("A superseded load won."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        await current;
        surface.Play();
        if (surface.PlaybackDiagnostics is not { IsProxy: true, SourceHasAudio: true } active ||
            active.DecodedSize != target || !surface.ActualIsMuted || !surface.IsPlaying)
          throw new InvalidOperationException("An unavailable sibling hid a playable cache entry.");
        surface.Pause();
        if (surface.IsPlaying) throw new InvalidOperationException("Playback ignored pause.");
        surface.Play();
        var clock = surface.SharePlayingVideo() ?? throw new InvalidOperationException("No resumed player.");
        var position = clock.CurrentPlayer.Position;
        var limit = Stopwatch.StartNew();
        while (position == clock.CurrentPlayer.Position && limit.Elapsed < TimeSpan.FromSeconds(5))
          await Task.Delay(50, token);
        surface.ThrowIfFailed();
        if (position == clock.CurrentPlayer.Position || !surface.IsPlaying || !surface.ActualIsMuted)
          throw new InvalidOperationException("Playback did not advance after resume.");
        cycles++;
        if (cycles == 1 || cycles % 48 == 0)
        {
          // A failed selection must leave the current decoder and position
          // usable. No broken or unverified file is sent to the OS decoder.
          try
          {
            await surface.LoadAsync(missing, WallpaperKind.Video, token, confirmPlayback: true);
            throw new InvalidOperationException("A missing video was accepted.");
          }
          catch (FileNotFoundException) { }
          if (!ReferenceEquals(clock.CurrentPlayer, surface.SharePlayingVideo()?.CurrentPlayer) ||
              !surface.IsPlaying || !surface.IsReady || surface.SourcePath != source)
            throw new InvalidOperationException("Failed selection discarded the playing video.");
        }
        // Exercise an explicit close and cold restart as well as the ordinary
        // handoff where the previous frame stays visible until the next opens.
        if (cycles == 2 || cycles % 48 == 0)
        {
          surface.CloseMedia();
          if (surface.IsPlaying || surface.SharePlayingVideo() != null)
            throw new InvalidOperationException("Player retained.");
        }
        record?.Invoke(cycles);
        if (timer.Elapsed < minimum) await Task.Delay(900, token);
      } while (cycles < 3 || timer.Elapsed < minimum);
      surface.CloseMedia();
      // WPF closes its native reader asynchronously. Allow the reader
      // and both the winning and cancelled source copies to drain.
      for (var attempt = 0;; attempt++)
      {
        try
        {
          using var released = new FileStream(healthy, FileMode.Open, FileAccess.Read, FileShare.None);
          if (Directory.EnumerateFiles(root, "wallpaper-*.mp4").Any())
            throw new IOException("The source copy was retained.");
          break;
        }
        catch (IOException) when (attempt < 40) { await Task.Delay(100, token); }
      }
      if (exclusive.Length != 128 || Directory.EnumerateFiles(root, "pending-*", SearchOption.AllDirectories).Any())
        throw new IOException("Uncommitted cache data was retained.");
      return cycles;
    }
    finally
    {
      if (!string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("ds30-", StringComparison.Ordinal)) throw new IOException("Unexpected test root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(entry);
      Directory.Delete(root, recursive: true);
    }
  }
}
