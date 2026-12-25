using System.Net.Http;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

// Lives on the manager dispatcher, independent of polling the foreground conversation.
internal sealed class StatusbarPriceSync : IDisposable
{
  private readonly StatusbarPriceFeed _feed;
  private readonly Action _changed;
  private readonly DispatcherTimer _timer = new();
  private readonly CancellationTokenSource _stop = new();
  private StatusbarPriceSnapshot? _snapshot;
  private bool _disposed;
  internal StatusbarPriceCatalog Catalog { get; private set; } = StatusbarPriceCatalog.Bundled;
  internal bool Busy { get; private set; }
  internal string Label { get; private set; } = "";
  internal string DetailSource { get; private set; } = "内置 · 2026-12-12";

  internal StatusbarPriceSync(StatusbarPriceFeed feed, Action changed)
  {
    _feed = feed;
    _changed = changed;
    _timer.Tick += OnDue;
  }

  private void OnDue(object? sender, EventArgs args) => _ = RefreshAsync();

  private void Accept(StatusbarPriceSnapshot snapshot)
  {
    _snapshot = snapshot;
    DetailSource = $"核对于 {snapshot.CheckedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
    if (!Catalog.SameRates(snapshot.Catalog)) Catalog = snapshot.Catalog;
  }

  internal async Task RefreshAsync(bool force = false)
  {
    if (_disposed || Busy) return;
    _timer.Stop();
    Busy = true;
    Label = "正在核对 OpenAI 公开价格…";
    _changed();
    var token = _stop.Token;
    bool failed = false;
    try
    {
      if (_snapshot == null && await Task.Run(_feed.Load, token) is { } saved)
      {
        if (_disposed) return;
        Accept(saved);
        _changed();
      }
      if (force || _snapshot == null || _feed.UtcNow() >= _snapshot.CheckedUtc.AddDays(1))
      {
        var live = await Task.Run(() => _feed.FetchAsync(token), token);
        if (!_disposed) Accept(live);
      }
    }
    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
      InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or FormatException)
    {
      failed = true;
    }
    finally
    {
      Busy = false;
      if (!_disposed)
      {
        string source = _snapshot == null ? "内置价格 · 2026-12-12" :
          $"上次核对 {_snapshot.CheckedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        if (failed) DetailSource = _snapshot == null ? "更新失败 · 内置价" :
          $"更新失败 · 沿用 {_snapshot.CheckedUtc.ToLocalTime():yyyy-MM-dd}";
        Label = failed ? $"更新失败 · {source} · 1 小时后重试" :
          $"{source} · {Catalog.ModelCount} 个模型 · " + (_snapshot?.Persisted == true ? "每天自动更新" : "本次未写入缓存");
        var remaining = failed || _snapshot == null ? TimeSpan.FromHours(1) :
          _snapshot.CheckedUtc.AddDays(1) - _feed.UtcNow();
        _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(remaining.TotalSeconds, 1, 86400));
        _timer.Start();
        _changed();
      }
    }
  }

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true;
    _timer.Stop();
    _timer.Tick -= OnDue;
    _stop.Cancel();
    _feed.Dispose();
    _stop.Dispose();
  }
}
