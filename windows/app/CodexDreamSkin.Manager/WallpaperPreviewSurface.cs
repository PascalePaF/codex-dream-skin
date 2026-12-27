using System.Diagnostics;
using Wpf = System.Windows;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal sealed record SharedWallpaperVideo(WpfMedia.MediaPlayer Player, Size Size, string SourcePath)
{
  internal WpfMedia.VideoDrawing? LiveDrawing { get; init; }
  internal string? CopyPath { get; init; }
  internal Func<PlaybackTimeline>? ReadTiming { get; init; }
  internal PlaybackTimeline Timing => ReadTiming?.Invoke() ?? default;
  internal Func<WallpaperPlaybackDiagnostics?>? ReadDiagnostics { get; init; }
  internal Func<WallpaperBorders?>? ReadBorders { get; init; }
  internal WallpaperPreviewSurface.BorderProbeState? BorderProbe { get; init; }
  internal WallpaperPreviewSurface.PreviewUsers? Users { get; init; }
  internal WallpaperPlaybackDiagnostics? PlaybackDiagnostics => ReadDiagnostics?.Invoke();
  internal WpfMedia.MediaPlayer CurrentPlayer => LiveDrawing?.Player ?? Player;
  internal Size DecodedSize => CurrentPlayer.NaturalVideoWidth > 0 && CurrentPlayer.NaturalVideoHeight > 0 ?
    new(CurrentPlayer.NaturalVideoWidth, CurrentPlayer.NaturalVideoHeight) : Size;
}

// Reusable in the manager and in the native underlay's ElementHost. It owns
// one player, one drawing, and either a disposable cache copy or a validated
// local Workshop video source. Updating
// presentation never reopens the source or resets playback position.
internal sealed partial class WallpaperPreviewSurface : System.Windows.Controls.Grid, IDisposable
{
  private readonly string _cacheRoot;
  private readonly PresentationVisual _visual = new();
  private MediaContent? _content;
  private CancellationTokenSource? _loading;
  private long _sourceRevision;
  private bool _disposed;
  private bool _allowAudio = true;
  private Size _referencePixelSize;

  public WallpaperPreviewSurface() : this(Path.Combine(AppContext.BaseDirectory, "preview-media-cache")) { }
  public WallpaperPreviewSurface(string cacheRoot)
  {
    _cacheRoot = Path.GetFullPath(cacheRoot);
    Background = WpfMedia.Brushes.Black;
    ClipToBounds = true;
    Focusable = false;
    Children.Add(_visual);
  }

  public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
  public string? SourcePath { get; private set; }
  internal Size CompactImageBounds { get; set; }
  internal bool HasVideo => _content?.Player != null || _content?.BorrowedDrawing != null || _content?.Dormant == true;
  internal Size DecodedImageSize => _content?.Drawing is WpfMedia.ImageDrawing { ImageSource: WpfImaging.BitmapSource image }
    ? new Size(image.PixelWidth, image.PixelHeight) : Size.Empty;
  public Size SourcePixelSize => _content?.SourceSize ?? Size.Empty;
  public bool IsReady => !_disposed && _content is { Failure: null, RestoreStill: false };
  internal bool HasRestoreStill => _content?.RestoreStill == true;
  public bool IsPlaying => !_disposed && _content?.Playing == true;
  public Exception? LastFailure { get; private set; }
  public event EventHandler<string>? MediaFailed;
  internal Wpf.FrameworkElement MediaVisual => _visual;
  internal SharedWallpaperVideo? SharePlayingVideo() => _content is { Playing: true, Failure: null, Player: { } player } content && SourcePath is { } path
    ? new SharedWallpaperVideo(player, content.SourceSize, path) {
        LiveDrawing = content.Drawing as WpfMedia.VideoDrawing,
        CopyPath = content.CachePath,
        ReadTiming = () => content.Timing,
        ReadBorders = () => content.Borders ?? content.BorderProbe.Result,
        BorderProbe = content.BorderProbe,
        Users = content.Users,
        ReadDiagnostics = () => ReferenceEquals(content, _content) ? PlaybackDiagnostics : null,
      } : null;
  internal double ActualPlaybackSpeed => _content?.Player?.SpeedRatio ?? Presentation.PlaybackSpeed;
  internal bool ActualIsMuted => _content?.Player?.IsMuted ?? (!_allowAudio || Presentation.IsMuted);

