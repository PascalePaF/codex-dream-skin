using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA16PerformanceSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerStandbyProbe
{
  // Fast regression inside the normal manager self-test. The caller has already
  // decoded a letterboxed movie and shared its live drawing with the preview.
  internal static void CheckLifetime(WallpaperPreviewSurface surface, WallpaperPreviewSurface preview)
  {
    var size = surface.SourcePixelSize;
    var borders = surface.MeasuredBorders;
    var old = surface.SharePlayingVideo()!;
    Check(!surface.TryReleasePausedDecoder(), "released during playback");
    surface.Pause();
    surface.ScheduleStandby(false);
    Check(surface.StandbyScheduled && !surface.TryReleasePausedDecoder(), "shared decoder released");
    surface.Play();
    Check(!surface.StandbyScheduled && surface.SharePlayingVideo()?.CurrentPlayer == old.CurrentPlayer,
      "short pause reopened the movie");
    preview.CloseMedia();
    surface.Pause();
    surface.ScheduleStandby(true);
    Check(surface.TryReleasePausedDecoder() && !surface.StandbyScheduled, "did not release the paused decoder");
    Check(surface.HasVideo && surface.IsReady && !surface.IsPlaying && surface.DecodedImageSize == size &&
      surface.PlaybackDiagnostics is { InStandby: true } && surface.MeasuredBorders == borders &&
      ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 36, 32, 18).G > 130, "lost the held picture");
    var draft = surface.Presentation with { PlaybackSpeed = 1.25, CropRightPercent = 6 };
    surface.SetPresentation(draft);
    surface.Play();
    var first = surface.WakeCompleted;
    surface.Play();
    Check(ReferenceEquals(first, surface.WakeCompleted), "duplicate wake");
    surface.Pause();
    Wait(first);
    Check(!surface.IsPlaying && surface.PlaybackDiagnostics is { InStandby: true, Resuming: false } &&
      surface.LastFailure == null, "late resume after pause");
    surface.Play();
    Wait(surface.WakeCompleted);
    Check(surface.IsPlaying && surface.ActualIsMuted && surface.ActualPlaybackSpeed == 1.25 &&
      surface.Presentation == draft && surface.MeasuredBorders == borders &&
      surface.PlaybackDiagnostics is { InStandby: false, Resuming: false } &&
      surface.SharePlayingVideo() is { } restored && restored.CopyPath == old.CopyPath &&
      restored.CurrentPlayer != old.CurrentPlayer && surface.SourcePixelSize == size, "lost the applied media");
    surface.Pause();
    Check(surface.TryReleasePausedDecoder(), "second release failed");
    surface.Play();
    var canceled = surface.WakeCompleted;
    surface.CloseMedia();
    Wait(canceled);
    Check(!surface.IsReady && !surface.IsPlaying && surface.LastFailure == null, "wake after close");
    Check(DecoderMemory.Estimate(new Size(320, 180)) == 1024 * 1024 &&
      DecoderMemory.Estimate(new Size(1920, 1080)) == 8L * 1920 * 1080 &&
      DecoderMemory.Estimate(new Size(7680, 4320)) == 64L * 1024 * 1024, "decoder accounting");
  }

  // Explicit off-screen benchmark. No client, library, user path or account.
  // Each pair uses the very same silent video in the same STA process.
  internal static int Run()
  {
    var root = Directory.CreateTempSubdirectory("codex-playback-probe-").FullName;
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
    var path = Path.Combine(root, "synthetic.mp4");
    try
    {
      SettingsStore.EnsureNoReparsePoints(root);
      using var log = new StreamWriter(new FileStream(Path.Combine(root, "phases.csv"), FileMode.CreateNew,
        FileAccess.Write, FileShare.Read)) { AutoFlush = true };
      void Mark(string phase) => log.WriteLine($"{DateTime.Now:HH:mm:ss.fff},{phase}");
      try
      {
        Mark("encode");
        MakeFixture(path);
        using var old = Open(root, path);
        using var live = Open(root, path);
        old.Pause();
        Mark("play-with-fallback");
        Hold(24);
        Check(live.IsPlaying && !old.IsPlaying, "baseline");
        old.ScheduleStandby(true);
        Mark("fallback-timer");
        Hold(16);
        Check(old.PlaybackDiagnostics is { InStandby: true } && live.IsPlaying, "fallback timer");
        Mark("play-with-still");
        Hold(24);
        live.Pause();
        live.ScheduleStandby(false);
        Mark("covered");
        Hold(48);
        Check(live.PlaybackDiagnostics is { InStandby: true }, "covered timer");
        Mark("covered-still");
        Hold(24);
        Mark("wake");
        live.Play();
        Wait(live.WakeCompleted);
        Check(live.IsPlaying && live.SourcePixelSize == new Size(3840, 2160) &&
          live.PlaybackDiagnostics is { IsProxy: false } && live.LastFailure == null, "4K resume");
        Mark("resumed");
        Hold(8);
        Check(live.IsPlaying && live.LastFailure == null && old.LastFailure == null, "loop after resume");
        Mark("passed");
        return 0;
      }
      catch (Exception error) { Mark("failed-" + error.GetType().Name); return 1; }
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(path);
      File.Delete(path);
    }
  }

  private static void MakeFixture(string path)
  {
    const int width = 3840, height = 2160;
    var pixels = new byte[width * height * 4];
    for (var i = 0; i < pixels.Length; i += 4)
    {
      pixels[i] = (byte)(i / 4 % width / 16);
      pixels[i + 1] = (byte)(i / 4 / width / 9);
      pixels[i + 2] = 64;
      pixels[i + 3] = 255;
    }
    WallpaperVideoEncoder.EncodeFixture(path, width, height, Enumerable.Repeat(pixels, 60).ToArray());
  }

  private static WallpaperPreviewSurface Open(string root, string path)
  {
    var surface = new WallpaperPreviewSurface(root) { AllowAudio = false };
    try
    {
      Wait(surface.LoadAsync(path, WallpaperKind.Video, confirmPlayback: true));
      surface.Play();
      Check(surface.SourcePixelSize == new Size(3840, 2160) && surface.IsPlaying, "4K initial decode");
      return surface;
    }
    catch { surface.Dispose(); throw; }
  }

  private static void Hold(int seconds)
  {
    for (var i = 0; i < seconds; i += 4) Wait(Task.Delay(TimeSpan.FromSeconds(4)));
  }

  private static void Check(bool ok, string what)
  { if (!ok) throw new InvalidOperationException("Video standby: " + what); }
}
