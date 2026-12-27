namespace CodexDreamSkin.Manager;

// Measured in playing seconds. Read the running player's clock without
// seeking, changing its speed, opening another decoder or retaining frames.
internal sealed class WallpaperBorderTimeline
{
  private const int EarlyIntervals = 6;
  private static readonly double[] Later = [.12, .25, .40, .53, .65, .73, .81, .87, .92, .96];
  internal static int SampleLimit => EarlyIntervals + 1 + Later.Length;
  private readonly double _duration, _window, _early;
  private double? _lastPosition;
  private double _elapsed;
  private int _checks, _stalled, _attempts, _valid, _lastValid;
  private Vote _left, _right, _top, _bottom;

  internal WallpaperBorderTimeline(TimeSpan duration)
  {
    _duration = duration.TotalSeconds;
    _window = _duration > 0 ? Math.Clamp(_duration, 1.6, 90) : 30;
    _early = Math.Min(4, _window * .3);
  }

  private double Target => _attempts <= EarlyIntervals ? _early * _attempts / EarlyIntervals :
    _early + (_window - _early) * Later[_attempts - EarlyIntervals - 1];

  internal TimeSpan Delay(double speed) =>
    TimeSpan.FromSeconds(_stalled > 0 ? .25 : Math.Max(.08, (Target - _elapsed) / Math.Clamp(speed, .25, 3)));

  // null means another sample is needed. An empty value is a final decision
  // to retain the whole picture, including a clock that never progresses.
  internal WallpaperBorders? Observe(TimeSpan position, Func<WallpaperBorders?> sample)
  {
    if (++_checks > SampleLimit * 3) return default(WallpaperBorders);
    var now = position.TotalSeconds;
    if (_lastPosition is { } last)
    {
      var progress = now - last;
      // Ignore small clock regressions during a decoder handover. A large
      // backwards jump near the end of a loop represents elapsed playback.
      if (_duration > 0 && progress < -_duration / 2) progress += _duration;
      _lastPosition = now;
      if (progress <= 0) return ++_stalled >= 8 ? default(WallpaperBorders) : null;
      _stalled = 0;
      _elapsed += progress;
      if (_elapsed + .015 < Target) return null;
    }
    else _lastPosition = now;

    _attempts++;
    if (sample() is { } borders)
    {
      _valid++;
      _lastValid = _attempts;
      _left.Add(borders.Left);
      _right.Add(borders.Right);
      _top.Add(borders.Top);
      _bottom.Add(borders.Bottom);
    }
    // Only a repeated positive can finish early. Keep sampling past an
    // opening title, a black fade and a first frame with no padding.
    if (_attempts <= EarlyIntervals) return null;
    var decision = new WallpaperBorders(_left.Result(_valid), _right.Result(_valid),
      _top.Result(_valid), _bottom.Result(_valid));
    if (_attempts == SampleLimit) return _lastValid > EarlyIntervals ? decision : default(WallpaperBorders);
    return _valid >= 5 && _lastValid == _attempts && decision != default ? decision : null;
  }

  // A title may be full-frame. Once a strip appears, protect any subsequent
  // content on that edge (e.g. subtitles), independently of the other edges.
  private struct Vote
  {
    private int _min, _max, _count;

    internal void Add(int width)
    {
      if (_count == 0 && width == 0) return;
      _min = _count == 0 ? width : Math.Min(_min, width);
      _max = Math.Max(_max, width);
      _count++;
    }

    internal readonly int Result(int valid) =>
      _count >= 3 && 3 * _count >= 2 * valid && _max - _min <= 1 ? _min : 0;
  }
}
