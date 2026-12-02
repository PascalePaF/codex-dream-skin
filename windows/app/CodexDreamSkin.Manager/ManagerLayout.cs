namespace CodexDreamSkin.Manager;

internal readonly record struct WallpaperGridLayout(int Columns, int CardWidth, int ExtraPixels)
{
  public int WidthAt(int index) => CardWidth + (index % Columns < ExtraPixels ? 1 : 0);
}

internal readonly record struct PaneLayout(int Distance, int FirstMinimum, int SecondMinimum);

internal static class ManagerLayout
{
  public static WallpaperGridLayout CalculateGrid(int availableWidth, int minimumCardWidth, int gap)
  {
    var available = Math.Max(1, availableWidth);
    var spacing = Math.Max(0, gap);
    var columns = Math.Max(1, (available + spacing) / (Math.Max(1, minimumCardWidth) + spacing));
    var content = available - spacing * (columns - 1);
    return new WallpaperGridLayout(columns, content / columns, content % columns);
  }

  public static PaneLayout CalculateSplit(
    int width, int splitterWidth, int firstMinimum, int secondMinimum,
    double fraction, double defaultFraction)
  {
    var available = Math.Max(0, width - splitterWidth);
    var first = Math.Max(0, firstMinimum);
    var second = Math.Max(0, secondMinimum);
    if (first + second > available)
    {
      first = (int)Math.Floor(available * (first / (double)Math.Max(1, first + second)));
      second = available - first;
    }
    var ratio = double.IsFinite(fraction) && fraction > 0 && fraction < 1
      ? fraction
      : defaultFraction;
    var distance = Math.Clamp((int)Math.Round(available * ratio), first, available - second);
    return new PaneLayout(distance, first, second);
  }
}
