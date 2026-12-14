using System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class PlaylistIntervals : System.Windows.Controls.UserControl
{
  public PlaylistIntervals() => InitializeComponent();

  private void FormatIntervals(object sender, KeyboardFocusChangedEventArgs args) =>
    (DataContext as ManagerViewModel)?.FormatModeIntervals();

  private void IntervalKey(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (args.Key != Key.Enter) return;
    (DataContext as ManagerViewModel)?.FormatModeIntervals();
    args.Handled = true;
  }
}
