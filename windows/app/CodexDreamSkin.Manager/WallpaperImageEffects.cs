using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using DrawingColor = System.Drawing.Color;

namespace CodexDreamSkin.Manager;

// Shared by still images, videos, the native wallpaper and live previews.
// Order: exposure/white-balance gains -> legacy hue/saturation/contrast and
// brightness -> selective tones -> vibrance -> legacy gamma -> display mapping. The adjustments
// operate on normalized display RGB; they do not implement Adobe algorithms.
// Neutral settings bypass all effects, and zero selective adjustments retain
// the original shader and CPU arithmetic for existing saved presentations.
internal static class WallpaperImageEffects
{
  internal readonly record struct Parameters(Point3D Red, Point3D Green, Point3D Blue, double Bias,
    double InverseGamma, Point4D Tones, double Vibrance, System.Windows.Point DisplayMapping);
  private static readonly Lazy<byte[]> CompiledShader = new(() => CompileShaderCore(advanced: false));
  private static readonly Lazy<byte[]> AdvancedCompiledShader = new(() => CompileShaderCore(advanced: true));
  private static readonly Lazy<PixelShader> SharedShader = new(() => CreateShader(advanced: false));
  private static readonly Lazy<PixelShader> SharedAdvancedShader = new(() => CreateShader(advanced: true));
  private static readonly Lazy<byte[]> MappedCompiledShader = new(() => CompileShaderCore(advanced: false, mapped: true));
  private static readonly Lazy<byte[]> MappedAdvancedCompiledShader = new(() => CompileShaderCore(advanced: true, mapped: true));
  private static readonly Lazy<PixelShader> SharedMappedShader = new(() => CreateShader(advanced: false, mapped: true));
  private static readonly Lazy<PixelShader> SharedMappedAdvancedShader = new(() => CreateShader(advanced: true, mapped: true));
  private static readonly Lazy<double[]> LightReadingGray = new(() => Enumerable.Range(0, 101).Select(FindLightReadingGray).ToArray());

  internal static bool IsNeutral(WallpaperPresentation value) => value.Brightness == 0 && value.Contrast == 0 &&
    value.Saturation == 0 && value.Hue == 0 && value.Gamma == 1 && value.Exposure == 0 &&
    value.Temperature == 0 && value.Tint == 0 && !HasSelectiveAdjustments(value) && !HasDisplayMapping(value);

  private static bool HasSelectiveAdjustments(WallpaperPresentation value) => value.Highlights != 0 ||
    value.Shadows != 0 || value.Whites != 0 || value.Blacks != 0 || value.Vibrance != 0;

  private static bool HasDisplayMapping(WallpaperPresentation value) => DisplayMappingFor(value) != new System.Windows.Point(1, 0);

  internal static System.Windows.Point DisplayMappingFor(WallpaperPresentation value)
  {
    value.Validate();
    // These are explicit approximations of a uniform client background, not
    // samples of user content. A single constant cannot separate client text,
    // cards, antialiasing or differently colored panels from that background.
    const double readingStrength = .55;
    switch (value.DisplayMode)
    {
      case WallpaperDisplayMode.Original: return new(1, 0);
      case WallpaperDisplayMode.DarkReadingPriority: return new(1 - readingStrength, 0);
      case WallpaperDisplayMode.LightReadingPriority: return new(1 - readingStrength, readingStrength * LightReadingGray.Value[value.RevealPercent]);
      case WallpaperDisplayMode.DarkWallpaperPriority:
      case WallpaperDisplayMode.LightWallpaperPriority:
        var alpha = WallpaperPresentation.WindowAlphaForReveal(value.RevealPercent) / 255d;
        var reveal = 1 - alpha;
        if (reveal <= 0 || alpha == 0) return new(1, 0);
        var background = value.DisplayMode == WallpaperDisplayMode.DarkWallpaperPriority ? 32 / 255d : 1;
        return new(1 / reveal, -alpha * background / reveal);
      default: throw new ArgumentOutOfRangeException(nameof(value.DisplayMode));
    }
  }

