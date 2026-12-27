using System.Windows.Threading;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal sealed partial class WallpaperPreviewSurface
{
  private BorderProbeState? _watchingBorders;

  private void StopBorderProbe()
  {
    DetachBorderProbe();
    _content?.BorderProbe.Suspend();
  }

  private void DetachBorderProbe()
  {
    _watchingBorders?.Detach(OnBordersReady);
    _watchingBorders = null;
  }

  private void UpdateBorders()
  {
    if (_content is not { Drawing: { } drawing, RestoreStill: false, Failure: null } content ||
        (HasVideo && !content.Playing)) return;

    // A shared preview can opt into framing while the producer still uses Fill.
    // Only the producer can resume its own clock after a playback pause.
    content.BorderProbe.Resume();
    if (!WallpaperBorders.Enabled(Presentation.Fit) || WallpaperFraming.HasManualCrop(Presentation))
    {
      DetachBorderProbe();
      return;
    }
    if (content.Borders.HasValue || _watchingBorders != null) return;
    if (!HasVideo)
    {
      ApplyBorders(content, WallpaperBorders.Sample(drawing, content.SourceSize).GetValueOrDefault());
      return;
    }

    var probe = content.BorrowedVideo?.BorderProbe ?? content.BorderProbe;
    if ((content.BorrowedVideo?.ReadBorders?.Invoke() ?? probe.Result) is { } ready)
      ApplyBorders(content, ready);
    else if ((content.BorrowedDrawing ?? drawing) is Media.VideoDrawing video)
    {
      _watchingBorders = probe;
      probe.Attach(video, content.SourceSize, OnBordersReady);
    }
  }

  private void OnBordersReady(BorderProbeState probe, WallpaperBorders borders)
  {
    if (!ReferenceEquals(probe, _watchingBorders) || _content is not { } content) return;
    _watchingBorders = null;
    ApplyBorders(content, borders);
  }

  private void ApplyBorders(MediaContent content, WallpaperBorders borders)
  {
    content.Borders = _visual.Borders = borders;
    _visual.InvalidateVisual();
    UpdatePlaybackResolution();
    NotifyFramingChanged();
  }

  // One clock and one decision for the live drawing, including a decoder
  // handover. Releasing the last preview drops its drawing and stops all work.
  internal sealed class BorderProbeState
  {
    private Action<BorderProbeState, WallpaperBorders>? _completed;
    private DispatcherTimer? _timer;
    private WallpaperBorderTimeline? _timeline;
    private Media.VideoDrawing? _drawing;
    private Size _size;
    private bool _suspended;
    internal WallpaperBorders? Result { get; private set; }
    internal bool Running => _timer?.IsEnabled == true;

    internal void Attach(Media.VideoDrawing drawing, Size size, Action<BorderProbeState, WallpaperBorders> completed)
    {
      _completed += completed;
      _drawing = drawing;
      _size = size;
      if (_timer == null)
      {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += SampleFrame;
      }
      if (!_suspended && !Running) _timer.Start();
    }

    internal void Detach(Action<BorderProbeState, WallpaperBorders> completed)
    {
      _completed -= completed;
      if (_completed != null) return;
      _timer?.Stop();
      _drawing = null;
    }

    internal void Suspend()
    {
      _suspended = true;
      _timer?.Stop();
    }

    internal void Resume()
    {
      if (!_suspended) return;
      _suspended = false;
      if (_completed != null) _timer?.Start();
    }

    private void SampleFrame(object? sender, EventArgs args)
    {
      if (sender is not DispatcherTimer timer || !ReferenceEquals(timer, _timer)) return;
      timer.Stop();
      if (_suspended || _completed == null) return;
      WallpaperBorders result = default;
      try
      {
        if (_drawing is { Player: { } player } drawing)
        {
          var duration = player.NaturalDuration;
          _timeline ??= new WallpaperBorderTimeline(duration.HasTimeSpan ? duration.TimeSpan : TimeSpan.Zero);
          var next = _timeline.Observe(player.Position, () => WallpaperBorders.Sample(drawing, _size));
          if (!next.HasValue)
          {
            timer.Interval = _timeline.Delay(player.SpeedRatio);
            if (!_suspended && _completed != null) timer.Start();
            return;
          }
          result = next.Value;
        }
      }
      catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException or
        System.Runtime.InteropServices.COMException)
      {
        // A decoder may stop exposing its clock. Keep the complete picture.
      }
      Result = result;
      var ready = _completed;
      timer.Tick -= SampleFrame;
      _timer = null;
      _completed = null;
      _drawing = null;
      _timeline = null;
      ready?.Invoke(this, result);
    }
  }
}
