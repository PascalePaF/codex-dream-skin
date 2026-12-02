namespace CodexDreamSkin.Manager;

internal sealed record WallpaperImportProgress(int Completed, int Total, string CurrentName, string Stage);
internal sealed record WallpaperImportFailure(string Name, string Message);
internal sealed record WallpaperImportResult(int ImportedCount, IReadOnlyList<WallpaperImportFailure> Failures, bool Cancelled);
