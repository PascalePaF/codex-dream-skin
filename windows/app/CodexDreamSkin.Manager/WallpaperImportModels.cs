namespace CodexDreamSkin.Manager;

internal sealed record WallpaperImportProgress(int Completed, int Total, string CurrentName, string Stage);
internal sealed record WallpaperImportFailure(string Name, string Message);
internal sealed record WallpaperImportResult(int ImportedCount, IReadOnlyList<WallpaperImportFailure> Failures, bool Cancelled);

internal sealed record WallpaperImportRequest(WallpaperEngineItem Item, string? TargetGroupId);
internal sealed record WallpaperImportEnqueueResult(int AddedCount, int DuplicateCount);
internal sealed record WallpaperImportQueueSnapshot(
  int PendingCount, int CompletedCount, int FailedCount, int CancelledCount,
  bool IsProcessing, bool IsStopping, bool IsStopped,
  string CurrentName, string Stage, IReadOnlyList<WallpaperImportFailure> Failures)
{
  public bool IsBusy => IsStopping || !IsStopped && (IsProcessing || PendingCount > 0);
  public static WallpaperImportQueueSnapshot Empty { get; } = new(0, 0, 0, 0, false, false, false, "", "", Array.Empty<WallpaperImportFailure>());
}

internal sealed record WallpaperImportSubmission(WallpaperImportEnqueueResult Enqueued, Task<WallpaperImportResult> Completion);

internal interface IWallpaperImportQueue
{
  bool CanEnqueueImports => true;
  WallpaperImportQueueSnapshot ImportQueueStatus { get; }
  event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;
  Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items, CancellationToken cancellationToken = default);
  Task CancelWallpaperImportsAsync();
}
