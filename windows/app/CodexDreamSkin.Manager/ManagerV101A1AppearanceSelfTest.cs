using System.Drawing.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class ManagerV101A1AppearanceSelfTest
{
  private static readonly StatusbarMetricStyle Speed = new()
  {
    Icon = "bolt", IconColor = "#000000", TextColor = "#FFFFFF",
    DetailTextColor = "#1274CF", DetailAccentColor = "#FA64AE",
  };
  private static readonly StatusbarMetricStyle Cache = new()
  {
    Icon = "bars", IconColor = "#FE8052", TextColor = "#27C9CD",
    DetailTextColor = "#D6CE81", DetailAccentColor = "#6C4EF5",
  };

  internal static void Run(RuntimeProvisioner runtime)
  {
    var appearance = StatusbarAppearance.Default.With(StatusbarChip.Session, Speed).With(StatusbarChip.Context, Cache);
    VerifySettings(appearance);
    VerifyThresholds();
    VerifyResourceColors();
    foreach (bool light in new[] { false, true })
      foreach (bool transparent in new[] { false, true })
        VerifyPixels(StatusbarPalette.ForTheme(light), appearance, transparent);
    VerifyEditor(runtime);
  }

  internal static void VerifyEditor(RuntimeProvisioner runtime, string? evidenceDirectory = null)
  {
    var folder = Directory.CreateTempSubdirectory("dream-skin-editor-");
    var store = new SettingsStore(Path.Combine(folder.FullName, "settings.json"));
    try
    {
      store.Save(new() { LibraryPath = folder.FullName, AutoCheckUpdates = false, AutoDownloadUpdates = false });
      using var model = new ManagerViewModel(new DreamSkinService(runtime,
        (_, _, _) => throw new InvalidOperationException("Unexpected runtime command from the appearance editor."),
        nativeDataRoot: Path.Combine(folder.FullName, "native"), clientRunningProbe: () => false), store,
        enableStartupIntegration: false);
      var before = File.ReadAllBytes(store.SettingsPath);
      var panel = new CodexStatusbarSettingsPanel { DataContext = model };
      var host = new Controls.Border { Child = panel, Width = 540, Padding = new Wpf.Thickness(16) };
      host.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
        { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
      host.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
      panel.SetResourceReference(Controls.Control.ForegroundProperty, "TextBrush");
      ManagerTheme.WriteBrushes(host.Resources, false);
      using var source = new HwndSource(new HwndSourceParameters("Statusbar appearance self-test")
        { Width = 540, Height = 1080, WindowStyle = unchecked((int)0x80000000) });
      source.RootVisual = host;
      void Layout()
      {
        host.Measure(new Wpf.Size(host.Width, double.PositiveInfinity));
        host.Arrange(new Wpf.Rect(host.DesiredSize));
        host.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
      }
      Layout();
      var editor = panel.ColorEditor;
      static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      void SetColor(Controls.RadioButton role, string hex)
      {
        role.IsChecked = true;
        editor.CustomColorInput.Text = hex.ToLowerInvariant();
        Click(editor.ApplyColorButton);
      }
      panel.ContextTargetTab.IsChecked = true;
      editor.CustomColorInput.Text = "#QWERTY";
      Click(editor.ApplyColorButton);
      Require(editor.ValidationFeedback.IsVisible && before.AsSpan().SequenceEqual(File.ReadAllBytes(store.SettingsPath)),
        "Opening, switching metrics and invalid input leave the saved settings intact");
      panel.SessionTargetTab.IsChecked = true;
      Require(!editor.ValidationFeedback.IsVisible && string.IsNullOrEmpty(editor.CustomColorInput.Text), "Switch discards an invalid draft");
      panel.IconBoltOption.IsChecked = true;
      Click(editor.PresetBlackButton);
      editor.RoleTextButton.IsChecked = true;
      Click(editor.PresetWhiteButton);
      SetColor(editor.RoleDetailTextButton, Speed.DetailTextColor!);
      SetColor(editor.RoleDetailAccentButton, Speed.DetailAccentColor!);
      panel.ContextTargetTab.IsChecked = true;
      panel.IconBarsOption.IsChecked = true;
      SetColor(editor.RoleIconButton, Cache.IconColor!);
      SetColor(editor.RoleTextButton, Cache.TextColor!);
      SetColor(editor.RoleDetailTextButton, Cache.DetailTextColor!);
      SetColor(editor.RoleDetailAccentButton, Cache.DetailAccentColor!);
      panel.TransparentFill.IsChecked = true;
      Require(model.StatusbarAppearance.For(StatusbarChip.Session) == Speed && model.StatusbarAppearance.For(StatusbarChip.Context) == Cache,
        "Both editor tabs commit their glyph, presets and four independent color roles");
      var image = (Controls.Image)panel.PreviewPills.Child;
      foreach (bool light in new[] { false, true })
      {
        model.IsLightTheme = light;
        ManagerTheme.WriteBrushes(host.Resources, light);
        Layout();
        var palette = StatusbarPalette.ForTheme(light) with { Appearance = model.StatusbarAppearance };
        ManagerA24StatusbarPreviewSelfTest.VerifyPixels(image, model.StatusbarPreview, palette, true);
        foreach (var chip in new[] { StatusbarChip.Session, StatusbarChip.Context })
        {
          (chip == StatusbarChip.Session ? panel.SessionTargetTab : panel.ContextTargetTab).IsChecked = true;
          var inks = StatusbarDetailColors.Resolve(chip, palette);
          static bool Matches(Media.Brush brush, Color color) => brush is Media.SolidColorBrush solid &&
            solid.Color == Media.Color.FromArgb(color.A, color.R, color.G, color.B);
          Require(Matches(panel.DetailPreviewCard.Background, palette.Surface) &&
            Matches(panel.DetailPreviewRowLabel.Foreground, inks.MutedText) && Matches(panel.DetailPreviewAccentLabel.Foreground, inks.MutedText) &&
            Matches(panel.DetailPreviewTitle.Foreground, inks.Text) && Matches(panel.DetailPreviewRowValue.Foreground, inks.Text) &&
            Matches(panel.DetailPreviewHero.Foreground, inks.Accent) && Matches(panel.DetailPreviewBar.Background, inks.Accent),
            "Popup example matches the selected native detail page");
        }
        if (evidenceDirectory != null)
        {
          var name = light ? "light" : "dark";
          SaveEvidence(host, image, evidenceDirectory, name);
          model.UpdateStatusbarStyle(StatusbarChip.Session, Speed with { IconColor = light ? "#2456A8" : "#81B1FF",
            TextColor = light ? "#20472C" : "#A4DEAC" });
          model.UpdateStatusbarStyle(StatusbarChip.Context, Cache with { IconColor = light ? "#975018" : "#FFB984",
            TextColor = light ? "#865018" : "#FFCB98", DetailTextColor = light ? "#303844" : "#D5DCE8",
            DetailAccentColor = light ? "#693DA5" : "#C1A3F7" });
          Layout();
          SaveEvidence(host, image, evidenceDirectory, name + "-readable");
          model.UpdateStatusbarStyle(StatusbarChip.Session, Speed);
          model.UpdateStatusbarStyle(StatusbarChip.Context, Cache);
        }
      }
      var saved = new SettingsStore(store.SettingsPath).Load().CodexStatusbar;
      Require(!saved.Enabled && saved.TransparentBackground && saved.Appearance.For(StatusbarChip.Session) == Speed &&
        saved.Appearance.For(StatusbarChip.Context) == Cache, "Persist editor changes independently of overlay availability");
      Click(panel.ResetAppearanceButton);
      Require(model.StatusbarAppearance.For(StatusbarChip.Context) == StatusbarMetricStyle.Default &&
        model.StatusbarAppearance.For(StatusbarChip.Session) == Speed && panel.IconDefaultOption.IsChecked == true,
        "Reset button only resets the selected tab");
      panel.SessionTargetTab.IsChecked = true;
      editor.RoleTextButton.IsChecked = true;
      Click(editor.PresetDefaultButton);
      Require(model.StatusbarAppearance.For(StatusbarChip.Session) == Speed with { TextColor = null },
        "Theme default resets only the selected ink");
      host.Width = 325;
      Layout();
      foreach (var control in new Wpf.FrameworkElement[] { panel.SessionTargetTab, panel.ContextTargetTab, panel.IconBarsOption,
        editor.PresetPurpleButton, editor.CustomColorInput, editor.ApplyColorButton, panel.ResetAppearanceButton })
      {
        var right = control.TranslatePoint(new Wpf.Point(control.ActualWidth, 0), host).X;
        Require(control.IsVisible && control.ActualWidth >= 20 && right <= host.ActualWidth + 1, "Appearance editor fits the narrow settings pane");
      }
      source.RootVisual = null;
    }
    finally
    {
      SettingsStore.EnsureNoReparsePoints(folder.FullName);
      folder.Delete(recursive: true);
    }
  }

  private static void SaveEvidence(Controls.Border host, Controls.Image preview, string directory, string theme)
  {
    var dpi = Media.VisualTreeHelper.GetDpi(host);
    var bitmap = new Imaging.RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth * dpi.DpiScaleX),
      (int)Math.Ceiling(host.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, Media.PixelFormats.Pbgra32);
    bitmap.Render(host);
    Save(bitmap, "editor");
    Save((Imaging.BitmapSource)preview.Source, "pills");
    void Save(Imaging.BitmapSource source, string name)
    {
      var encoder = new Imaging.PngBitmapEncoder();
      encoder.Frames.Add(Imaging.BitmapFrame.Create(source));
      using var output = File.Create(Path.Combine(directory, theme + "-" + name + ".png"));
      encoder.Save(output);
    }
  }

  private static void VerifySettings(StatusbarAppearance appearance)
  {
    var folder = Directory.CreateTempSubdirectory("dream-skin-appearance-");
    var path = Path.Combine(folder.FullName, "settings.json");
    try
    {
      File.WriteAllText(path, """{"CodexStatusbar":{"Enabled":true,"TransparentBackground":true}}""");
      var store = new SettingsStore(path);
      var settings = store.Load();
      Require(settings.CodexStatusbar.Appearance.For(StatusbarChip.Session) == new StatusbarMetricStyle() &&
        settings.CodexStatusbar.Appearance.For(StatusbarChip.Context) == new StatusbarMetricStyle(), "Legacy profile defaults");
      settings.CodexStatusbar = settings.CodexStatusbar with { Appearance = appearance };
      store.Save(settings);
      var loaded = new SettingsStore(path).Load().CodexStatusbar;
      Require(loaded.Enabled && loaded.TransparentBackground && loaded.Appearance.For(StatusbarChip.Session) == Speed &&
        loaded.Appearance.For(StatusbarChip.Context) == Cache, "Round-trip both glyphs and eight independent inks");
      var reset = loaded.Appearance.With(StatusbarChip.Session, new());
      Require(reset.For(StatusbarChip.Context) == Cache && reset.For(StatusbarChip.Session) == new StatusbarMetricStyle(),
        "Reset only the selected metric");
      File.WriteAllText(path, """
        {"CodexStatusbar":{"Appearance":{"Session":{"Icon":"future-glyph","IconColor":"#GG3344","TextColor":"#00cafe"},"Context":null}}}
        """);
      var recovered = store.Load().CodexStatusbar.Appearance;
      Require(recovered.For(StatusbarChip.Session) == new StatusbarMetricStyle { TextColor = "#00CAFE" } &&
        recovered.For(StatusbarChip.Context) == new StatusbarMetricStyle(), "Invalid saved roles fall back independently");
      Require(StatusbarMetricStyle.TryNormalizeColor("  #aB34cD ", out var normalized) && normalized == "#AB34CD",
        "Normalize a custom RGB color");
      foreach (string? invalid in new[] { null, "", "#12G456", "#FF112233", "#FFF", "red" })
        Require(!StatusbarMetricStyle.TryNormalizeColor(invalid, out _), "Reject invalid RGB input");
    }
    finally { File.Delete(path); folder.Delete(); }
  }

  private static void VerifyThresholds()
  {
    const long mib = 1024L * 1024;
    (double? Input, ResourceLoadLevel Expected)[] percents = [
      (null, ResourceLoadLevel.Unknown), (double.NaN, ResourceLoadLevel.Unknown),
      (-1, ResourceLoadLevel.Unknown), (101, ResourceLoadLevel.Unknown),
      (0, ResourceLoadLevel.Normal), (19.999, ResourceLoadLevel.Normal),
      (20, ResourceLoadLevel.Elevated), (49.999, ResourceLoadLevel.Elevated),
      (50, ResourceLoadLevel.High), (79.999, ResourceLoadLevel.High),
      (80, ResourceLoadLevel.Critical), (100, ResourceLoadLevel.Critical)];
    foreach (var (input, expected) in percents)
      Require(ManagerResourceLevel.ForPercent(input) == expected, $"Load tier for {input}%");
    (long? Bytes, ResourceLoadLevel Expected)[] memory = [
      (null, ResourceLoadLevel.Unknown), (-1, ResourceLoadLevel.Unknown), (0, ResourceLoadLevel.Normal),
      (512 * mib - 1, ResourceLoadLevel.Normal),
      (512 * mib, ResourceLoadLevel.Elevated), (1024 * mib - 1, ResourceLoadLevel.Elevated),
      (1024 * mib, ResourceLoadLevel.High), (2048 * mib - 1, ResourceLoadLevel.High),
      (2048 * mib, ResourceLoadLevel.Critical), (8 * 1024 * mib, ResourceLoadLevel.Critical)];
    foreach (var (bytes, expected) in memory)
      Require(ManagerResourceLevel.ForMemory(bytes) == expected, $"Load tier for {bytes} bytes");
  }

  private static void VerifyResourceColors()
  {
    const long mib = 1024 * 1024;
    using var panel = new ManagerResourceStatus();
    var theme = new ManagerTheme(false);
    theme.Register(panel.Resources);
    var view = new Wpf.Size(220, 58);
    panel.Measure(view); panel.Arrange(new Wpf.Rect(view)); panel.UpdateLayout();
    foreach (bool light in new[] { false, true })
    {
      theme.Apply(light);
      (string Brush, double? Percent, long? Bytes)[] samples = [
        ("TextBrush", null, null), ("ResourceNormalBrush", 2, 100 * mib), ("ResourceElevatedBrush", 20, 512 * mib),
        ("ResourceHighBrush", 50, 1024 * mib), ("ResourceCriticalBrush", 80, 2048 * mib)];
      Media.Color Expected(string key) => ((Media.SolidColorBrush)panel.FindResource(Wpf.SystemParameters.HighContrast
        ? (object)Wpf.SystemColors.ControlTextBrushKey : key)).Color;
      foreach (var (key, percent, bytes) in samples)
      {
        panel.Present(new(percent, percent, bytes, true));
        Require(new[] { panel.CpuValue, panel.GpuValue, panel.MemoryValue }.All(value => ColorOf(value) == Expected(key)),
          "All metrics use the current theme's " + key);
      }
      if (!Wpf.SystemParameters.HighContrast)
        Require(samples.Select(sample => Expected(sample.Brush)).Distinct().Count() == samples.Length,
          "Four distinct severity inks and a separate unknown ink");
      panel.Present(new(88, null, 600 * mib, true));
      Require(ColorOf(panel.CpuValue) == Expected("ResourceCriticalBrush") && panel.GpuValue.Text == "—" &&
        ColorOf(panel.GpuValue) == Expected("TextBrush") && ColorOf(panel.MemoryValue) == Expected("ResourceElevatedBrush"),
        "Each resource keeps its own severity and missing indicator");
    }
    static Media.Color ColorOf(Controls.TextBlock value) => ((Media.SolidColorBrush)value.Foreground).Color;
  }

  private static void VerifyPixels(StatusbarPalette theme, StatusbarAppearance appearance, bool transparent)
  {
    using var type = new StatusbarType(192);
    var layout = StatusbarPills.Arrange(new(0, 0, 840, type.Px(28)), type, "52.5 tok/s", "99.5%");
    var palette = theme with { Appearance = appearance };
    Bitmap Draw(StatusbarPalette colors, bool native = false)
    {
      var bitmap = new Bitmap(layout.Bounds.Width, layout.Bounds.Height, PixelFormat.Format32bppPArgb);
      StatusbarPillRenderer.Render(bitmap, layout, type, colors, 99.5, transparent, nativeHitSurface: native);
      return bitmap;
    }
    using var image = Draw(palette);
    using var speedOnly = Draw(theme with { Appearance = StatusbarAppearance.Default.With(StatusbarChip.Session, Speed) });
    using var original = Draw(theme);
    Require(EqualPixels(image, speedOnly, layout.Speed) && EqualPixels(speedOnly, original, layout.Cache),
      "Editing one metric leaves the other metric's rendered pixels intact");
    var detailsOnly = theme with { Appearance = StatusbarAppearance.Default.With(StatusbarChip.Session,
      new() { DetailTextColor = Speed.DetailTextColor, DetailAccentColor = Speed.DetailAccentColor }) };
    using var unchanged = Draw(detailsOnly);
    Require(EqualPixels(unchanged, original, new Rectangle(Point.Empty, original.Size)),
      "A flyout color change preserves the original capsule inks");

    var defaultGlyphs = appearance.With(StatusbarChip.Session, Speed with { Icon = "default" })
      .With(StatusbarChip.Context, Cache with { Icon = "default" });
    using var standard = Draw(theme with { Appearance = defaultGlyphs });
    var swappedGlyphs = appearance.With(StatusbarChip.Session, Speed with { Icon = "ring" })
      .With(StatusbarChip.Context, Cache with { Icon = "gauge" });
    using var swapped = Draw(theme with { Appearance = swappedGlyphs });
    foreach (var chip in new[] { StatusbarChip.Session, StatusbarChip.Context })
    {
      var bounds = layout.Chip(chip);
      int split = bounds.Left + type.Px(23); // The natural-width glyph and its gap precede the number.
      var icon = Rectangle.FromLTRB(bounds.Left, 0, split, bounds.Bottom);
      var label = Rectangle.FromLTRB(split, 0, bounds.Right, bounds.Bottom);
      Require(!EqualPixels(image, standard, icon) && !EqualPixels(swapped, standard, icon) && EqualPixels(image, standard, label),
        $"Changing {chip} glyph changes its shape independently of its number");
      var style = appearance.For(chip);
      var glyphInk = SystemInformation.HighContrast ? SystemColors.WindowText : ColorTranslator.FromHtml(style.IconColor!);
      var textInk = SystemInformation.HighContrast ? SystemColors.WindowText : ColorTranslator.FromHtml(style.TextColor!);
      Require(ContainsInk(image, icon, glyphInk) && ContainsInk(image, label, textInk), $"Actual {chip} glyph and text RGB");
      var details = StatusbarDetailColors.Resolve(chip, palette);
      var normal = SystemInformation.HighContrast ? theme.Key : ColorTranslator.FromHtml(style.DetailTextColor!);
      var accent = SystemInformation.HighContrast ? theme.Green : ColorTranslator.FromHtml(style.DetailAccentColor!);
      Require(details.Text.ToArgb() == normal.ToArgb() && details.MutedText.ToArgb() == normal.ToArgb() &&
        details.Accent.ToArgb() == accent.ToArgb(), $"Separate {chip} popup normal and emphasized text");
    }
    if (transparent)
    {
      using var native = Draw(palette, native: true);
      int mid = image.Height / 2;
      foreach (var chip in new[] { layout.Speed, layout.Cache })
      {
        int padding = chip.Left + type.Px(2);
        Require(image.GetPixel(padding, mid).A == 0 && native.GetPixel(padding, mid).A == 1 &&
          native.GetPixel(chip.Left, 0).A == 0, "Transparent padding and hit plane with custom inks");
      }
      Require(native.GetPixel(layout.Speed.Right, mid).A == 0, "Clear gap between custom indicators");
    }
  }

  private static bool ContainsInk(Bitmap image, Rectangle area, Color ink)
  {
    int matches = 0;
    for (int y = area.Top; y < area.Bottom; y++)
      for (int x = area.Left; x < area.Right; x++)
      {
        var pixel = image.GetPixel(x, y);
        if (pixel.A >= 240 && Math.Abs(pixel.R - ink.R) <= 5 && Math.Abs(pixel.G - ink.G) <= 5 &&
            Math.Abs(pixel.B - ink.B) <= 5 && ++matches >= 5) return true;
      }
    return false;
  }

  private static bool EqualPixels(Bitmap first, Bitmap second, Rectangle area)
  {
    for (int y = area.Top; y < area.Bottom; y++)
      for (int x = area.Left; x < area.Right; x++)
        if (first.GetPixel(x, y).ToArgb() != second.GetPixel(x, y).ToArgb()) return false;
    return true;
  }

  private static void Require(bool passed, string check)
  {
    if (!passed) throw new InvalidOperationException("V1.0.1.A1 appearance: " + check);
  }
}
