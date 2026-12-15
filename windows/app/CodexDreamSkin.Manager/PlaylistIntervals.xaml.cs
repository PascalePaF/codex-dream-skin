using System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class PlaylistIntervals : System.Windows.Controls.UserControl
{
  public PlaylistIntervals() => InitializeComponent();

  private void FormatInterval(object sender, KeyboardFocusChangedEventArgs args) =>
    (DataContext as ManagerViewModel)?.FormatIntervalInput();

  private void IntervalKey(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (args.Key != Key.Enter) return;
    (DataContext as ManagerViewModel)?.FormatIntervalInput();
    args.Handled = true;
  }
}
