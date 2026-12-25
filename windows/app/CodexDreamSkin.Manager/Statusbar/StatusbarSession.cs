namespace CodexDreamSkin.Manager;

internal interface IStatusbarSurface : IDisposable
{
  void Update(CodexStatusbarPreferences options);
  void SetPrices(StatusbarPriceCatalog catalog, string? source);
}

internal interface IStatusbarPrices : IDisposable
{
  StatusbarPriceCatalog Catalog { get; }
  string DetailSource { get; }
  string Label { get; }
  bool Busy { get; }
  Task RefreshAsync(bool force = false);
}

internal sealed record StatusbarDisplay(string State, string Summary, StatusbarPreviewReading Preview,
  string PriceLabel, bool CanRefresh)
{
  internal static readonly StatusbarDisplay Off = new("已关闭", "", StatusbarPreviewReading.Example,
    "开启状态栏后，每天自动核对一次 OpenAI 公开价格。", false);
}

// A single enable interval owns the conversation reader, overlay and pricing
// timer. All callbacks are delivered on the owning dispatcher. A late event
// from a closed interval cannot overwrite the next conversation or price.
internal sealed class StatusbarSession(
  Func<Action<string, string, StatusbarPreviewReading>, IStatusbarSurface> createSurface,
  Func<Action, IStatusbarPrices> createPrices, Action<StatusbarDisplay> changed) : IDisposable
{
  private IStatusbarSurface? _surface;
  private IStatusbarPrices? _prices;
  private StatusbarDisplay _display = StatusbarDisplay.Off;
  private long _generation;
  private bool _disposed;

  internal void Update(CodexStatusbarPreferences options)
  {
    if (_disposed) return;
    if (!options.Enabled)
    {
      Stop();
      Publish(StatusbarDisplay.Off);
      return;
    }
    if (_surface is not null) { _surface.Update(options); return; }

    var generation = ++_generation;
    try
    {
      _surface = createSurface((state, summary, preview) =>
      {
        if (generation == _generation)
          Publish(_display with { State = state, Summary = summary, Preview = preview });
      });
      _prices = createPrices(() =>
      {
        if (generation != _generation || _prices is not { } prices) return;
        _surface?.SetPrices(prices.Catalog, prices.DetailSource);
        Publish(_display with { PriceLabel = prices.Label, CanRefresh = !prices.Busy });
      });
      _surface.Update(options);
      if (generation == _generation) _ = _prices.RefreshAsync();
    }
    catch
    {
      if (generation == _generation) Stop();
      throw;
    }
  }

  internal void RefreshPrices() => _ = _prices?.RefreshAsync(force: true);

  private void Publish(StatusbarDisplay display)
  {
    if (_display == display || _disposed) return;
    _display = display;
    changed(display);
  }

  private void Stop()
  {
    _generation++;
    var prices = _prices; _prices = null;
    var surface = _surface; _surface = null;
    try { prices?.Dispose(); }
    finally { surface?.Dispose(); }
  }

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true;
    Stop();
  }
}
