namespace CodexDreamSkin.Manager;

// Only the player may turn a failure into a skippable item. Window, access,
// validation, cancellation and settings errors retain their existing behavior.
internal sealed class WallpaperVideoException(string message, Exception? cause = null)
  : InvalidOperationException(message, cause)
{
  private static long _lastLog;

  internal static void Record(string stage, bool proxy, Exception error)
  {
    // Record only the error category, never the exception text, media name or
    // path. Bound log traffic if Windows' media service remains unavailable.
    var now = Environment.TickCount64;
    var previous = Interlocked.Read(ref _lastLog);
    if (previous != 0 && now - previous < 1000) return;
    Interlocked.Exchange(ref _lastLog, now);
    var cause = error.GetBaseException();
    Program.AppendErrorLog(new InvalidOperationException(
      $"Wallpaper video {stage} ({(proxy ? "proxy" : "original")}): {cause.GetType().Name} 0x{cause.HResult:X8}"));
  }
}

internal sealed record WallpaperVideoFailure(long Generation, bool PausedByFailure);