  // The actual wallpaper keeps the default true. A manager preview can set
  // false to prevent duplicate audio without changing the saved IsMuted draft.
  public bool AllowAudio
  {
    get => _allowAudio;
    set
    {
      VerifyAccess();
      _allowAudio = value;
      if (_content?.Player is { } player) ConfigurePlayer(player, Presentation, _content.AudioAllowed, _allowAudio && !_content.IsProxy);
    }
  }

  // A large preview supplies the official client's physical client dimensions.
  // Geometry is evaluated there and then scaled into this preview, including
  // original-size Center/Tile and offsets expressed in target percentages.
  public Size ReferencePixelSize
  {
    get => _referencePixelSize;
    set
    {
      VerifyAccess();
      if (value == _referencePixelSize) return;
      if (value != Size.Empty && (value.Width is < 1 or > 32768 || value.Height is < 1 or > 32768))
        throw new ArgumentOutOfRangeException(nameof(value));
      _referencePixelSize = value;
      _visual.ReferencePixelSize = value;
      _visual.InvalidateVisual();
    }
  }

  // Normalized part of the fully composed wallpaper shown by the preview.
  // Keep effects and video rendering viewport-sized even at maximum zoom.
  internal Wpf.Rect CanvasRegion
  {
    get => _visual.CanvasRegion;
    set
    {
      if (_visual.CanvasRegion == value) return;
      _visual.CanvasRegion = value;
      _visual.InvalidateVisual();
      UpdatePreviewViewport();
    }
  }

  public void SetPresentation(WallpaperPresentation value)
  {
    VerifyAccess();
    ArgumentNullException.ThrowIfNull(value);
    value.Validate();
    // Shader initialization happens before committing the new draft. If the
    // platform cannot provide it, keep the preceding display and report failure.
    if (value == Presentation) return;
    WallpaperImageEffects.ApplyTo(_visual, value);
    var background = WallpaperImageEffects.CanvasBackground(value);
    var brush = new WpfMedia.SolidColorBrush(WpfMedia.Color.FromRgb(background.R, background.G, background.B));
    brush.Freeze(); Background = brush;
    if (_content?.Player is { } player) ConfigurePlayer(player, value, _content.AudioAllowed, _allowAudio && !_content.IsProxy);
    Presentation = value;
    _visual.Presentation = value;
    UpdateBorders();
    NotifyFramingChanged();
    _visual.InvalidateVisual();
    UpdatePlaybackResolution();
  }

  public async Task SetSourceAsync(WallpaperItem? item, WpfMedia.ImageSource? fallback = null,
    CancellationToken token = default, TimeSpan? resumePosition = null)
  {
    VerifyAccess();
    token.ThrowIfCancellationRequested();
    if (item is null) { CloseMedia(); return; }
    if (item.Kind == WallpaperKind.Scene)
    {
      if (!TrySetStaticPreview(fallback)) CloseMedia();
      SourcePath = item.Path;
      return;
    }
    var expectedRevision = _sourceRevision + 1;
    try
    {
      await LoadAsync(item.Path, item.Kind, token, item.OriginalStream, resumePosition ?? _content?.RestorePosition);
      if (!_disposed && _sourceRevision == expectedRevision) Play();
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
      if (_disposed || _sourceRevision != expectedRevision) return;
      if (!TrySetStaticPreview(fallback) && _content?.RestoreStill != true) CloseMedia();
      SourcePath = item.Path;
      LastFailure = exception;
      MediaFailed?.Invoke(this, exception.Message);
    }
  }

