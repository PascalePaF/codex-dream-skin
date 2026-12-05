namespace CodexDreamSkin.Manager;

public partial class CodexStatusbarSettingsPanel : System.Windows.Controls.UserControl
{
  public CodexStatusbarSettingsPanel() => InitializeComponent();
}

public sealed class StatusbarFillChoiceConverter : System.Windows.Data.IValueConverter
{
  public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
    value is bool transparent && transparent == Equals(parameter, "Transparent");

  public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
    value is true ? Equals(parameter, "Transparent") : System.Windows.Data.Binding.DoNothing;
}
