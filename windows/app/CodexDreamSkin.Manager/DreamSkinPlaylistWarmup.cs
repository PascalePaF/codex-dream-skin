namespace CodexDreamSkin.Manager;

internal sealed partial class DreamSkinService
{
  private CancellationTokenSource? _playlistWarmup;
  internal Func<string, long> PlaylistFreeSpace { get; set; } =
    static root => new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;

  internal void CancelPlaylistWarmup()
  {
    lock (_preparationLock) _playlistWarmup?.Cancel();
  }

  // Only the content-addressed proxy may survive. Never enter Apply, change a
  // preference, open another player or ask the Workshop renderer for missing media.
  internal async Task<bool> TryWarmPlaylistAsync(WallpaperItem item, WallpaperPresentation presentation,
    WallpaperAdaptiveStatus playback, long cacheLimit, TimeSpan budget, CancellationToken token)
  {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
    deadline.CancelAfter(budget);
    try
    {
      return await TrackPreparation(ct => Task.Run(async () =>
      {
        try
        {
          return await PreparePlaylistProxyAsync(item, presentation, playback, cacheLimit, ct).ConfigureAwait(false);
        }
        // Missing, corrupt or unsupported media are handled by the normal
        // switch. A speculative failure must not fail shutdown or the queue.
        catch (Exception) { return false; }
      }, ct), deadline.Token, warmup: true).ConfigureAwait(false);
    }
    catch (OperationCanceledException) { return false; }
  }

  private async Task<bool> PreparePlaylistProxyAsync(WallpaperItem item, WallpaperPresentation presentation,
    WallpaperAdaptiveStatus playback, long cacheLimit, CancellationToken token)
  {
    if (item.Source is not (WallpaperSource.Library or WallpaperSource.WallpaperEngine) ||
        presentation.MediaMode == WallpaperMediaMode.Still || presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile ||
        playback.Viewport.IsEmpty || playback.Video?.IsPreparing == true) return false;
    var root = WallpaperHealthStorage.Local(_nativeDataRoot);
    var reference = item.Source == WallpaperSource.WallpaperEngine ? item.WallpaperEngineReference : null;
    if (item.Source == WallpaperSource.WallpaperEngine && (!WallpaperLibraryState.TryKeyForReference(reference, out var key) ||
        !StringComparer.OrdinalIgnoreCase.Equals(key, item.Path))) return false;
    var saved = reference is { RenderedVideoPath: not null } or { RenderedVideoSha256: not null } ? reference : null;
    var kind = item.Kind == WallpaperKind.Video ? WallpaperKind.Video : WallpaperKind.Scene;
    string source;
    if (saved != null)
    {
      if (item.Kind == WallpaperKind.Image && (!WorkshopProjectedCover.IsProject(item) ||
          (item.ProjectType ?? saved.ProjectType) != WorkshopProjectType.Web)) return false;
      if (saved.RenderedVideoPath is not { } path || saved.RenderedVideoSha256 is not { } digest ||
          !WallpaperHealthCheck.IsOwned(root, path, digest, kind)) return false;
      source = path;
    }
    else
    {
      if (item.Kind != WallpaperKind.Video || item.Length is < 16 or > 512L * 1024 * 1024 ||
          !WorkshopOriginalStream.IsLargeVideo(item) && item.Length > WallpaperOriginalVideoStore.MaximumBytes ||
          reference != null && !IsTrustedVideoWorkshop(reference.WorkshopRoot)) return false;
      source = item.Path;
    }
    if (!Path.GetExtension(source).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return false;
    // Leave room for the active theme and the player's private copy as well
    // as the normal cache reservation. All file and disk probes run off the UI.
    var free = PlaylistFreeSpace(root);
    token.ThrowIfCancellationRequested();
    if (free < 2 * WallpaperOriginalVideoStore.MaximumBytes) return false;
    var space = new WallpaperCacheBudget(cacheLimit, WallpaperCacheUsage.Measure(root, token),
      () => free - 2 * WallpaperOriginalVideoStore.MaximumBytes);
    if (!space.CanStart(WallpaperKind.Video, generateVideo: true)) return false;

    // Pin the checked path through hashing and encoding. A damaged saved
    // recording never authorizes a speculative read of a different file.
    using var input = WallpaperHealthStorage.Open(source);
    if (saved != null) WorkshopMediaFiles.ReadVideo(root, kind, saved, token);
    else
    {
      if (input.Length != item.Length || File.GetLastWriteTime(source) != item.LastWriteTime) return false;
      if (WorkshopOriginalStream.IsLargeVideo(item)) _ = WorkshopOriginalStream.Bind(item, IsTrustedVideoWorkshop);
    }
    WorkshopOriginalStream.CheckContainer(input, ".mp4");
    token.ThrowIfCancellationRequested();
    if (WallpaperVideoEncoder.GetPlaybackInfo(source) is not { } info) return false;
    // Keep the tier identical to the first-frame cache lookup, including
    // any adaptive override that depends on the incoming video's metadata.
    var lowGpu = WallpaperPlaybackSizing.UseReducedSize(playback.Reduced, playback.Adaptive, info.HighMemoryDecode);
    var allowMutedAudio = WallpaperPlaybackSizing.AllowMutedAudio(presentation, lowGpu);
    if (info.HasAudio && !allowMutedAudio) return false;
    var target = WallpaperPlaybackSizing.Choose(info.Size, playback.Viewport, presentation, lowGpu);
    if (target == info.Size) return false;
    var prepared = await WallpaperPlaybackProxy.PrepareAsync(root, source, info.Size, target, allowMutedAudio, token)
      .ConfigureAwait(false);
    using var proxy = prepared.Lease;
    return proxy != null;
  }
}
