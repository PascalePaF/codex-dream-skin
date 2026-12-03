namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  public string AppearanceThemeId
  {
    get => _settings.AppearanceThemeId;
    set
    {
      if (value is not ("classic" or "winter") || value == AppearanceThemeId) return;
      ChangeSettings(settings => settings.AppearanceThemeId = value, nameof(AppearanceThemeId));
    }
  }
}
