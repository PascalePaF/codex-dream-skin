using Wpf = System.Windows;
using FileDialogs = Microsoft.Win32;

namespace CodexDreamSkin.Manager;

public partial class WallpaperMigrationPanel : System.Windows.Controls.UserControl
{
  private ManagerMigrationPreview? _preview;
  internal bool HasPendingPreview => _preview is not null || _work is not null;
  private CancellationTokenSource? _work;

  public WallpaperMigrationPanel() => InitializeComponent();

  private string? Pick(bool save)
  {
    FileDialogs.FileDialog dialog = save
      ? new FileDialogs.SaveFileDialog
        {
          Title = "导出配置", DefaultExt = WallpaperMigration.Suffix, AddExtension = true, OverwritePrompt = false,
          FileName = $"CodexDreamSkin-{DateTime.Now:yyyyMMdd-HHmmss}{WallpaperMigration.Suffix}",
          Filter = "皮肤配置|*.dreamskin.json"
        }
      : new FileDialogs.OpenFileDialog
        { Title = "选择配置文件", Filter = "皮肤配置|*.dreamskin.json|JSON 文件|*.json", CheckFileExists = true };
    dialog.RestoreDirectory = true;
    return dialog.ShowDialog(Wpf.Window.GetWindow(this)) == true ? dialog.FileName : null;
  }

  private async void Export(object sender, Wpf.RoutedEventArgs e) =>
    await PerformAsync("正在核对本地文件并导出配置…", async (model, token) =>
    {
      var file = await model.ExportMigrationAsync(() => Pick(true), token);
      return $"已导出 {file.Groups.Length} 个分组和 {file.Items.Length} 项壁纸配置。" +
        (file.Omitted == 0 ? "" : $"有 {file.Omitted} 项不可用或内容相同，已跳过。");
    });

  private async void Choose(object sender, Wpf.RoutedEventArgs e) =>
    await PerformAsync("正在校验文件并匹配本机壁纸…", async (model, token) =>
    {
      var preview = await model.PreviewMigrationAsync(() => Pick(false), token);
      token.ThrowIfCancellationRequested();
      ShowPreview(preview);
      return preview.Plan.Changes(true) ? "" : "没有可合并的更改。";
    });

  private async void Confirm(object sender, Wpf.RoutedEventArgs e)
  {
    var preview = _preview;
    var replace = ReplaceStyle.IsChecked == true;
    if (preview is null || !preview.Plan.Changes(replace)) return;
    await PerformAsync("正在复核匹配结果并备份本机配置…",
      (model, token) => model.ConfirmMigrationAsync(preview, replace, token));
  }

  private async Task PerformAsync(string busy, Func<ManagerViewModel, CancellationToken, Task<string>> action)
  {
    if (_work is not null || DataContext is not ManagerViewModel model) return;
    using var source = new CancellationTokenSource();
    _work = source; HidePreview();
    CancelButton.Visibility = Wpf.Visibility.Visible; CancelButton.IsEnabled = true;
    ShowMessage(busy);
    try { ShowMessage(await action(model, source.Token)); }
    catch (OperationCanceledException) { ShowMessage("已取消，配置未更改。"); }
    catch (Exception error)
    {
      // Picker paths and deserializer details can be private. Keep untrusted
      // input and raw file-system exception messages out of the interface.
      var reason = error switch
      {
        WallpaperMigration.MigrationRollbackException => error.Message,
        InvalidDataException or InvalidOperationException => error.Message,
        _ => "操作未完成。请检查文件是否可用、本机配置是否变化，然后重新预览。"
      };
      ShowMessage(reason, true);
    }
    finally { _work = null; CancelButton.Visibility = Wpf.Visibility.Collapsed; }
  }

  internal void ShowPreview(ManagerMigrationPreview preview)
  {
    _preview = preview;
    var plan = preview.Plan;
    Matched.Text = plan.Match.Keys.Count(key => key is not null).ToString();
    Missing.Text = plan.Match.Missing.ToString(); Ambiguous.Text = plan.Match.Ambiguous.ToString();
    Conflicts.Text = plan.Conflicts.ToString();
    var changes = new List<string>();
    if (plan.NewGroups > 0) changes.Add($"新增 {plan.NewGroups} 个分组");
    if (plan.Joined > 0) changes.Add($"加入分组 {plan.Joined} 项");
    if (plan.Favorites > 0) changes.Add($"收藏 {plan.Favorites} 项");
    if (plan.Parameters > 0) changes.Add($"壁纸参数 {plan.Parameters} 份");
    if (plan.Playlists > 0) changes.Add($"分组播放 {plan.Playlists} 份");
    if (plan.Reordered) changes.Add("恢复分组顺序");
    if (plan.Renamed) changes.Add("恢复系统分组名称");
    if (plan.StatusChange) changes.Add("导入状态栏外观");
    Summary.Text = changes.Count == 0 ? "没有需要新增的配置。" : string.Join(" · ", changes);
    Notes.Text = (preview.File.Omitted > 0 ? $"导出时另有 {preview.File.Omitted} 项无法识别，已跳过。\n" : "") + plan.Details;
    Notes.Visibility = Notes.Text.Length == 0 ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
    ReplaceStyle.Visibility = plan.StatusConflict ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    ReplaceStyle.IsChecked = false;
    ConfirmButton.IsEnabled = plan.Changes(false);
    PreviewCard.Visibility = Wpf.Visibility.Visible;
  }

  private void StyleChoice(object sender, Wpf.RoutedEventArgs e)
  {
    if (_preview is { } preview) ConfirmButton.IsEnabled = preview.Plan.Changes(ReplaceStyle.IsChecked == true);
  }
  private void HidePreview() { _preview = null; PreviewCard.Visibility = Wpf.Visibility.Collapsed; }
  private void Dismiss(object sender, Wpf.RoutedEventArgs e) { HidePreview(); ShowMessage(""); }
  private void Stop(object sender, Wpf.RoutedEventArgs e) { CancelButton.IsEnabled = false; _work?.Cancel(); }
  private void OnUnloaded(object sender, Wpf.RoutedEventArgs e) { _work?.Cancel(); HidePreview(); }
  private void ShowMessage(string value, bool error = false)
  {
    Notification.Visibility = value.Length == 0 ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
    Feedback.SetResourceReference(ForegroundProperty, error ? "ErrorBrush" : "MutedBrush");
    Feedback.Text = value;
  }
}
