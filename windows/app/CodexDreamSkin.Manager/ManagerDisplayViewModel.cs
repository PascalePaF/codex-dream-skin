namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  public string RevealWarning => RevealPercent == 100 ? "100% 会隐藏官方文字和按钮，并让点击穿透。可点“恢复原样”找回窗口。" : "";
  public WallpaperDisplayMode DisplayMode
  {
    get => _draft.DisplayMode;
    set
    {
      if (!Enum.IsDefined(value) || value == _draft.DisplayMode) return;
      SetDraft(_draft with { DisplayMode = value });
      Changed(nameof(DisplayExplanation));
    }
  }
  public string DisplayExplanation => RevealPercent == 100
    ? "100% 会隐藏官方窗口的文字和按钮，鼠标也会穿透。可用本软件的“恢复原样”找回窗口。"
    : RevealPercent == 0 ? "0% 不透出壁纸。修改后点击应用生效。"
    : DisplayMode switch
    {
      WallpaperDisplayMode.DarkWallpaperPriority => "适合官方深色界面，补偿底色造成的暗淡。高亮部分可能损失细节。",
      WallpaperDisplayMode.LightWallpaperPriority => "适合官方浅色界面，减轻白色底板的冲淡；透出较低时无法还原所有颜色。",
      WallpaperDisplayMode.DarkReadingPriority => "适合官方深色界面，压低壁纸亮度，让浅色文字更容易辨认。",
      WallpaperDisplayMode.LightReadingPriority => "适合官方浅色界面，收敛壁纸明暗，减轻纹理对深色文字的干扰。",
      _ => "保留壁纸原色。官方窗口的底色会参与混合，文字也会随透出比例变淡。",
    };
}