  // The native host uses this lower-level operation so preparation failure
  // cannot be mistaken for a successful thumbnail fallback.
  public async Task LoadAsync(string path, WallpaperKind kind, CancellationToken token = default, WorkshopOriginalStream? original = null,
    TimeSpan? resumePosition = null, bool confirmPlayback = false)
  {
    VerifyAccess();
    if (kind is not (WallpaperKind.Image or WallpaperKind.Video))
      throw new InvalidOperationException("场景壁纸需要使用静态预览图。");
    var revision = ++_sourceRevision;
    _loading?.Cancel();
    using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
    _loading = loading;
    var cancellation = loading.Token;
    MediaContent? candidate = null;
    try
    {
      var full = Path.GetFullPath(path);
      SettingsStore.EnsureNoReparsePoints(full);
      if (kind == WallpaperKind.Image)
      {
        var bounds = CompactImageBounds;
        var image = await Task.Run(() => WallpaperItemException.Read(() => WallpaperImageSource.Read(full, bounds, cover: true)), cancellation);
        candidate = MediaContent.FromImage(image.Pixels, image.OriginalSize);
      }
      else
      {
        candidate = new MediaContent();
        string playbackPath;
        if (original is null) playbackPath = candidate.CachePath = await CopyVideoAsync(full, cancellation);
        else
        {
          if (!string.Equals(original.MediaPath, full, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("工坊视频预览路径无效。");
          candidate.OriginalLease = await Task.Run(() => WallpaperItemException.Read(() => original.OpenRead(cancellation)), cancellation);
          playbackPath = full;
        }
        candidate.ValidatedVideoPath = playbackPath;
        var viewport = _playbackViewport;
        var presentation = Presentation;
        var lowGpu = _lowGpuPlayback;
        var adaptive = _adaptivePlayback;
        var cache = _previewPlaybackCache ?? _cacheRoot;
        bool highMemory = false;
        var cached = viewport.IsEmpty && !adaptive ? null : await Task.Run(() =>
          WallpaperPlaybackProxy.FindReady(cache, playbackPath, viewport, presentation, lowGpu, adaptive,
            cancellation, out highMemory), cancellation);
        candidate.HighMemoryDecode = highMemory;
        // The user can change mute or performance mode during the background lookup.
        if (cached is { SourceHasAudio: true } && !CanUseMutedAudio(candidate)) { cached.Lease.Dispose(); cached = null; }
        candidate.PlaybackLease = cached?.Lease;
        // Keep first-frame confirmation inside the same transaction as Open.
        // MediaOpened does not guarantee that the first frames can be decoded.
        async Task OpenCandidateAsync(WallpaperPlaybackProxy.Cached? copy)
        {
          var stage = "open";
          try
          {
            await OpenVideoAsync(candidate, copy?.Lease.Name ?? playbackPath, copy, cancellation);
            if (candidate.Player is { } player && resumePosition is { } position && player.NaturalDuration.HasTimeSpan &&
                position > TimeSpan.Zero && position < player.NaturalDuration.TimeSpan) player.Position = position;
            if (confirmPlayback || _content?.RestoreStill == true)
            {
              stage = "first-frame";
              await ConfirmPlaybackAsync(candidate, cancellation);
            }
          }
          catch (Exception error) when (error is WallpaperVideoException or System.Runtime.InteropServices.COMException)
          {
            cancellation.ThrowIfCancellationRequested();
            if (confirmPlayback) WallpaperVideoException.Record(stage, copy != null, error);
            if (error is WallpaperVideoException) throw;
            throw new WallpaperVideoException("Windows 无法播放此视频。", error);
          }
        }
        try { await OpenCandidateAsync(cached); }
        catch (Exception error) when (cached != null && error is InvalidOperationException or InvalidDataException or IOException or
          NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
          // A verified file can still be rejected by this machine's decoder. Retry the same original.
          candidate.ProxyFailed = true;
          candidate.ProxyReason = "播放副本无法打开，已恢复原片";
        }
        // Opening the decoder is also asynchronous. A stale cached rendition
        // must not be committed after the user requests the original soundtrack.
        if (candidate.ProxyFailed || (cached is { SourceHasAudio: true } && !CanUseMutedAudio(candidate)))
        {
          cancellation.ThrowIfCancellationRequested();
          var failed = candidate.Player;
          candidate.Player = null;
          if (failed != null) ClosePlayer(failed);
          if (candidate.Drawing is WpfMedia.VideoDrawing drawing) drawing.Player = null;
          candidate.PlaybackLease?.Dispose();
          candidate.PlaybackLease = null;
          candidate.Failure = null;
          candidate.Playing = candidate.AudioAllowed = false;
          await OpenCandidateAsync(null);
        }
      }
      cancellation.ThrowIfCancellationRequested();
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (revision != _sourceRevision) throw new OperationCanceledException(cancellation);
      if (candidate.Failure is not null) throw candidate.Failure;
      CancelResolutionChange();
      CancelStandby();
      var previous = _content;
      _content = candidate;
      candidate = null;
      SourcePath = full;
      LastFailure = null;
      _visual.SetSource(_content.Drawing, _content.SourceSize);
      previous?.Dispose();
      StopBorderProbe();
      UpdateBorders();
      NotifyFramingChanged();
    }
    finally
    {
      candidate?.Dispose();
      if (ReferenceEquals(_loading, loading)) _loading = null;
    }
  }

  private async Task OpenVideoAsync(MediaContent video, string path, WallpaperPlaybackProxy.Cached? cached, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var player = DecoderMemory.CreatePlayer();
    video.Player = player;
    var drawing = new WpfMedia.VideoDrawing { Player = player };
    video.Drawing = drawing;
    ConfigurePlayer(player, Presentation, allowAudio: false);
    var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    player.MediaOpened += (_, _) =>
    {
      if (video.Disposed || !ReferenceEquals(video.Player, player)) return;
      try
      {
        video.DecodedSize = new Size(player.NaturalVideoWidth, player.NaturalVideoHeight);
        if (cached != null && (video.DecodedSize != cached.DecodedSize || player.HasAudio || !player.NaturalDuration.HasTimeSpan ||
            !cached.Timing.MatchesCopy(player.NaturalDuration.TimeSpan)))
          throw new InvalidDataException("播放副本的尺寸、音轨或时长与原片不符。");
        video.SourceSize = cached?.SourceSize ?? video.DecodedSize;
        video.Timing = cached?.Timing ?? default;
        video.SourceHasAudio = cached?.SourceHasAudio ?? player.HasAudio;
        NativeWallpaperHost.ValidateSourceSize(video.SourceSize);
        DecoderMemory.Account(player, video.DecodedSize);
        drawing.Rect = new Wpf.Rect(0, 0, video.SourceSize.Width, video.SourceSize.Height);
        opened.TrySetResult();
      }
      catch (Exception error) { Fail(video, error); opened.TrySetException(error); }
    };
    player.MediaFailed += (_, args) =>
    {
      if (video.Disposed || !ReferenceEquals(video.Player, player)) return;
      var failure = new WallpaperVideoException("此视频无法由 Windows 播放，请换一份 MP4 或 WebM 壁纸。", args.ErrorException);
      if (cached != null && ReferenceEquals(video, _content))
      {
        video.ProxyFailed = true;
        video.ProxyReason = "播放副本解码失败，已恢复原片";
        CancelResolutionChange();
        UpdatePlaybackResolution();
      }
      else Fail(video, failure);
      opened.TrySetException(failure);
    };
    player.MediaEnded += (_, _) =>
    {
      if (video.Disposed || !video.Playing || !ReferenceEquals(video.Player, player)) return;
      try { player.Position = TimeSpan.Zero; player.Play(); UpdatePlaybackResolution(); }
      catch (Exception error) { Fail(video, error); }
    };
    player.Open(new Uri(path, UriKind.Absolute));
    try { await opened.Task.WaitAsync(TimeSpan.FromSeconds(12), token); }
    catch (TimeoutException error) { throw new WallpaperVideoException("视频加载超时。", error); }
  }

  internal TimeSpan? BorrowedPosition => _content?.BorrowedDrawing?.Player?.Position;

  internal bool CanFollowClock(SharedWallpaperVideo video)
  {
    if (_content?.Player is not { } independent) return true;
    var difference = (independent.Position - video.CurrentPlayer.Position).Duration();
    var duration = independent.NaturalDuration;
    return difference <= TimeSpan.FromMilliseconds(100) ||
      (duration.HasTimeSpan && (duration.TimeSpan - difference).Duration() <= TimeSpan.FromMilliseconds(100));
  }

  internal void DisplaySharedVideo(SharedWallpaperVideo video)
  {
    VerifyAccess();
    CloseMedia();
    // The wallpaper can hand over to an equivalent window-sized decoder mid-loop.
    // Borrow its live drawing so an already visible preview follows that same frame.
    var live = video.LiveDrawing ?? new WpfMedia.VideoDrawing
      { Player = video.Player, Rect = new Wpf.Rect(0, 0, video.Size.Width, video.Size.Height) };
    var drawing = new WpfMedia.DrawingGroup();
    _content = new MediaContent { BorrowedDrawing = live, BorrowedVideo = video, Drawing = drawing, SourceSize = video.Size };
    if (video.Users is { } users) users.Count++;
    SourcePath = video.SourcePath;
    _visual.SetSource(drawing, video.Size);
    Play();
    NotifyFramingChanged();
  }

  // Updating only the drawing keeps an in-flight full image or video request alive.
  // A thumbnail must never report IsReady or replace the media supplied to the host.
  internal void ShowLoadingCover(WpfMedia.ImageSource? source)
  {
    VerifyAccess();
    if (_disposed || _content != null || source is not WpfImaging.BitmapSource { IsFrozen: true } bitmap) return;
    var size = new Size(bitmap.PixelWidth, bitmap.PixelHeight);
    var drawing = new WpfMedia.ImageDrawing(bitmap, new Wpf.Rect(0, 0, size.Width, size.Height));
    drawing.Freeze();
    _visual.SetSource(drawing, size);
  }

  public bool TrySetStaticPreview(WpfMedia.ImageSource? source)
  {
    VerifyAccess();
    if (source is not WpfImaging.BitmapSource bitmap) return false;
    try
    {
      NativeWallpaperHost.ValidateSourceSize(new Size(bitmap.PixelWidth, bitmap.PixelHeight));
      if (!bitmap.IsFrozen)
      {
        bitmap = bitmap.CloneCurrentValue();
        if (!bitmap.CanFreeze) return false;
        bitmap.Freeze();
      }
      var candidate = MediaContent.FromImage(bitmap);
      CloseMedia();
      _content = candidate;
      _visual.SetSource(candidate.Drawing, candidate.SourceSize);
      UpdateBorders();
      NotifyFramingChanged();
      return true;
    }
    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or NotSupportedException)
    { return false; }
  }

  public Task ConfirmPlaybackAsync(CancellationToken token)
  {
    VerifyAccess();
    ThrowIfFailed();
    return _content?.Player is null ? Task.CompletedTask : ConfirmPlaybackAsync(_content, token);
  }

  private async Task ConfirmPlaybackAsync(MediaContent content, CancellationToken token)
  {
    var player = content.Player!;
    StartPlayback(content, allowAudio: false);
    var clock = Stopwatch.StartNew();
    var previous = player.Position;
    var progressed = TimeSpan.Zero;
    var samples = 0;
    while (clock.Elapsed < TimeSpan.FromSeconds(5))
    {
      await Task.Delay(60, token);
      if (content.Failure is not null) throw content.Failure;
      if (_disposed || content.Disposed) throw new OperationCanceledException(token);
      var current = player.Position;
      if (current > previous) { progressed += current - previous; samples++; }
      previous = current;
      if (samples >= 2 && progressed >= TimeSpan.FromMilliseconds(120 * Presentation.PlaybackSpeed) &&
          clock.Elapsed >= TimeSpan.FromMilliseconds(300)) return;
    }
    throw new WallpaperVideoException("视频未能开始正常播放，原壁纸保持不变。", new TimeoutException());
  }

  public void Play()
  {
    VerifyAccess();
    ThrowIfFailed();
    StopStandbyTimer();
    if (_content is { Dormant: true } sleeping)
    {
      if (_wake == null) Wake(sleeping);
      return;
    }
    if (_content is { } content && (!content.Playing || !content.AudioAllowed)) StartPlayback(content, allowAudio: true);
    UpdateBorders();
    UpdatePlaybackResolution();
  }

  public void Pause()
  {
    VerifyAccess();
    if (_wake != null) CancelStandby();
    if (_content is not { } content || !content.Playing) return;
    StopBorderProbe();
    CancelResolutionChange();
    content.Player?.Pause();
    if (content.BorrowedDrawing != null && content.Drawing is WpfMedia.DrawingGroup shared) shared.Children.Clear();
    content.Playing = false;
    content.AudioAllowed = false;
    if (content.Player is not null) content.Player.IsMuted = true;
  }

  // A hidden manager needs no live player or full-resolution texture. Keep
  // only the wallpaper artwork; the official-window miniature is a separate
  // compositor layer and is never read here.
  internal void SuspendToStill(WpfMedia.ImageSource? cover)
  {
    VerifyAccess();
    var natural = SourcePixelSize;
    var borders = _content?.Borders;
    var player = _content?.Player ?? _content?.BorrowedDrawing?.Player;
    var position = player?.Position ?? _content?.RestorePosition;
    var image = (_content?.Drawing as WpfMedia.ImageDrawing)?.ImageSource as WpfImaging.BitmapSource;
    const int limit = WallpaperThumbnailCache.PixelLimit;
    if (image != null && Math.Max(image.PixelWidth, image.PixelHeight) > limit) image = null;
    if (image is null && !natural.IsEmpty && (player is null || player.NaturalVideoWidth > 0) &&
        (_content?.BorrowedDrawing ?? _content?.Drawing) is { } drawing)
    {
      try
      {
        var scale = Math.Min(1, (double)limit / Math.Max(natural.Width, natural.Height));
        var width = Math.Max(1, (int)Math.Round(natural.Width * scale));
        var height = Math.Max(1, (int)Math.Round(natural.Height * scale));
        var visual = new WpfMedia.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
          dc.PushTransform(new WpfMedia.ScaleTransform((double)width / natural.Width, (double)height / natural.Height));
          dc.DrawDrawing(drawing);
          dc.Pop();
        }
        var frame = new WpfImaging.RenderTargetBitmap(width, height, 96, 96, WpfMedia.PixelFormats.Pbgra32);
        frame.Render(visual);
        frame.Freeze();
        if (player is null || HasVideoPixels(frame)) image = frame;
      }
      catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException or
        System.Runtime.InteropServices.COMException) { }
    }
    if (image is null && cover is WpfImaging.BitmapSource { IsFrozen: true } thumbnail &&
        Math.Max(thumbnail.PixelWidth, thumbnail.PixelHeight) <= limit) image = thumbnail;
    CloseMedia();
    if (image is null) return;
    var size = new Size(image.PixelWidth, image.PixelHeight);
    // Some Workshop covers are square even for a widescreen movie.
    // Use natural-size placement only when the cover has the source's aspect.
    if (!natural.IsEmpty && Math.Abs((double)size.Width / size.Height * natural.Height / natural.Width - 1) < .02)
      size = natural;
    _content = MediaContent.FromImage(image, size);
    _content.RestoreStill = true;
    _content.RestorePosition = position;
    _visual.SetSource(_content.Drawing, size);
    if (size == natural && borders.HasValue)
    {
      _content.Borders = borders;
      _visual.Borders = borders.Value;
    }
  }

  private static bool HasVideoPixels(WpfImaging.BitmapSource frame)
  {
    // An opened player can still yield a fully transparent WPF drawing.
    // An opaque black movie frame is a valid frame.
    var scanline = new byte[frame.PixelWidth * 4];
    frame.CopyPixels(new Wpf.Int32Rect(0, frame.PixelHeight / 2, frame.PixelWidth, 1), scanline, scanline.Length, 0);
    for (var i = 3; i < scanline.Length; i += 4)
      if (scanline[i] != 0) return true;
    return false;
  }

  public void CloseMedia()
  {
    Dispatcher.VerifyAccess();
    ++_sourceRevision;
    CancelStandby();
    StopBorderProbe();
    CancelResolutionChange();
    _loading?.Cancel();
    _loading = null;
    _visual.SetSource(null, Size.Empty);
    _content?.Dispose();
    _content = null;
    SourcePath = null;
    LastFailure = null;
    NotifyFramingChanged();
  }

  public void Dispose()
  {
    if (_disposed) return;
    CloseMedia();
    _disposed = true;
    _visual.Effect = null;
    Children.Clear();
  }

  public void ThrowIfFailed()
  {
    if (LastFailure is not null || _content?.Failure is not null)
      throw LastFailure as WallpaperVideoException ?? _content?.Failure as WallpaperVideoException ??
        new InvalidOperationException("壁纸媒体播放失败。", LastFailure ?? _content!.Failure);
  }

  private new void VerifyAccess()
  {
    Dispatcher.VerifyAccess();
    ObjectDisposedException.ThrowIf(_disposed, this);
  }

  private void StartPlayback(MediaContent content, bool allowAudio)
  {
    content.AudioAllowed = allowAudio;
    if (content.BorrowedDrawing is { } borrowed && content.Drawing is WpfMedia.DrawingGroup shared &&
        shared.Children.Count == 0) shared.Children.Add(borrowed);
    if (content.Player is not null)
    {
      ConfigurePlayer(content.Player, Presentation, allowAudio, _allowAudio && !content.IsProxy);
      if (!content.Playing && !(content.ProxyFailed && content.DecodedSize != content.SourceSize)) content.Player.Play();
    }
    content.Playing = true;
  }

  internal static void ConfigurePlayer(WpfMedia.MediaPlayer player, WallpaperPresentation presentation,
    bool allowAudio, bool surfaceAllowsAudio = true)
  {
    player.SpeedRatio = presentation.PlaybackSpeed;
    player.IsMuted = !allowAudio || !surfaceAllowsAudio || presentation.IsMuted;
    player.Volume = 1;
  }

  private void Fail(MediaContent content, Exception exception)
  {
    if (_disposed || content.Disposed) return;
    content.Failure ??= exception;
    if (!ReferenceEquals(content, _content)) return;
    StopBorderProbe();
    LastFailure = content.Failure;
    NotifyFramingChanged();
    MediaFailed?.Invoke(this, content.Failure.Message);
  }

  private async Task<string> CopyVideoAsync(string path, CancellationToken token)
  {
    if (_cacheRoot.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("视频缓存必须位于本机磁盘。");
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    Directory.CreateDirectory(_cacheRoot);
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    var extension = Path.GetExtension(path).ToLowerInvariant();
    if (extension is not (".mp4" or ".webm")) throw new InvalidOperationException("视频只支持 MP4 和 WebM。");
    var destination = Path.Combine(_cacheRoot, "wallpaper-" + Guid.NewGuid().ToString("N") + extension);
    try
    {
      await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
      if (source.Length is < 1 or > 128L * 1024 * 1024) throw new InvalidDataException("视频必须为非空文件且不能超过 128 MB。");
      await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 65536, FileOptions.Asynchronous);
      var buffer = new byte[65536];
      long total = 0;
      int count;
      while ((count = await source.ReadAsync(buffer, token)) > 0)
      {
        total += count;
        if (total > 128L * 1024 * 1024) throw new InvalidDataException("视频超过 128 MB，已停止加载。");
        await output.WriteAsync(buffer.AsMemory(0, count), token);
      }
      return destination;
    }
    catch { DeleteCache(destination); throw; }
  }

  private static void DeleteCache(string path)
  {
    void Delete()
    {
      SettingsStore.EnsureNoReparsePoints(path);
      File.Delete(path);
    }
    try { Delete(); }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      _ = Task.Run(async () =>
      {
        for (var attempt = 0; attempt < 5; attempt++)
        {
          await Task.Delay(250);
          try { Delete(); return; }
          catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
      });
    }
  }

  private sealed class MediaContent : IDisposable
  {
    public WpfMedia.MediaPlayer? Player;
    public WpfMedia.VideoDrawing? BorrowedDrawing;
    public SharedWallpaperVideo? BorrowedVideo;
    public WpfMedia.Drawing? Drawing;
    public Size SourceSize, DecodedSize;
    public PlaybackTimeline Timing;
    public WallpaperBorders? Borders;
    public readonly BorderProbeState BorderProbe = new();
    public readonly PreviewUsers Users = new();
    public bool Dormant;
    public string? CachePath, ValidatedVideoPath;
    public bool ProxyFailed, SourceHasAudio, HighMemoryDecode;
    public string ProxyReason = "";
    public bool IsProxy => PlaybackLease is not null;
    public FileStream? OriginalLease, PlaybackLease;
    public TimeSpan? RestorePosition;
    public Exception? Failure;
    public bool Disposed, Playing, AudioAllowed, RestoreStill;
    public static MediaContent FromImage(WpfImaging.BitmapSource source, Size? original = null)
    {
      var size = original ?? new Size(source.PixelWidth, source.PixelHeight);
      return new MediaContent { SourceSize = size, Drawing = new WpfMedia.ImageDrawing(source, new Wpf.Rect(0, 0, size.Width, size.Height)) };
    }
    public void Dispose()
    {
      if (Disposed) return;
      Disposed = true;
      BorderProbe.Suspend();
      try { Player?.Close(); }
      catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
      if (Drawing is WpfMedia.VideoDrawing video) video.Player = null;
      if (Drawing is WpfMedia.ImageDrawing image) image.ImageSource = null;
      Player = null;
      if (BorrowedDrawing != null && Drawing is WpfMedia.DrawingGroup shared) shared.Children.Clear();
      BorrowedDrawing = null;
      if (BorrowedVideo?.Users is { } users) users.Count--;
      BorrowedVideo = null;
      Drawing = null;
      PlaybackLease?.Dispose();
      PlaybackLease = null;
      OriginalLease?.Dispose();
      OriginalLease = null;
      if (CachePath is not null) DeleteCache(CachePath);
      CachePath = null;
    }
  }

  private sealed class PresentationVisual : Wpf.FrameworkElement
  {
    private WpfMedia.Drawing? _drawing;
    private Size _sourceSize;
    internal WallpaperBorders Borders { get; set; }
    public WallpaperPresentation Presentation { get; set; } = WallpaperPresentation.Default;
    public Size ReferencePixelSize { get; set; }
    internal Wpf.Rect CanvasRegion { get; set; } = Wpf.Rect.Empty;
    public PresentationVisual()
    {
      IsHitTestVisible = false;
      Focusable = false;
      ClipToBounds = true;
      SnapsToDevicePixels = true;
      UseLayoutRounding = true;
    }
    public void SetSource(WpfMedia.Drawing? drawing, Size size)
    { _drawing = drawing; _sourceSize = size; Borders = default; InvalidateVisual(); }
    protected override void OnRender(WpfMedia.DrawingContext context)
    {
      base.OnRender(context);
      if (_drawing is null || _sourceSize.IsEmpty || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
      var dpi = WpfMedia.VisualTreeHelper.GetDpi(this);
      var reference = ReferencePixelSize.IsEmpty
        ? new Size((int)Math.Round(RenderSize.Width * dpi.DpiScaleX), (int)Math.Round(RenderSize.Height * dpi.DpiScaleY))
        : ReferencePixelSize;
      if (reference.Width < 1 || reference.Height < 1) return;
      WpfMedia.RenderOptions.SetBitmapScalingMode(this,
        (Presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile) && Presentation.ZoomPercent == 100
          ? WpfMedia.BitmapScalingMode.NearestNeighbor : WpfMedia.BitmapScalingMode.HighQuality);
      var region = CanvasRegion;
      var entireWidth = region.IsEmpty ? RenderSize.Width : RenderSize.Width / region.Width;
      var entireHeight = region.IsEmpty ? RenderSize.Height : RenderSize.Height / region.Height;
      var brush = NativeWallpaperHost.CreatePresentationBrush(_drawing, _sourceSize, reference, Presentation,
        reference.Width / entireWidth, reference.Height / entireHeight, Borders);
      if (!region.IsEmpty)
      {
        var viewport = brush.Viewport;
        viewport.Offset(-region.X * entireWidth, -region.Y * entireHeight);
        brush.Viewport = viewport;
      }
      context.DrawRectangle(brush, null, new Wpf.Rect(RenderSize));
    }
    protected override void OnRenderSizeChanged(Wpf.SizeChangedInfo info)
    { base.OnRenderSizeChanged(info); InvalidateVisual(); }
    protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
    { base.OnDpiChanged(oldDpi, newDpi); InvalidateVisual(); }
  }
}
