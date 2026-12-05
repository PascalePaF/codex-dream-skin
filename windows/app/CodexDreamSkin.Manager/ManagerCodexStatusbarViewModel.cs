using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private CodexStatusbarRuntime? _codexStatusbar;
  private string _codexStatusbarState = "已关闭", _codexStatusbarSummary = "";
  private CodexStatusbarPreferences StatusbarOptions => _settings.CodexStatusbar ?? new();
  public string StatusbarState => _codexStatusbarState;
  public string StatusbarSummary => _codexStatusbarSummary;

  public bool StatusbarEnabled
  {
    get => StatusbarOptions.Enabled;
    set => SetStatusbar(StatusbarOptions with { Enabled = value });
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
  public bool StatusbarSpeed
  {
    get => StatusbarOptions.Speed;
    set => SetStatusbar(StatusbarOptions with { Speed = value });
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
  public bool StatusbarContext
  {
    get => StatusbarOptions.Context;
    set => SetStatusbar(StatusbarOptions with { Context = value });
  }
  public bool StatusbarAtTop
  {
    get => StatusbarOptions.AtTop;
    set => SetStatusbar(StatusbarOptions with { AtTop = value });
  }

  internal void InitializeCodexStatusbar()
  {
    if (_codexStatusbar != null) return;
    _codexStatusbar = new CodexStatusbarRuntime(Dispatcher.CurrentDispatcher, (status, summary) =>
    {
      if (status != _codexStatusbarState) { _codexStatusbarState = status; Changed(nameof(StatusbarState)); }
      if (summary != _codexStatusbarSummary) { _codexStatusbarSummary = summary; Changed(nameof(StatusbarSummary)); }
    });
    _codexStatusbar.Update(StatusbarOptions);
  }

  private void SetStatusbar(CodexStatusbarPreferences next, [CallerMemberName] string property = "")
  {
    if (StatusbarOptions == next) return;
    try
    {
      SaveSettings(settings => settings.CodexStatusbar = next, invalidatePlaylist: false);
      Changed(property);
      _codexStatusbar?.Update(next);
    }
    catch (Exception error) { Changed(property); ReportError(error); }
  }

  internal void DisposeCodexStatusbar()
  {
    _codexStatusbar?.Dispose();
    _codexStatusbar = null;
  }
}
