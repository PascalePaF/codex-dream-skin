using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal static partial class WallpaperVideoEncoder
{
  private static readonly Guid AdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
  private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
  private static readonly Guid Hevc = new("43564548-0000-0010-8000-00aa00389b71");
  private static readonly Guid Rotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
  private static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
  private static readonly Guid[] ColorAttributes = [TransferFunction,
    new("dbfbe4d7-0740-4ee0-8192-850ab0e21935"), new("3e23d450-2c75-4d25-a00e-b91670d12327"),
    new("c21b8ee5-b956-4071-8daf-325edf5cab11")];

  private static readonly Guid Audio = new("73647561-0000-0010-8000-00aa00389b71");
  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  private delegate int SelectStream(IntPtr self, uint index, int selected);

  private readonly record struct PlaybackFormat(Size Size, ulong Rate, long DurationTicks, bool HasAudio, bool IsHevc)
  {
    public double Fps => (Rate >> 32) / (double)(uint)Rate;
    public PlaybackInfo Info => new(Size, TimeSpan.FromTicks(DurationTicks), Fps, HasAudio) { IsHevc = IsHevc };
    public PlaybackInfo SourceInfo(string path) => HasAudio
      ? Info with { VideoFrames = Mp4PlaybackTiming.VideoFrames(path, Info.Duration, Fps) }
      : Info;
  }

  // Accept a single video, optionally accompanied by one audio track in either
  // order. Do not treat an alternate video, subtitles or unknown streams as audio.
  private static PlaybackFormat? GetPlaybackFormat(Com reader, Com media)
  {
    const int InvalidStreamNumber = unchecked((int)0xc00d36b3);
    bool hasVideo = false, hasAudio = false;
    for (uint index = 0; index <= 2; index++)
    {
      int hr = Call<GetNativeType>(reader, 5)(reader.Handle, index, 0, out var track);
      using var type = track != IntPtr.Zero ? new Com(track) : null;
      if (hr == InvalidStreamNumber) break;
      if (hr < 0 || type == null || index == 2) return null;
      var major = GetGuid(type, MajorType);
      if (major == Video && !hasVideo) hasVideo = true;
      else if (major == Audio && !hasAudio) hasAudio = true;
      else return null;
    }
    var codec = GetGuid(media, Subtype);
    bool hevc = codec == Hevc;
    if (!hasVideo || (!hevc && codec != H264) || GetOptional32(media, Rotation) is > 0 ||
        GetOptional32(media, Interlace) is > 2 and not 7 ||
        !PlaybackColorSupported(hevc, GetOptional32(media, Profile), GetOptional32(media, TransferFunction))) return null;
    var aspectKey = PixelAspect;
    if (Call<Read64>(media, 8)(media.Handle, ref aspectKey, out var aspect) >= 0 &&
        ((uint)aspect == 0 || (aspect >> 32) != (uint)aspect)) return null;
    var dims = Get64(media, FrameSize);
    var size = new Size(checked((int)(dims >> 32)), checked((int)(dims & uint.MaxValue)));
    if (size.Width > 8192 || size.Height > 8192 || (long)size.Width * size.Height > 8192L * 4320)
      throw new PlaybackLimitException("画面超出 8K 播放副本上限，保留原片");
    if (size.Width <= 0 || size.Height <= 0) return null;
    var area = VisibleOriginalArea(media, size.Width, size.Height, size);
    if (!ValidPlaybackArea(size, area, hevc)) return null;
    size = area.Size;
    var rate = Get64(media, FrameRate);
    if ((uint)rate == 0 || (rate >> 32) / (double)(uint)rate is < 1 or > 120)
      throw new PlaybackLimitException("帧率不在 1 至 120 fps 范围内，保留原片");
    var key = Duration;
    Check(Call<GetPresentation>(reader, 12)(reader.Handle, uint.MaxValue, ref key, out var value), "读取播放视频时长");
    try
    {
      if (value.Kind != 21 || value.Integer <= 0) return null;
      if (value.Integer > TimeSpan.FromMinutes(5).Ticks)
        throw new PlaybackLimitException("视频超过 5 分钟，保留原片");
      return new(size, rate, value.Integer, hasAudio, hevc);
    }
    finally { Native.PropVariantClear(ref value); }
  }

  // Main/Main10 SDR only. Do not map an unknown, PQ or HLG transfer to 8-bit SDR.
  internal static bool PlaybackColorSupported(bool hevc, uint? profile, uint? transfer) =>
    hevc ? profile is 1 or 2 && transfer is 5 or 7 :
      profile is not > 100 && transfer is not >= 12;

  // An HEVC decoder may align the frame to 64 pixels. The native reader
  // resizes from the declared aperture. Do not infer a crop from the aspect ratio.
  internal static bool ValidPlaybackArea(Size coded, Rectangle area, bool hevc) =>
    area.Location == Point.Empty && area.Width > 0 && area.Height > 0 &&
    (area.Size == coded || (hevc && (area.Height & 1) == 0 && (area.Width & 1) == 0 &&
      coded.Width - area.Width is >= 0 and < 64 && coded.Height - area.Height is >= 0 and < 64));

  private static uint? GetOptional32(Com type, Guid key) =>
    Call<Read32>(type, 7)(type.Handle, ref key, out var value) >= 0 ? value : null;

  private static Com OpenPlaybackReader(string path, bool resize)
  {
    using var attrs = Attributes();
    if (resize)
    {
      Set32(attrs, AdvancedVideoProcessing, 1);
      // A 4K transcode runs beside the live player. Keep the decoder's
      // read-ahead short without changing frame timestamps or encoder quality.
      Set32(attrs, LowLatency, 1);
    }
    Check(Native.MFCreateSourceReaderFromURL(path, attrs.Handle, out var ptr), "打开本地播放视频");
    return new Com(ptr);
  }

  private static Com NativeVideoType(Com reader)
  {
    Check(Call<GetNativeType>(reader, 5)(reader.Handle, VideoStream, 0, out var ptr), "读取本地视频轨道");
    return new Com(ptr);
  }

  internal readonly record struct PlaybackInfo(Size Size, TimeSpan Duration, double Fps, bool HasAudio)
  {
    internal bool IsHevc { get; init; }
    internal bool HighMemoryDecode => IsHevc && (long)Size.Width * Size.Height >= 3840L * 2160;
    internal int? VideoFrames { get; init; }
    internal bool CoversVideo(int frames) => frames > 0 && (VideoFrames is { } expected
      ? frames == expected
      : Math.Abs(frames * (TimeSpan.TicksPerSecond / Fps) - Duration.Ticks) <= TimeSpan.TicksPerSecond / Fps + 10);
    internal bool MatchesSilentCopy(PlaybackInfo copy, Size wanted) =>
      !copy.IsHevc && !copy.HasAudio && copy.Size == wanted && Math.Abs(copy.Fps - Fps) < .01 &&
      (VideoFrames is { } expected
        ? Math.Abs(copy.Duration.TotalSeconds * Fps - expected) < .5
        : Math.Abs((copy.Duration - Duration).Ticks) <= TimeSpan.TicksPerSecond / Fps + 10);
  }

  // Read native track metadata without allocating a decoder or reading any video samples.
  internal static PlaybackInfo? GetPlaybackInfo(string source)
  {
    using var runtime = new MediaRuntime();
    using var reader = OpenPlaybackReader(source, false);
    using var native = NativeVideoType(reader);
    return GetPlaybackFormat(reader, native)?.SourceInfo(source);
  }

  internal static bool CreatePlaybackProxy(string source, Size original, Size outputSize, string destination,
    bool allowMutedAudio, CancellationToken token, out TimeSpan copyDuration)
  {
    copyDuration = default;
    token.ThrowIfCancellationRequested();
    using var runtime = new MediaRuntime();
    using var reader = OpenPlaybackReader(source, true);
    using var native = NativeVideoType(reader);
    if (GetPlaybackFormat(reader, native) is not { } format || format.Size != original ||
        (format.HasAudio && !allowMutedAudio)) return false;
    // Deselect before reading any samples. Otherwise the reader can accumulate
    // a queue of audio samples for the entire movie while only video is drained.
    if (format.HasAudio)
      Check(Call<SelectStream>(reader, 4)(reader.Handle, AudioStream, 0), "仅解码播放副本的视频轨道");
    using var resized = VideoType(outputSize.Width, outputSize.Height, Nv12);
    Set64(resized, FrameRate, format.Rate);
    foreach (var key in ColorAttributes)
      if (GetOptional32(native, key) is uint value) Set32(resized, key, value);
    Check(Call<ReaderSetType>(reader, 7)(reader.Handle, VideoStream, IntPtr.Zero, resized.Handle), "设置播放副本的显示尺寸");
    Check(Call<GetCurrentType>(reader, 6)(reader.Handle, VideoStream, out var proposedPtr), "核对播放副本的目标尺寸");
    using var proposed = new Com(proposedPtr);
    if (GetGuid(proposed, Subtype) != Nv12 ||
        Get64(proposed, FrameSize) != (((ulong)outputSize.Width << 32) | (uint)outputSize.Height)) return false;
    // The sink is closed before reopening for validation, including on cancellation.
    var info = format.SourceInfo(source);
    EncodePlaybackSamples(reader, format, info, outputSize, destination, token);
    token.ThrowIfCancellationRequested();
    using var verify = OpenPlaybackReader(destination, false);
    using var encoded = NativeVideoType(verify);
    if (GetPlaybackFormat(verify, encoded) is not { } result || !info.MatchesSilentCopy(result.Info, outputSize)) return false;
    copyDuration = result.Info.Duration;
    return true;
  }

  private static void EncodePlaybackSamples(Com reader, PlaybackFormat format, PlaybackInfo info, Size size,
    string destination, CancellationToken token)
  {
    // Some decoders finish negotiating the resized NV12 format only on the
    // first sample. Pin and validate that type before creating the writer.
    token.ThrowIfCancellationRequested();
    Check(Call<ReadSample>(reader, 9)(reader.Handle, VideoStream, 0, out _, out var flags, out var stamp, out var samplePtr), "读取播放视频首帧");
    using var firstSample = samplePtr == IntPtr.Zero ? null : new Com(samplePtr);
    if ((flags & ~(uint)(2 | 0x20 | 256)) != 0)
      throw new InvalidDataException("播放视频首帧的轨道无效。");
    if ((flags & 0x20) != 0)
    {
      using var native = NativeVideoType(reader);
      if (GetPlaybackFormat(reader, native) != format) throw new InvalidDataException("原片的播放格式发生改变。");
    }
    Check(Call<GetCurrentType>(reader, 6)(reader.Handle, VideoStream, out var actualPtr), "核对播放副本的像素格式");
    using var actual = new Com(actualPtr);
    var dimensions = ((ulong)size.Width << 32) | (uint)size.Height;
    var rate = Get64(actual, FrameRate);
    if (GetGuid(actual, MajorType) != Video || GetGuid(actual, Subtype) != Nv12 ||
        Get64(actual, FrameSize) != dimensions || (uint)rate == 0 ||
        (rate >> 32) * (uint)format.Rate != (format.Rate >> 32) * (uint)rate ||
        GetOptional32(actual, Rotation) is > 0 || GetOptional32(actual, TransferFunction) is >= 12 ||
        VisibleOriginalArea(actual, size.Width, size.Height, size) != new Rectangle(Point.Empty, size))
      throw new InvalidDataException("解码器返回了不同的播放尺寸或格式。");
    using var attrs = Attributes();
    Set32(attrs, HardwareTransforms, 1);
    SetGuid(attrs, ContainerType, Mp4Container);
    Check(Native.MFCreateFile(3, 1, 0, destination, out var streamPtr), "新建播放副本");
    using var stream = new Com(streamPtr);
    Check(Native.MFCreateSinkWriterFromURL(null, stream.Handle, attrs.Handle, out var writerPtr), "创建播放编码器");
    using var writer = new Com(writerPtr);
    using var output = VideoType(size.Width, size.Height, H264);
    Set64(output, FrameRate, format.Rate);
    Set32(output, AverageBitrate, (uint)Math.Clamp(size.Width * (double)size.Height * format.Fps * .26, 1_200_000, 28_000_000));
    Set32(output, Profile, 100);
    foreach (var key in ColorAttributes)
      if (GetOptional32(actual, key) is uint value) Set32(output, key, value);
    Check(Call<AddStream>(writer, 3)(writer.Handle, output.Handle, out var video), "设置播放副本的视频轨道");
    Check(Call<SetInput>(writer, 4)(writer.Handle, video, actual.Handle, IntPtr.Zero), "连接缩放后的视频");
    Check(Call<Simple>(writer, 5)(writer.Handle), "开始写入播放副本");
    var frameTicks = 10_000_000d / format.Fps;
    long first = -1, last = -1;
    int frames = 0;
    void Write(Com sample, long stamp)
    {
      token.ThrowIfCancellationRequested();
      if (first < 0) first = stamp;
      // Preserve real presentation times. Defer variable-rate or discontinuous
      // material to its source instead of re-timing frames to the average rate.
      if (first < 0 || stamp <= last || Math.Abs((stamp - first) - frames * frameTicks) > frameTicks * .25 + 10)
        throw new InvalidDataException("源视频使用可变帧率或不连续时间戳。");
      Check(Call<SetTime>(sample, 36)(sample.Handle, stamp - first), "保留播放时间");
      Check(Call<WriteSample>(writer, 6)(writer.Handle, video, sample.Handle), "写入播放视频帧");
      frames++;
      last = stamp;
      if (frames > 36_002) throw new PlaybackLimitException("视频帧数超过限制，保留原片");
      if (frames % 30 == 0 && new FileInfo(destination).Length > MaximumBytes)
        throw new PlaybackLimitException("播放副本超过 128 MiB，保留原片");
    }
    if (firstSample != null) { Write(firstSample, stamp); firstSample.Dispose(); }
    else if ((flags & 0x20) == 0) throw new InvalidDataException("播放视频缺少首帧。");
    while ((flags & 2) == 0)
    {
      token.ThrowIfCancellationRequested();
      Check(Call<ReadSample>(reader, 9)(reader.Handle, VideoStream, 0, out _, out flags, out stamp, out samplePtr), "读取播放视频帧");
      using var sample = samplePtr == IntPtr.Zero ? null : new Com(samplePtr);
      if ((flags & ~(uint)(2 | 256)) != 0) throw new InvalidDataException("视频中途改变了轨道或格式。");
      if (sample != null) Write(sample, stamp);
      else if ((flags & 2) == 0) throw new InvalidDataException("源视频含有未读取的间隔。");
    }
    if (!info.CoversVideo(frames))
      throw new InvalidDataException("播放副本未覆盖完整视频。");
    token.ThrowIfCancellationRequested();
    Check(Call<Simple>(writer, 11)(writer.Handle), "完成播放副本");
  }
}