  private static double FindLightReadingGray(int revealPercent)
  {
    // White underlays also whiten the client's black text. For an idealized
    // black-on-white client, find the uniform sRGB gray with the highest
    // composited luminance ratio, then reduce wallpaper variation toward it.
    // Real client content has other colors; this is not a readability promise.
    var alpha = WallpaperPresentation.WindowAlphaForReveal(revealPercent) / 255d;
    if (alpha is 0 or 1) return 65 / 255d;
    var reveal = 1 - alpha;
    var best = 0d; var bestRatio = 0d;
    for (var level = 0; level <= 255; level++)
    {
      var gray = level / 255d;
      var ratio = (Linear(alpha + reveal * gray) + .05) / (Linear(reveal * gray) + .05);
      if (ratio > bestRatio) { bestRatio = ratio; best = gray; }
    }
    return best;
    static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
  }

  internal static DrawingColor CanvasBackground(WallpaperPresentation value)
  {
    var mapping = DisplayMappingFor(value);
    var level = (int)Math.Clamp(Math.Round(Math.Clamp(mapping.Y, 0, 1) * 255), 0, 255);
    return DrawingColor.FromArgb(level, level, level);
  }

  internal static Parameters Calculate(WallpaperPresentation value)
  {
    value.Validate();
    var angle = value.Hue * Math.PI / 180;
    var cosine = Math.Cos(angle);
    var sine = Math.Sin(angle);
    // SVG/CSS hue rotation around the luminance axis. The matrix is prepared
    // on the CPU; the shader requires no trigonometry or dynamic branching.
    var hue = new[,]
    {
      { .213 + .787 * cosine - .213 * sine, .715 - .715 * cosine - .715 * sine, .072 - .072 * cosine + .928 * sine },
      { .213 - .213 * cosine + .143 * sine, .715 + .285 * cosine + .140 * sine, .072 - .072 * cosine - .283 * sine },
      { .213 - .213 * cosine - .787 * sine, .715 - .715 * cosine + .715 * sine, .072 + .928 * cosine + .072 * sine },
    };
    var saturation = 1 + value.Saturation / 100d;
    var luminance = new[] { .2126, .7152, .0722 };
    var contrast = 1 + value.Contrast / 100d;
    var matrix = new double[3, 3];
    for (var row = 0; row < 3; row++)
      for (var column = 0; column < 3; column++)
        for (var term = 0; term < 3; term++)
          matrix[row, column] += contrast * ((1 - saturation) * luminance[term] +
            (row == term ? saturation : 0)) * hue[term, column];
    // One EV doubles the normalized RGB signal before clipping. Positive
    // temperature warms red versus blue; positive tint shifts green toward
    // magenta. Precomputation keeps all three out of the PS 2.0 instruction
    // budget and leaves every legacy coefficient exact when they are zero.
    var warm = value.Temperature / 100d;
    var tint = value.Tint / 100d;
    var gains = new[] { Math.Pow(2, value.Exposure + .5 * warm + .25 * tint),
      Math.Pow(2, value.Exposure - .5 * tint), Math.Pow(2, value.Exposure - .5 * warm + .25 * tint) };
    for (var row = 0; row < 3; row++)
      for (var column = 0; column < 3; column++) matrix[row, column] *= gains[column];
    return new Parameters(new(matrix[0, 0], matrix[0, 1], matrix[0, 2]),
      new(matrix[1, 0], matrix[1, 1], matrix[1, 2]), new(matrix[2, 0], matrix[2, 1], matrix[2, 2]),
      value.Brightness / 100d + (1 - contrast) / 2, 1 / value.Gamma,
      new(value.Highlights / 200d, value.Shadows / 200d, value.Whites / 400d, value.Blacks / 400d),
      value.Vibrance / 100d, DisplayMappingFor(value));
  }

