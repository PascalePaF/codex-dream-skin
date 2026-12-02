namespace CodexDreamSkin.Manager;

public enum WallpaperApplyState { Idle, Applying, Succeeded, Failed, Cancelled }

// Milestones describe completed work, not elapsed-time guesses. The view may
// animate between them; only the caller's successful return can reach 100.
internal readonly record struct WallpaperApplyProgress(double Value, string Message);

internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
  public void Report(T value) => report(value);
}
