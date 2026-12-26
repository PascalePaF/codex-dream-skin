using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private StatusbarSession? _codexStatusbar;
  private StatusbarDisplay _statusbarDisplay = StatusbarDisplay.Off;
  private CodexStatusbarPreferences StatusbarOptions => _settings.CodexStatusbar ?? new();
  public string StatusbarPriceLabel => _statusbarDisplay.PriceLabel;
  public bool CanRefreshStatusbarPrices => _statusbarDisplay.CanRefresh;
  internal void RefreshStatusbarPrices() => _codexStatusbar?.RefreshPrices();
  public string StatusbarState => _codexStatusbar == null && StatusbarEnabled ? "等待 Codex 窗口" : _statusbarDisplay.State;
  public string StatusbarSummary => _statusbarDisplay.Summary;
  public StatusbarPreviewReading StatusbarPreview => _statusbarDisplay.Preview;
  public StatusbarAppearance StatusbarAppearance => StatusbarOptions.Appearance;
  public bool ShowStatusbarOffer => _settings.StatusbarPromptPending && !StatusbarEnabled;

  internal void AnswerStatusbarOffer(bool enable)
  {
    if (ShowStatusbarOffer) StatusbarEnabled = enable;
  }

  internal void UpdateStatusbarStyle(StatusbarChip chip, StatusbarMetricStyle style) =>
    SetStatusbar(StatusbarOptions with { Appearance = StatusbarAppearance.With(chip, style) }, nameof(StatusbarAppearance));

  public bool StatusbarEnabled
  {
    get => StatusbarOptions.Enabled;
    set => SetStatusbar(StatusbarOptions with { Enabled = value });
  }
  public bool StatusbarTransparentBackground
  {
    get => StatusbarOptions.TransparentBackground;
    set => SetStatusbar(StatusbarOptions with { TransparentBackground = value });
  }
  public bool StatusbarFirstToken
  {
    get => StatusbarOptions.FirstToken;
    set => SetStatusbar(StatusbarOptions with { FirstToken = value });
  }
  public bool StatusbarFirstText
  {
    get => StatusbarOptions.FirstText;
    set => SetStatusbar(StatusbarOptions with { FirstText = value });
  }
  public bool StatusbarTotal
  {
    get => StatusbarOptions.Total;
    set => SetStatusbar(StatusbarOptions with { Total = value });
  }
  public bool StatusbarCache
  {
    get => StatusbarOptions.Cache;
    set => SetStatusbar(StatusbarOptions with { Cache = value });
  }

  internal void InitializeCodexStatusbar()
  {
    if (_disposed || _codexStatusbar != null) return;
    _codexStatusbar = new(
      changed => new CodexStatusbarRuntime(Dispatcher.CurrentDispatcher, changed),
      changed => new StatusbarPriceSync(new StatusbarPriceFeed(Path.Combine(_service.NativeDataRoot, "statusbar-pricing.json")), changed),
      UpdateStatusbarDisplay);
    _codexStatusbar.Update(LiveStatusbarOptions);
  }

  private void UpdateStatusbarDisplay(StatusbarDisplay display)
  {
    var previous = _statusbarDisplay;
    _statusbarDisplay = display;
    if (display.State != previous.State) Changed(nameof(StatusbarState));
    if (display.Summary != previous.Summary) Changed(nameof(StatusbarSummary));
    if (display.Preview != previous.Preview) Changed(nameof(StatusbarPreview));
    if (display.PriceLabel != previous.PriceLabel) Changed(nameof(StatusbarPriceLabel));
    if (display.CanRefresh != previous.CanRefresh) Changed(nameof(CanRefreshStatusbarPrices));
  }

  private void SetStatusbar(CodexStatusbarPreferences next, [CallerMemberName] string property = "")
  {
    if (_disposed) return;
    bool decision = property == nameof(StatusbarEnabled) && _settings.StatusbarPromptPending;
    if (StatusbarOptions == next && !decision) return;
    try
    {
      SaveSettings(settings =>
      {
        settings.CodexStatusbar = next;
        if (decision) settings.StatusbarPromptPending = false;
      }, invalidatePlaylist: false);
      Changed(property);
      if (decision) Changed(nameof(ShowStatusbarOffer));
      _codexStatusbar?.Update(LiveStatusbarOptions);
      Changed(nameof(LiveStatusbarAppearance));
      if (_codexStatusbar is null && property == nameof(StatusbarEnabled)) Changed(nameof(StatusbarState));
    }
    catch (Exception error) { Changed(property); ReportError(error); }
  }

  internal void DisposeCodexStatusbar()
  {
    _codexStatusbar?.Dispose();
    _codexStatusbar = null;
    _statusbarDisplay = StatusbarDisplay.Off;
  }
}
