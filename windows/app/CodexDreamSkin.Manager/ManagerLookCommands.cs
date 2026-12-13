using System.Windows;
using WpfButton = System.Windows.Controls.Button;

namespace CodexDreamSkin.Manager;

// WPF maintains IsPressed for pointer capture, keyboard Space, cancellation
// and lost focus. No global input hooks or extra timers are needed.
public sealed class CompareWallpaperButton : WpfButton
{
  public event EventHandler? PressedChanged;
  protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs e)
  {
    base.OnIsPressedChanged(e);
    PressedChanged?.Invoke(this, EventArgs.Empty);
  }
}

public partial class ManagerWindow
{
  internal bool IsComparingOriginal { get; private set; }
  internal WallpaperPresentation PreviewLook => IsComparingOriginal
    ? ManagerViewModel.OriginalColors(_viewModel.DraftPresentation) : _viewModel.DraftPresentation;
  private void ComparePressedChanged(object? sender, EventArgs args)
  {
    if (sender is CompareWallpaperButton button) SetComparingOriginal(button.IsPressed);
  }
  internal void SetComparingOriginal(bool pressed)
  {
    pressed &= !_disposed && !_viewModel.IsSettingsPage && _viewModel.SelectedWallpaper is not null;
    if (IsComparingOriginal == pressed) return;
    IsComparingOriginal = pressed;
    if (!_disposed) SetPreviewPresentation();
  }
  private void OnCopyLook(object? sender, EventArgs args) => CopyWallpaperLook(_viewModel.SelectedWallpaper);
  private void OnPasteLook(object? sender, EventArgs args) => PasteWallpaperLook(_viewModel.SelectedWallpaper);
  private void CopyWallpaperLook(WallpaperCard? card)
  {
    if (card is null || !CommitWallpaperEdits()) return;
    AdvancedPanel.EndEditingGestures();
    if (_viewModel.CopyLook(card)) ShowCopyNotice("已复制画面参数");
  }
  private void PasteWallpaperLook(WallpaperCard? card)
  {
    if (card is null || !CommitWallpaperEdits()) return;
    AdvancedPanel.EndEditingGestures();
    if (_viewModel.PasteLook(card)) ShowCopyNotice("已粘贴到预览 · 可撤销");
  }
  private async void OnReturnLook(object sender, RoutedEventArgs args)
  {
    if (!CommitWallpaperEdits()) return;
    AdvancedPanel.EndEditingGestures();
    await _viewModel.ReturnToPreviousLookAsync();
  }
}
