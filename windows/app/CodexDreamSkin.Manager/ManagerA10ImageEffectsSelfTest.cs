using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;

namespace CodexDreamSkin.Manager;

// CPU fixtures and off-screen WPF only. No HWND, user media, source file,
// Wallpaper Engine process or official client is opened or changed here.
internal static class ManagerA10ImageEffectsSelfTest
{
  internal static void Run()
  {
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("A10 image effects require an STA thread.");
    NeutralAndLegacy();
    Bounds();
    DirectionsAndSelectiveRanges();
    CompileAndRender();
    File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a10-image-effects-self-test.log"),
    [
      "PASS neutral effect bypass and 24 exact A9 legacy golden pixels",
      "PASS adjustment directions, selective luminance ranges, bounds and unchanged source alpha",
      "PASS actual cached legacy and advanced ps_2_0 shader compilation",
      "PASS 200 actual off-screen WPF/CPU pixel comparisons, including combinations and premultiplied transparency",
    ]);
  }

  private static void NeutralAndLegacy()
  {
    var p = WallpaperPresentation.Default;
    Require(p.Exposure == 0 && p.Temperature == 0 && p.Tint == 0 && p.Highlights == 0 &&
      p.Shadows == 0 && p.Whites == 0 && p.Blacks == 0 && p.Vibrance == 0 && WallpaperImageEffects.IsNeutral(p),
      "New image adjustments are not neutral by default.");
    var colors = new[] { DrawingColor.FromArgb(147, 61, 112, 203), DrawingColor.FromArgb(73, 226, 82, 31),
      DrawingColor.FromArgb(0, 98, 44, 186) };
    var legacy = new[] { p, p with { Saturation = -100 }, p with { Brightness = 20 }, p with { Contrast = 45 },
      p with { Hue = 72 }, p with { Gamma = 1.8 },
      p with { Brightness = -10, Contrast = 30, Saturation = 40, Hue = -110, Gamma = .8 }, p with { Contrast = -100 } };
    // Captured by executing the A9 CPU implementation before adding A10.
    // This includes hidden RGB in a fully transparent pixel and an exact
    // half-channel midpoint; adding nominal zero operations must not alter it.
    int[][] golden =
    [
      [-1824689973, -1821610900, -1821334530, -1826657811, -1816637770, -1821138463, -1828688384, -1820295040],
      [1239568927, 1231908205, 1241482578, 1241464320, 1229424128, 1240369231, 1232541183, 1233158272],
      [6433978, 4342338, 9789421, 5572308, 12459080, 9855190, 17921, 8421504],
    ];
    for (var color = 0; color < colors.Length; color++)
      for (var option = 0; option < legacy.Length; option++)
        Require(WallpaperImageEffects.TransformPixel(colors[color], legacy[option]).ToArgb() == golden[color][option],
          $"New neutral adjustments changed an A9 pixel ({color}, {option}).");
    var visual = new WpfControls.Border();
    WallpaperImageEffects.ApplyTo(visual, p with { Shadows = 25 });
    Require(visual.Effect is not null, "A selective adjustment did not attach its shared shader.");
    WallpaperImageEffects.ApplyTo(visual, p);
    Require(visual.Effect is null, "Neutral adjustments failed to bypass the effect entirely.");
  }

  private static void Bounds()
  {
    var p = WallpaperPresentation.Default;
    foreach (var value in new[]
    {
      p with { Exposure = -5, Temperature = -100, Tint = -100, Highlights = -100, Shadows = -100,
        Whites = -100, Blacks = -100, Vibrance = -100 },
      p with { Exposure = 5, Temperature = 100, Tint = 100, Highlights = 100, Shadows = 100,
        Whites = 100, Blacks = 100, Vibrance = 100 },
    })
    {
      value.Validate();
      foreach (var alpha in new[] { 0, 1, 73, 147, 255 })
        Require(WallpaperImageEffects.TransformPixel(DrawingColor.FromArgb(alpha, 38, 131, 224), value).A == alpha,
          "A boundary adjustment changed source alpha.");
    }
    foreach (var invalid in new[]
    {
      p with { Exposure = double.NaN }, p with { Exposure = double.PositiveInfinity },
      p with { Exposure = double.NegativeInfinity }, p with { Exposure = -5.01 }, p with { Exposure = 5.01 },
      p with { Temperature = -101 }, p with { Temperature = 101 }, p with { Tint = -101 }, p with { Tint = 101 },
      p with { Highlights = -101 }, p with { Highlights = 101 }, p with { Shadows = -101 }, p with { Shadows = 101 },
      p with { Whites = -101 }, p with { Whites = 101 }, p with { Blacks = -101 }, p with { Blacks = 101 },
      p with { Vibrance = -101 }, p with { Vibrance = 101 },
    })
    {
      try { _ = WallpaperImageEffects.TransformPixel(DrawingColor.Gray, invalid); }
      catch (ArgumentOutOfRangeException) { continue; }
      throw new InvalidOperationException("An out-of-range image adjustment was accepted.");
    }
  }

  private static void DirectionsAndSelectiveRanges()
  {
    var p = WallpaperPresentation.Default;
    DrawingColor Gray(int level) => DrawingColor.FromArgb(147, level, level, level);
    int Level(int level, WallpaperPresentation value) => WallpaperImageEffects.TransformPixel(Gray(level), value).R;
    Require(Level(64, p with { Exposure = 1 }) == 128 && Level(64, p with { Exposure = -1 }) == 32 &&
      Level(1, p with { Exposure = 5 }) == 32 && Level(128, p with { Exposure = -5 }) == 4,
      "Exposure gain or its EV boundaries are incorrect.");
    var warm = WallpaperImageEffects.TransformPixel(Gray(100), p with { Temperature = 100 });
    var cool = WallpaperImageEffects.TransformPixel(Gray(100), p with { Temperature = -100 });
    Require(warm.R > 100 && warm.B < 100 && cool.R < 100 && cool.B > 100 && warm.G == 100 && cool.G == 100,
      "Temperature does not adjust the warm/cool channel balance in opposite directions.");
    var magenta = WallpaperImageEffects.TransformPixel(Gray(100), p with { Tint = 100 });
    var green = WallpaperImageEffects.TransformPixel(Gray(100), p with { Tint = -100 });
    Require(magenta.R > 100 && magenta.B > 100 && magenta.G < 100 && green.R < 100 && green.B < 100 && green.G > 100,
      "Tint does not adjust the green/magenta balance in opposite directions.");
    foreach (var change in new Func<int, WallpaperPresentation>[]
    {
      amount => p with { Highlights = amount }, amount => p with { Shadows = amount },
      amount => p with { Whites = amount }, amount => p with { Blacks = amount },
    })
      foreach (var level in new[] { 48, 96, 160, 208 })
        Require(Level(level, change(-100)) <= level && Level(level, change(100)) >= level &&
          Level(level, change(-100)) <= Level(level, change(-25)) && Level(level, change(25)) <= Level(level, change(100)),
          "A selective tone control reversed its adjustment direction.");
    Require(Level(64, p with { Shadows = 50 }) - 64 > Level(191, p with { Shadows = 50 }) - 191 &&
      Level(191, p with { Highlights = 50 }) - 191 > Level(64, p with { Highlights = 50 }) - 64,
      "Shadows/highlights do not prefer their intended luminance range.");
    Require(Level(64, p with { Blacks = 50 }) - 64 > Level(191, p with { Blacks = 50 }) - 191 &&
      Level(191, p with { Whites = 50 }) - 191 > Level(64, p with { Whites = 50 }) - 64,
      "Black/white controls do not concentrate near their endpoints.");
    foreach (var change in new[] { p with { Shadows = 100 }, p with { Shadows = -100 },
      p with { Highlights = 100 }, p with { Highlights = -100 } })
      Require(Level(0, change) == 0 && Level(255, change) == 255, "Midtone controls moved the black/white endpoints.");
    var muted = DrawingColor.FromArgb(147, 100, 120, 140);
    var vivid = DrawingColor.FromArgb(147, 40, 120, 200);
    int Chroma(DrawingColor color) => Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
    var mutedGain = Chroma(WallpaperImageEffects.TransformPixel(muted, p with { Vibrance = 50 })) / (double)Chroma(muted);
    var vividGain = Chroma(WallpaperImageEffects.TransformPixel(vivid, p with { Vibrance = 50 })) / (double)Chroma(vivid);
    Require(mutedGain > vividGain && mutedGain > 1 && vividGain > 1 &&
      Chroma(WallpaperImageEffects.TransformPixel(muted, p with { Vibrance = -100 })) < Chroma(muted) &&
      Chroma(WallpaperImageEffects.TransformPixel(DrawingColor.Red, p with { Vibrance = -100 })) < 255,
      "Vibrance is ineffective, reverses direction, or does not favor muted colors.");
    foreach (var amount in new[] { -100, 100 })
      Require(WallpaperImageEffects.TransformPixel(Gray(100), p with { Vibrance = amount }) == Gray(100),
        "Vibrance tinted a neutral gray.");
  }

  private static void CompileAndRender()
  {
    foreach (var code in new[] { WallpaperImageEffects.CompileShader(), WallpaperImageEffects.CompileAdvancedShader() })
      Require(code.Length > 16 && code.Length <= 65536 && code[0] == 0 && code[1] == 2 && code[2] == 255 && code[3] == 255,
        "An image effect failed to compile as a bounded PS 2.0 shader.");
    Require(ReferenceEquals(WallpaperImageEffects.CompileAdvancedShader(), WallpaperImageEffects.CompileAdvancedShader()),
      "Selective-tone shader bytecode is not cached.");
    var p = WallpaperPresentation.Default;
    var options = new[]
    {
      p, p with { Exposure = -5 }, p with { Exposure = 5 }, p with { Exposure = .75 },
      p with { Temperature = -100 }, p with { Temperature = 100 }, p with { Tint = -100 }, p with { Tint = 100 },
      p with { Highlights = -100 }, p with { Highlights = 100 }, p with { Shadows = -100 }, p with { Shadows = 100 },
      p with { Whites = -100 }, p with { Whites = 100 }, p with { Blacks = -100 }, p with { Blacks = 100 },
      p with { Vibrance = -100 }, p with { Vibrance = 100 },
      p with { Exposure = .45, Temperature = 37, Tint = -23, Highlights = -58, Shadows = 48,
        Whites = -17, Blacks = 24, Vibrance = 43, Brightness = -8, Contrast = 19, Saturation = 11, Hue = 17, Gamma = 1.4 },
      p with { Exposure = -1.2, Temperature = -61, Tint = 59, Highlights = 81, Shadows = -31,
        Whites = 33, Blacks = -46, Vibrance = -72, Brightness = 14, Contrast = -24, Saturation = -17, Hue = -64, Gamma = .7 },
    };
    var colors = new[] { DrawingColor.Black, DrawingColor.White, DrawingColor.FromArgb(255, 64, 64, 64),
      DrawingColor.FromArgb(255, 192, 192, 192), DrawingColor.FromArgb(255, 61, 112, 203), DrawingColor.FromArgb(255, 226, 82, 31),
      DrawingColor.FromArgb(147, 61, 112, 203), DrawingColor.FromArgb(73, 226, 82, 31),
      DrawingColor.FromArgb(1, 98, 44, 186), DrawingColor.FromArgb(0, 98, 44, 186) };
    foreach (var color in colors)
    {
      var visual = new WpfControls.Border { Width = 16, Height = 16,
        Background = new WpfMedia.SolidColorBrush(WpfMedia.Color.FromArgb(color.A, color.R, color.G, color.B)) };
      var input = Render(visual);
      // WPF's source texture is premultiplied BGRA8. Compare the CPU with
      // that actual input (not unrepresentable hidden straight-RGB values).
      int Straight(byte channel) => input[3] == 0 ? 0 : (int)Math.Clamp(Math.Round(channel * 255d / input[3]), 0, 255);
      var effectiveSource = DrawingColor.FromArgb(input[3], Straight(input[2]), Straight(input[1]), Straight(input[0]));
      foreach (var value in options)
      {
        WallpaperImageEffects.ApplyTo(visual, value);
        var actual = Render(visual);
        var expected = WallpaperImageEffects.TransformPixel(effectiveSource, value);
        int Premultiply(int channel) => (int)Math.Round(channel * expected.A / 255d);
        Require(actual[3] == input[3] && Math.Abs(actual[2] - Premultiply(expected.R)) <= 3 &&
          Math.Abs(actual[1] - Premultiply(expected.G)) <= 3 && Math.Abs(actual[0] - Premultiply(expected.B)) <= 3,
          $"A10 CPU/shader mismatch for {color}, {value}: actual BGRA {string.Join(',', actual)}, expected straight {expected}.");
      }
      WallpaperImageEffects.ApplyTo(visual, p);
      Require(visual.Effect is null && Render(visual).SequenceEqual(input), "Returning to neutral changed the off-screen source pixels.");
    }
  }

  private static byte[] Render(Wpf.FrameworkElement visual)
  {
    visual.Measure(new Wpf.Size(16, 16)); visual.Arrange(new Wpf.Rect(0, 0, 16, 16)); visual.UpdateLayout();
    var bitmap = new WpfImaging.RenderTargetBitmap(16, 16, 96, 96, WpfMedia.PixelFormats.Pbgra32);
    bitmap.Render(visual);
    var pixel = new byte[4]; bitmap.CopyPixels(new Wpf.Int32Rect(8, 8, 1, 1), pixel, 4, 0); return pixel;
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }
}
