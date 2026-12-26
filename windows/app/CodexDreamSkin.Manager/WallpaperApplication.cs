namespace CodexDreamSkin.Manager;

internal enum ApplySource { Manual, Upgrade, Schedule, Playlist, PlaybackCover, Return }
internal enum ApplyResult { Succeeded, WindowPending, Cancelled, Failed, VideoFailed, ItemFailed }

internal delegate Task SubmitWallpaper(WallpaperItem item, WallpaperPresentation presentation,
  CancellationToken token, IProgress<WallpaperApplyProgress> progress, bool usePlaybackCover);

internal readonly record struct ApplicationOutcome(ApplyResult Result, bool UsedCover = false, Exception? Error = null)
{
  internal WallpaperApplyState State => Result switch
  {
    ApplyResult.Succeeded => WallpaperApplyState.Succeeded,
    ApplyResult.WindowPending => WallpaperApplyState.Idle,
    ApplyResult.Cancelled => WallpaperApplyState.Cancelled,
    _ => WallpaperApplyState.Failed,
  };

  internal string Message => Result switch
  {
    ApplyResult.Succeeded => UsedCover ? "视频暂不可用 · 已显示同一壁纸的静态图" : "应用成功",
    ApplyResult.WindowPending => "",
    ApplyResult.Cancelled => "已取消应用",
    _ => "应用失败",
  };
}

// Owns one logical submission across the primary decoder and its optional
// cover attempt. Only the caller commits editor history and saved profiles.
internal sealed class WallpaperApplication(SubmitWallpaper submit, Func<bool> displaySuspended)
{
  internal async Task<ApplicationOutcome> RunAsync(WallpaperItem item, WallpaperPresentation presentation,
    ApplySource source, CancellationToken token, Action<WallpaperApplyProgress> report)
  {
    var cover = source == ApplySource.PlaybackCover;
    var progress = 0d;
    async Task Attempt()
    {
      token.ThrowIfCancellationRequested();
      var active = true;
      var observer = new InlineProgress<WallpaperApplyProgress>(step =>
      {
        if (!active || token.IsCancellationRequested || !double.IsFinite(step.Value)) return;
        progress = Math.Max(progress, Math.Clamp(step.Value, 0, 99));
        report(step with { Value = progress });
      });
      try { await submit(item, presentation, token, observer, cover); }
      finally { active = false; }
    }

    try
    {
      try { await Attempt(); }
      catch (WallpaperVideoException) when (source == ApplySource.Playlist &&
        presentation.MediaMode == WallpaperMediaMode.Auto && RenderedSceneFiles.HasReference(item.WallpaperEngineReference) &&
        !displaySuspended())
      {
        cover = true;
        await Attempt();
      }
      return new(ApplyResult.Succeeded, cover);
    }
    catch (WallpaperConnectionPendingException) when (source is ApplySource.Playlist or ApplySource.PlaybackCover or ApplySource.Schedule)
    {
      // The previous wallpaper remains visible. Let the queue retry the same member.
      return new(ApplyResult.WindowPending);
    }
    catch (OperationCanceledException) { return new(ApplyResult.Cancelled); }
    catch (Exception error)
    {
      if (token.IsCancellationRequested) return new(ApplyResult.Cancelled);
      return new(error switch
      {
        WallpaperVideoException => ApplyResult.VideoFailed,
        WallpaperItemException => ApplyResult.ItemFailed,
        _ => ApplyResult.Failed
      }, Error: error);
    }
  }
}
