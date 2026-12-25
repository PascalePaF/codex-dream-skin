namespace CodexDreamSkin.Manager;

// Visibility, palette and DPI must stay live, even when the formatted rows are unchanged.
internal sealed class StatusbarDashboardCache
{
  private StatusbarSample? _sample;
  private (int Route, bool Token, bool Text, bool Total, bool Cache) _key;
  private StatusbarDashboard? _dashboard;
  private string? _priceSource;
  internal string? PriceSource
  {
    set { if (value != _priceSource) { _priceSource = value; Clear(); } }
  }

  internal StatusbarDashboard Get(StatusbarSample sample, CodexStatusbarPreferences options, int route)
  {
    var key = (route, options.FirstToken, options.FirstText, options.Total, options.Cache);
    if (_dashboard == null || _key != key || _sample != sample)
    {
      _dashboard = StatusbarDashboard.From(sample, options, _priceSource);
      _sample = sample;
      _key = key;
    }
    return _dashboard;
  }

  internal void Clear() { _sample = null; _dashboard = null; }
}
