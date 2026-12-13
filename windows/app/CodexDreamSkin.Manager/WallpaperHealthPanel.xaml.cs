using System.Windows;
using Microsoft.Win32;

namespace CodexDreamSkin.Manager;

public partial class WallpaperHealthPanel : System.Windows.Controls.UserControl
{
  public WallpaperHealthPanel() => InitializeComponent();

  private async void OnCheck(object sender, RoutedEventArgs args)
  {
    if (DataContext is ManagerViewModel owner) await owner.Health.CheckAsync();
  }

  private void OnCancel(object sender, RoutedEventArgs args) => (DataContext as ManagerViewModel)?.Health.Cancel();
  private async void OnExportOne(object sender, RoutedEventArgs args) => await ExportAsync(WallpaperHealthExport.Selected);
  private async void OnBackup(object sender, RoutedEventArgs args) => await ExportAsync(WallpaperHealthExport.Remaining);
  private async void OnReport(object sender, RoutedEventArgs args) => await ExportAsync(WallpaperHealthExport.Report);

  private Task ExportAsync(WallpaperHealthExport mode)
  {
    if (DataContext is not ManagerViewModel owner || Window.GetWindow(this) is not { } window) return Task.CompletedTask;
    return owner.Health.ExportAsync(mode, () =>
    {
      var dialog = new OpenFolderDialog
      {
        Title = mode == WallpaperHealthExport.Report ? "选择匿名简报的保存位置" : "选择成品备份目录",
        Multiselect = false, AddToRecent = false
      };
      return dialog.ShowDialog(window) == true ? dialog.FolderName : null;
    });
  }
}
