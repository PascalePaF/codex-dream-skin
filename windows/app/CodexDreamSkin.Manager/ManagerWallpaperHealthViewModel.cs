namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private ManagerWallpaperHealth? _wallpaperHealth;
  public ManagerWallpaperHealth Health => _wallpaperHealth ??= new(this);

  internal sealed class ManagerWallpaperHealth(ManagerViewModel owner) : ObservableState
  {
    public sealed record Choice(WallpaperHealthFilter Key, string Label);
    public IReadOnlyList<Choice> Choices { get; } =
    [
      new(WallpaperHealthFilter.Problems, "需关注"), new(WallpaperHealthFilter.All, "全部壁纸"),
      new(WallpaperHealthFilter.Remaining, "仅剩成品"), new(WallpaperHealthFilter.Missing, "有缺失"),
      new(WallpaperHealthFilter.Invalid, "校验异常"), new(WallpaperHealthFilter.Blank, "疑似空黑"),
      new(WallpaperHealthFilter.Unknown, "未核实"), new(WallpaperHealthFilter.Pending, "待生成"),
      new(WallpaperHealthFilter.Exportable, "可导出")
    ];
    private CancellationTokenSource? _running;
    private WallpaperHealthFilter _filter;
    private string _query = "";
    private string _status = "";
    private WallpaperHealthRow? _selected;
    private WallpaperHealthProgress _progress;
    internal WallpaperHealthReport? Report { get; private set; }
    public bool HasReport => Report != null;
    public bool Busy => _running != null;
    public bool CanBackup => Report?.Remaining > 0;
    public bool CanExport => Selected?.Exportable == true;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Summary => Report is { } report ? $"{report.CompletedAt:HH:mm} 检查 · {report.Summary}" : "";
    public double Percent => _progress.Percent;
    public bool Indeterminate => _progress.Total == 0;
    public IReadOnlyList<WallpaperHealthRow> Rows { get; private set; } = [];
    public string ResultCount => Rows.Count == 0 ? "无匹配项" : $"{Rows.Count} 项";
    public WallpaperHealthRow? Selected
    {
      get => _selected;
      set { if (Set(ref _selected, value)) Changed(nameof(CanExport)); }
    }
    public WallpaperHealthFilter Filter
    {
      get => _filter;
      set { if (Set(ref _filter, value)) ApplyFilter(); }
    }
    public string Query
    {
      get => _query;
      set { if (Set(ref _query, value ?? "")) ApplyFilter(); }
    }

    private void ApplyFilter()
    {
      var query = _query.Trim();
      Rows = Report?.Rows.Where(row => row.Matches(_filter) && (query.Length == 0 ||
        row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        row.Groups.Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToArray() ?? [];
      Changed(nameof(Rows)); Changed(nameof(ResultCount));
      Selected = Rows.FirstOrDefault();
    }

    internal void Cancel() => _running?.Cancel();

    internal Task CheckAsync() => RunAsync(async (progress, token) =>
    {
      var snapshot = owner.CloneSettings();
      var cache = owner.CacheDirectory;
      var check = await Task.Run(() => new WallpaperHealthCheck(cache, snapshot, token)
        .ScanAsync(owner._loadPlaylistLibrary, owner._service.WorkshopContentRoots, progress), token);
      token.ThrowIfCancellationRequested();
      Report = check;
      _filter = check.Problems > 0 ? WallpaperHealthFilter.Problems : WallpaperHealthFilter.All;
      _query = "";
      Changed(nameof(Filter)); Changed(nameof(Query)); Changed(nameof(Summary));
      Changed(nameof(HasReport)); Changed(nameof(CanBackup)); ApplyFilter();
      Status = "";
    });

    internal Task ExportAsync(WallpaperHealthExport mode, Func<string?> pick) => RunAsync(async (progress, token) =>
    {
      if (Report is not { } report || (mode == WallpaperHealthExport.Selected && !CanExport) ||
          (mode == WallpaperHealthExport.Remaining && !CanBackup)) return;
      var selected = Selected;
      var cache = owner.CacheDirectory;
      if (pick() is not { } directory) return;
      token.ThrowIfCancellationRequested();
      Status = mode == WallpaperHealthExport.Report ? "正在保存匿名简报…" : "正在复核并复制成品…";
      var result = await Task.Run(() => WallpaperHealthBackup.Write(cache, directory, report, mode, selected, progress, token), token);
      Status = mode == WallpaperHealthExport.Report ? "已保存匿名简报，未包含名称和路径。" :
        result.Failed == 0 ? $"已备份 {result.Saved} 个文件，未覆盖已有文件。" :
          $"已备份 {result.Saved} 个文件，另有 {result.Failed} 个未保存。请重新检查来源、可用空间和目录权限。";
    });

    private async Task RunAsync(Func<IProgress<WallpaperHealthProgress>, CancellationToken, Task> action)
    {
      if (Busy || owner._disposed || !owner.CanManageCache) return;
      using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(owner._lifetime.Token);
      _running = cancellation;
      // Reuse the existing cache lease: updates refuse to reserve it, imports
      // wait, and shutdown cancels the operation then awaits its completion.
      owner.SetCacheBusy(true);
      try
      {
        Changed(nameof(Busy)); Status = ""; SetProgress(default);
        var progress = new Progress<WallpaperHealthProgress>(value =>
        {
          if (_running != cancellation || cancellation.IsCancellationRequested) return;
          SetProgress(value);
          Status = value.Total > 0 ? $"{value.Stage}  {value.Completed} / {value.Total}" : value.Stage;
        });
        await action(progress, cancellation.Token);
      }
      catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
      { Status = HasReport ? "已取消，保留上次清单和已完成的文件。" : "检查已取消。"; }
      catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException or
        System.Text.Json.JsonException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
      { Status = "操作未完成。请检查本地目录及权限，备份时避开工坊、缓存和目录链接。"; }
      finally
      {
        _running = null;
        owner.SetCacheBusy(false);
        Changed(nameof(Busy));
      }
    }

    private void SetProgress(WallpaperHealthProgress progress)
    {
      _progress = progress;
      Changed(nameof(Percent)); Changed(nameof(Indeterminate));
    }
  }
}