  internal static DrawingColor TransformPixel(DrawingColor source, WallpaperPresentation value)
  {
    var parameters = Calculate(value);
    double Channel(Point3D row) => Math.Pow(Math.Clamp(row.X * source.R / 255d +
      row.Y * source.G / 255d + row.Z * source.B / 255d + parameters.Bias, 0, 1), parameters.InverseGamma);
    var mapped = parameters.DisplayMapping != new System.Windows.Point(1, 0);
    double Display(double channel) => mapped ? Math.Clamp(channel * parameters.DisplayMapping.X + parameters.DisplayMapping.Y, 0, 1) : channel;
    int Byte(Point3D row) => (int)Math.Clamp(Math.Round(Display(Channel(row)) * 255), 0, 255);
    if (!HasSelectiveAdjustments(value))
      return DrawingColor.FromArgb(source.A, Byte(parameters.Red), Byte(parameters.Green), Byte(parameters.Blue));
    double Linear(Point3D row) => Math.Clamp(row.X * source.R / 255d +
      row.Y * source.G / 255d + row.Z * source.B / 255d + parameters.Bias, 0, 1);
    var red = Linear(parameters.Red); var green = Linear(parameters.Green); var blue = Linear(parameters.Blue);
    var luminance = .2126 * red + .7152 * green + .0722 * blue;
    var low = 1 - luminance;
    var middle = 4 * luminance * low;
    var highSquared = luminance * luminance; var lowSquared = low * low;
    // Highlights/shadows vanish at both endpoints. Whites/blacks use fourth
    // powers to concentrate their action near white/black respectively.
    var delta = parameters.Tones.X * middle * luminance + parameters.Tones.Y * middle * low +
      parameters.Tones.Z * highSquared * highSquared + parameters.Tones.W * lowSquared * lowSquared;
    red = Math.Clamp(red + delta, 0, 1); green = Math.Clamp(green + delta, 0, 1); blue = Math.Clamp(blue + delta, 0, 1);
    luminance = .2126 * red + .7152 * green + .0722 * blue;
    var chroma = Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue));
    // Even vivid colors retain a quarter of the adjustment, while muted
    // colors get more. Gray stays gray, and negative vibrance also reduces
    // strongly saturated colors rather than leaving them unchanged.
    var amount = parameters.Vibrance * (1 - .75 * chroma);
    int AdjustedByte(double channel) => (int)Math.Clamp(Math.Round(Display(Math.Pow(
      Math.Clamp(channel + (channel - luminance) * amount, 0, 1), parameters.InverseGamma)) * 255), 0, 255);
    return DrawingColor.FromArgb(source.A, AdjustedByte(red), AdjustedByte(green), AdjustedByte(blue));
  }

  internal static void ApplyTo(FrameworkElement canvas, WallpaperPresentation value)
  {
    value.Validate();
    if (IsNeutral(value)) { canvas.Effect = null; return; }
    var advanced = HasSelectiveAdjustments(value);
    var mapped = HasDisplayMapping(value);
    var effect = canvas.Effect as ColorAdjustmentEffect;
    if (effect is null || effect.Advanced != advanced || effect.Mapped != mapped) effect = new ColorAdjustmentEffect(advanced, mapped);
    effect.SetParameters(Calculate(value));
    canvas.Effect = effect;
  }

  internal static byte[] CompileShader() => CompiledShader.Value;
  internal static byte[] CompileAdvancedShader() => AdvancedCompiledShader.Value;
  internal static byte[] CompileMappedShader(bool advanced) => advanced ? MappedAdvancedCompiledShader.Value : MappedCompiledShader.Value;

  private static byte[] CompileShaderCore(bool advanced, bool mapped = false)
  {
    // Only this embedded source reaches the compiler. No external HLSL,
    // include files, downloaded bytecode, or compiler binaries are accepted.
    const string legacySource = """
      sampler2D inputImage : register(s0);
      float3 redRow : register(c0);
      float3 greenRow : register(c1);
      float3 blueRow : register(c2);
      float bias : register(c3);
      float inverseGamma : register(c4);
      float4 main(float2 uv : TEXCOORD) : COLOR
      {
        float4 sample = tex2D(inputImage, uv);
        float3 rgb = sample.rgb / max(sample.a, 0.000001);
        float3 adjusted = float3(dot(redRow, rgb), dot(greenRow, rgb), dot(blueRow, rgb)) + bias;
        adjusted = pow(saturate(adjusted), inverseGamma);
        return float4(adjusted * sample.a, sample.a);
      }
      """;
    const string advancedSource = """
      sampler2D inputImage : register(s0);
      float3 redRow : register(c0);
      float3 greenRow : register(c1);
      float3 blueRow : register(c2);
      float bias : register(c3);
      float inverseGamma : register(c4);
      float4 tones : register(c5);
      float vibrance : register(c6);
      float4 main(float2 uv : TEXCOORD) : COLOR
      {
        float4 sample = tex2D(inputImage, uv);
        float3 rgb = sample.rgb / max(sample.a, 0.000001);
        float3 adjusted = saturate(float3(dot(redRow, rgb), dot(greenRow, rgb), dot(blueRow, rgb)) + bias);
        float luminance = dot(adjusted, float3(.2126, .7152, .0722));
        float2 zones = float2(luminance, 1 - luminance);
        float2 squared = zones * zones;
        float middle = 4 * zones.x * zones.y;
        float delta = dot(float4(middle * zones, squared * squared), tones);
        adjusted = saturate(adjusted + delta);
        luminance = dot(adjusted, float3(.2126, .7152, .0722));
        float chroma = max(adjusted.r, max(adjusted.g, adjusted.b)) - min(adjusted.r, min(adjusted.g, adjusted.b));
        float amount = vibrance * (1 - .75 * chroma);
        adjusted = saturate(adjusted + (adjusted - luminance) * amount);
        adjusted = pow(adjusted, inverseGamma);
        return float4(adjusted * sample.a, sample.a);
      }
      """;
    var source = advanced ? advancedSource : legacySource;
    // Keep both A10 shader sources byte-for-byte unchanged for Original. The
    // optional affine map adds bounded arithmetic after all color edits.
    if (mapped) source = source.Replace("float4 main(", "float2 displayMapping : register(c7);\nfloat4 main(", StringComparison.Ordinal)
      .Replace("return float4(adjusted * sample.a, sample.a);",
        "adjusted = saturate(adjusted * displayMapping.x + displayMapping.y);\nreturn float4(adjusted * sample.a, sample.a);", StringComparison.Ordinal);
    var bytes = Encoding.UTF8.GetBytes(source);
    IShaderBlob? code = null;
    IShaderBlob? errors = null;
    try
    {
      // PS 2.0 uses the Direct3D 9 sampler2D/tex2D language. /Ges rejects
      // that legacy syntax, while its suggested Texture2D/SamplerState
      // replacement targets newer shader models that WPF cannot use here.
      // Default flags retain normal bytecode validation and optimization;
      // neither SKIP_VALIDATION nor the 5_0 compatibility flag is enabled.
      var result = D3DCompile(bytes, (nuint)bytes.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
        "main", "ps_2_0", 0, 0, out code, out errors);
      if (result < 0 || code is null)
      {
        var detail = errors is null ? string.Empty : ReadBlobText(errors);
        throw new InvalidOperationException("无法初始化壁纸色彩效果。" + detail, Marshal.GetExceptionForHR(result));
      }
      var length = checked((int)code.GetBufferSize());
      if (length is <= 0 or > 65536) throw new InvalidDataException("壁纸色彩着色器大小无效。");
      var compiled = new byte[length];
      Marshal.Copy(code.GetBufferPointer(), compiled, 0, length);
      return compiled;
    }
    catch (DllNotFoundException exception)
    { throw new InvalidOperationException("Windows 缺少系统图形编译组件，无法应用色彩效果。", exception); }
    finally
    {
      if (code is not null) Marshal.FinalReleaseComObject(code);
      if (errors is not null) Marshal.FinalReleaseComObject(errors);
    }
  }

  private static PixelShader CreateShader(bool advanced, bool mapped = false)
  {
    var shader = new PixelShader { ShaderRenderMode = ShaderRenderMode.Auto };
    using var stream = new MemoryStream(mapped ? CompileMappedShader(advanced) : advanced ? CompileAdvancedShader() : CompileShader(), writable: false);
    shader.SetStreamSource(stream);
    shader.Freeze();
    return shader;
  }

  private static string ReadBlobText(IShaderBlob blob)
  {
    var length = (int)Math.Min((ulong)blob.GetBufferSize(), 8192UL);
    var bytes = new byte[length];
    Marshal.Copy(blob.GetBufferPointer(), bytes, 0, length);
    return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
  }

  private sealed class ColorAdjustmentEffect : ShaderEffect
  {
    public bool Advanced { get; }
    public bool Mapped { get; }
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty(
      nameof(Input), typeof(ColorAdjustmentEffect), 0);
    public static readonly DependencyProperty RedProperty = DependencyProperty.Register(nameof(Red), typeof(Point3D),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(new Point3D(1, 0, 0), PixelShaderConstantCallback(0)));
    public static readonly DependencyProperty GreenProperty = DependencyProperty.Register(nameof(Green), typeof(Point3D),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(new Point3D(0, 1, 0), PixelShaderConstantCallback(1)));
    public static readonly DependencyProperty BlueProperty = DependencyProperty.Register(nameof(Blue), typeof(Point3D),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(new Point3D(0, 0, 1), PixelShaderConstantCallback(2)));
    public static readonly DependencyProperty BiasProperty = DependencyProperty.Register(nameof(Bias), typeof(double),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(0d, PixelShaderConstantCallback(3)));
    public static readonly DependencyProperty InverseGammaProperty = DependencyProperty.Register(nameof(InverseGamma), typeof(double),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(1d, PixelShaderConstantCallback(4)));
    public static readonly DependencyProperty TonesProperty = DependencyProperty.Register(nameof(Tones), typeof(Point4D),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(5)));
    public static readonly DependencyProperty VibranceProperty = DependencyProperty.Register(nameof(Vibrance), typeof(double),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(0d, PixelShaderConstantCallback(6)));
    public static readonly DependencyProperty DisplayMappingProperty = DependencyProperty.Register(nameof(DisplayMapping), typeof(System.Windows.Point),
      typeof(ColorAdjustmentEffect), new UIPropertyMetadata(new System.Windows.Point(1, 0), PixelShaderConstantCallback(7)));
    public System.Windows.Media.Brush? Input
    { get => (System.Windows.Media.Brush?)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public Point3D Red { get => (Point3D)GetValue(RedProperty); set => SetValue(RedProperty, value); }
    public Point3D Green { get => (Point3D)GetValue(GreenProperty); set => SetValue(GreenProperty, value); }
    public Point3D Blue { get => (Point3D)GetValue(BlueProperty); set => SetValue(BlueProperty, value); }
    public double Bias { get => (double)GetValue(BiasProperty); set => SetValue(BiasProperty, value); }
    public double InverseGamma { get => (double)GetValue(InverseGammaProperty); set => SetValue(InverseGammaProperty, value); }
    public Point4D Tones { get => (Point4D)GetValue(TonesProperty); set => SetValue(TonesProperty, value); }
    public double Vibrance { get => (double)GetValue(VibranceProperty); set => SetValue(VibranceProperty, value); }
    public System.Windows.Point DisplayMapping { get => (System.Windows.Point)GetValue(DisplayMappingProperty); set => SetValue(DisplayMappingProperty, value); }
    public ColorAdjustmentEffect(bool advanced, bool mapped)
    {
      Advanced = advanced;
      Mapped = mapped;
      PixelShader = mapped ? advanced ? SharedMappedAdvancedShader.Value : SharedMappedShader.Value :
        advanced ? SharedAdvancedShader.Value : SharedShader.Value;
      foreach (var property in new[] { InputProperty, RedProperty, GreenProperty, BlueProperty, BiasProperty, InverseGammaProperty, TonesProperty, VibranceProperty })
        UpdateShaderValue(property);
      if (mapped) UpdateShaderValue(DisplayMappingProperty);
    }
    public void SetParameters(Parameters parameters)
    {
      Red = parameters.Red; Green = parameters.Green; Blue = parameters.Blue;
      Bias = parameters.Bias; InverseGamma = parameters.InverseGamma;
      Tones = parameters.Tones; Vibrance = parameters.Vibrance;
      if (Mapped) DisplayMapping = parameters.DisplayMapping;
    }
  }

  [ComImport, Guid("8ba5fb08-5195-40e2-ac58-0d989c3a0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface IShaderBlob
  {
    [PreserveSig] IntPtr GetBufferPointer();
    [PreserveSig] nuint GetBufferSize();
  }

  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
  private static extern int D3DCompile(byte[] source, nuint sourceSize, IntPtr sourceName,
    IntPtr defines, IntPtr include, [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
    [MarshalAs(UnmanagedType.LPStr)] string target, uint flags1, uint flags2,
    out IShaderBlob? code, out IShaderBlob? errors);
}
