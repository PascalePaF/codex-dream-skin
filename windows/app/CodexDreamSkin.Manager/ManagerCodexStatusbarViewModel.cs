using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private CodexStatusbarRuntime? _codexStatusbar;
  private StatusbarPriceSync? _priceSync;
  public string StatusbarPriceLabel => _priceSync?.Label ?? "开启状态栏后，每天自动核对一次 OpenAI 公开价格。";
  public bool CanRefreshStatusbarPrices => _priceSync is { Busy: false };
  internal void RefreshStatusbarPrices() => _ = _priceSync?.RefreshAsync(force: true);
  private string _codexStatusbarState = "已关闭", _codexStatusbarSummary = "";
  private CodexStatusbarPreferences StatusbarOptions => _settings.CodexStatusbar ?? new();
  public string StatusbarState => _codexStatusbar == null && StatusbarEnabled ? "等待 Codex 窗口" : _codexStatusbarState;
  public string StatusbarSummary => _codexStatusbarSummary;
  public StatusbarPreviewReading StatusbarPreview { get; private set; } = StatusbarPreviewReading.Example;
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
    if (_codexStatusbar != null) return;
    _codexStatusbar = new CodexStatusbarRuntime(Dispatcher.CurrentDispatcher, (status, summary, preview) =>
    {
      if (status != _codexStatusbarState) { _codexStatusbarState = status; Changed(nameof(StatusbarState)); }
      if (summary != _codexStatusbarSummary) { _codexStatusbarSummary = summary; Changed(nameof(StatusbarSummary)); }
      if (preview != StatusbarPreview) { StatusbarPreview = preview; Changed(nameof(StatusbarPreview)); }
    });
    _codexStatusbar.Update(StatusbarOptions);
    SyncStatusbarPrices();
  }

  private void SyncStatusbarPrices()
  {
    if (_codexStatusbar == null) return;
    if (StatusbarEnabled)
    {
      if (_priceSync != null) return;
      var feed = new StatusbarPriceFeed(Path.Combine(_service.NativeDataRoot, "statusbar-pricing.json"));
      _priceSync = new StatusbarPriceSync(feed, PriceChanged);
      _ = _priceSync.RefreshAsync();
    }
    else
    {
      _priceSync?.Dispose();
      _priceSync = null;
      PriceChanged();
    }
  }

  private void PriceChanged()
  {
    if (_codexStatusbar != null)
    {
      _codexStatusbar.Prices = _priceSync?.Catalog ?? StatusbarPriceCatalog.Bundled;
      _codexStatusbar.PriceSource = _priceSync?.DetailSource;
    }
    Changed(nameof(StatusbarPriceLabel));
    Changed(nameof(CanRefreshStatusbarPrices));
  }

  private void SetStatusbar(CodexStatusbarPreferences next, [CallerMemberName] string property = "")
  {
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
      _codexStatusbar?.Update(next);
      if (property == nameof(StatusbarEnabled)) SyncStatusbarPrices();
    }
    catch (Exception error) { Changed(property); ReportError(error); }
  }

  internal void DisposeCodexStatusbar()
  {
    _priceSync?.Dispose();
    _priceSync = null;
    _codexStatusbar?.Dispose();
    _codexStatusbar = null;
  }
}
