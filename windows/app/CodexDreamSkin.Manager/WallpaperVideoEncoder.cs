using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperRenderedVideo(string Path, int PixelWidth, int PixelHeight,
  double DurationSeconds, int FramesPerSecond, string Sha256);
internal sealed record WallpaperVideoInfo(int PixelWidth, int PixelHeight, double DurationSeconds,
  double FramesPerSecond, bool HasAudio, string? FirstFrameSha256 = null, string? LastFrameSha256 = null)
{
  public int? FirstTopRgb { get; init; }
  public int? FirstBottomRgb { get; init; }
  public double? FirstDecodedSeconds { get; init; }
  public double? LastDecodedSeconds { get; init; }
  public int? CapturedFrames { get; init; }
  public int? EncodedFrames { get; init; }
  public int? RepeatedSamples { get; init; }
  public double? CaptureWallSeconds { get; init; }
}
internal sealed record WallpaperVideoLayout(int Width, int Height, int CaptureWidth, int CaptureHeight);

// Windows SDK mfapi.h / mfobjects.h / mfreadwrite.h ABI. Encoding uses the
// installed Media Foundation H.264 implementation; no executable/download,
// microphone, loopback device or audio stream is opened.
internal static partial class WallpaperVideoEncoder
{
  internal const long MaximumBytes = 128L * 1024 * 1024;
  internal const int FramesPerSecond = 30;
  internal const int Bitrate = 24_000_000;
  internal const string FormatVersion = "h264-4k-fit-silent-v1";
  private const uint VideoStream = 0xfffffffc, AudioStream = 0xfffffffd;
  private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
  private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
  private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
  private static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71");
  private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");
  private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
  private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
  private static readonly Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
  private static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
  private static readonly Guid AverageBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
  private static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
  private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
  private static readonly Guid Duration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
  private static readonly Guid HardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
  private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
  private static readonly Guid ContainerType = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
  private static readonly Guid Mp4Container = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");

  internal static void ValidateSeconds(int seconds)
  { if (seconds is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(seconds), "场景视频时长需要为 1 至 30 秒。"); }

  internal static WallpaperVideoLayout Layout(int sourceWidth, int sourceHeight)
  {
    WallpaperWindowCapture.ValidateDimensions(sourceWidth, sourceHeight);
    var width = sourceWidth >= sourceHeight ? 3840 : 2160;
    var height = sourceWidth >= sourceHeight ? 2160 : 3840;
    var scale = Math.Min(width / (double)sourceWidth, height / (double)sourceHeight);
    var captureWidth = Math.Clamp((int)Math.Floor(sourceWidth * scale / 2) * 2, 2, width);
    var captureHeight = Math.Clamp((int)Math.Floor(sourceHeight * scale / 2) * 2, 2, height);
    return new(width, height, captureWidth, captureHeight);
  }

  internal static Task<WallpaperVideoInfo> RecordAsync(WallpaperCaptureTarget target, string temporaryPath,
    WallpaperVideoLayout layout, int seconds, Action verifyIdentity, CancellationToken token, IProgress<string>? progress) => Task.Run(() =>
  {
    ValidateSeconds(seconds); token.ThrowIfCancellationRequested();
    using var runtime = new MediaRuntime();
    var frameCount = checked(seconds * FramesPerSecond);
    var latest = new byte[checked(layout.CaptureWidth * layout.CaptureHeight * 4)];
    var canvas = new byte[checked(layout.Width * layout.Height * 4)];
    var gate = new object(); var received = false; var capturedFrames = 0; var previousSequence = -1; var repeatedSamples = 0;
    var clock = new Stopwatch(); var encodingClock = new Stopwatch();
    using var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
    using var firstFrame = new ManualResetEventSlim();
    using (var encoder = new Session(temporaryPath, layout.Width, layout.Height))
    {
      // Capture may run at the user's engine rate (for example 15 fps).
      // A single latest-frame mailbox decouples it from the 30 Hz encoder.
      // Repeating the latest frame preserves real time without changing the
      // engine's global FPS or accumulating an unbounded raw-frame queue.
      var producer = Task.Run(() =>
      {
        try
        {
          WallpaperWindowCapture.CaptureSequence(target, layout.CaptureWidth, layout.CaptureHeight, frame =>
          {
            verifyIdentity();
            lock (gate) { Buffer.BlockCopy(frame.BgraPixels, 0, latest, 0, latest.Length); received = true; capturedFrames++; }
            firstFrame.Set(); return false;
          }, TimeSpan.FromSeconds(seconds + 25), captureCancellation.Token);
        }
        finally { firstFrame.Set(); }
      }, CancellationToken.None);
      try
      {
        if (!firstFrame.Wait(TimeSpan.FromSeconds(15), token)) throw new TimeoutException("场景视频未取得首个有效帧。");
        bool hasFrame; lock (gate) { hasFrame = received; }
        if (!hasFrame) { producer.GetAwaiter().GetResult(); throw new InvalidDataException("场景录制没有有效首帧。"); }
        clock.Start();
        for (var index = 0; index < frameCount; index++)
        {
          verifyIdentity(); token.ThrowIfCancellationRequested();
          if (producer.IsCompleted) producer.GetAwaiter().GetResult();
          var due = TimeSpan.FromSeconds(index / (double)FramesPerSecond);
          var remaining = due - clock.Elapsed;
          if (remaining > TimeSpan.Zero && token.WaitHandle.WaitOne(remaining)) token.ThrowIfCancellationRequested();
          if (clock.Elapsed - due > TimeSpan.FromSeconds(1))
            throw new InvalidOperationException($"本机未能保持 4K / 30 帧编码速度（{index} 帧 / {clock.Elapsed.TotalSeconds:F2} 秒，编码 {encodingClock.Elapsed.TotalSeconds:F2} 秒），未保存加速或不完整视频。");
          lock (gate)
          {
            if (previousSequence == capturedFrames) repeatedSamples++;
            previousSequence = capturedFrames;
            if (latest.Length == canvas.Length) Buffer.BlockCopy(latest, 0, canvas, 0, latest.Length);
            else CopyLetterboxed(latest, layout.CaptureWidth, layout.CaptureHeight, canvas, layout.Width, layout.Height);
          }
          encodingClock.Start();
          try { encoder.WriteFrame(canvas, index, token); }
          finally { encodingClock.Stop(); }
          if ((index + 1) % FramesPerSecond == 0) progress?.Report($"正在录制 4K 视频：{(index + 1) / FramesPerSecond} / {seconds} 秒…");
        }
        token.ThrowIfCancellationRequested(); verifyIdentity();
        clock.Stop();
      }
      finally
      {
        captureCancellation.Cancel();
        try { producer.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (captureCancellation.IsCancellationRequested) { }
      }
      encoder.Complete(frameCount, token);
    }
    token.ThrowIfCancellationRequested();
    var info = InspectCore(temporaryPath, false, token);
    CheckExpected(info, layout.Width, layout.Height, seconds);
    return info with { CapturedFrames = capturedFrames, EncodedFrames = frameCount, RepeatedSamples = repeatedSamples,
      CaptureWallSeconds = clock.Elapsed.TotalSeconds };
  }, token);

  internal static void CopyLetterboxed(byte[] input, int width, int height, byte[] output, int outputWidth, int outputHeight)
  {
    if (width <= 0 || height <= 0 || width > outputWidth || height > outputHeight ||
        input.Length != checked(width * height * 4) || output.Length != checked(outputWidth * outputHeight * 4))
      throw new ArgumentException("场景视频比例缓冲区无效。");
    var x = (outputWidth - width) / 2; var y = (outputHeight - height) / 2;
    // The destination is initialized once to black and only the content
    // rectangle is overwritten. No cropping or per-frame resampling occurs.
    for (var row = 0; row < height; row++)
      Buffer.BlockCopy(input, row * width * 4, output, ((row + y) * outputWidth + x) * 4, width * 4);
  }

  internal static WallpaperVideoInfo Inspect(string path, bool verifyMotion = false, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested(); CheckFile(path);
    using var runtime = new MediaRuntime();
    return InspectCore(path, verifyMotion, token);
  }

  internal static void Validate(WallpaperRenderedVideo video, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    if (video.Sha256 is not { Length: 64 } || !video.Sha256.All(char.IsAsciiHexDigit) ||
        !Path.IsPathFullyQualified(video.Path) || !Path.GetFileName(video.Path).Equals(video.Sha256 + ".mp4", StringComparison.OrdinalIgnoreCase) ||
        video.FramesPerSecond != FramesPerSecond || !double.IsFinite(video.DurationSeconds) || video.DurationSeconds is < 1 or > 30 ||
        (video.PixelWidth, video.PixelHeight) is not ((3840, 2160) or (2160, 3840)))
      throw new InvalidDataException("本地场景视频记录无效。");
    CheckFile(video.Path);
    using (var input = new FileStream(video.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
    using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
    {
      var buffer = new byte[65536]; int count;
      while ((count = input.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
      if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(video.Sha256, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("本地场景视频哈希不符，请重新生成。");
    }
    CheckExpected(Inspect(video.Path, false, token), video.PixelWidth, video.PixelHeight, video.DurationSeconds);
  }

  private static void CheckExpected(WallpaperVideoInfo info, int width, int height, double seconds)
  {
    if (info.PixelWidth != width || info.PixelHeight != height || Math.Abs(info.FramesPerSecond - FramesPerSecond) > .05 ||
        Math.Abs(info.DurationSeconds - seconds) > .06 || info.HasAudio)
      throw new InvalidDataException("场景视频的尺寸、时长、帧率或无音轨校验失败。");
  }
  private static void CheckFile(string path)
  {
    if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("场景视频需要完整的 MP4 文件路径。");
    SettingsStore.EnsureNoReparsePoints(path);
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 16 or > MaximumBytes) throw new InvalidDataException("场景视频为空或超过 128 MiB。");
    Span<byte> header = stackalloc byte[12]; input.ReadExactly(header);
    if (!header.Slice(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidDataException("场景视频不是 MP4 容器。");
  }

  private static WallpaperVideoInfo InspectCore(string path, bool verifyMotion, CancellationToken token)
  {
    CheckFile(path);
    using var attributes = Attributes();
    Set32(attributes, new Guid("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d"), 1);
    Check(Native.MFCreateSourceReaderFromURL(path, attributes.Handle, out var readerPointer), "读取场景视频");
    using var reader = new Com(readerPointer);
    Check(Call<GetNativeType>(reader, 5)(reader.Handle, VideoStream, 0, out var mediaPointer), "读取场景视频格式");
    using var media = new Com(mediaPointer);
    var subtype = GetGuid(media, Subtype);
    if (subtype != H264) throw new InvalidDataException("场景视频不是 H.264 编码。");
    var dimensions = Get64(media, FrameSize); var rate = Get64(media, FrameRate);
    var width = checked((int)(dimensions >> 32)); var height = checked((int)(dimensions & uint.MaxValue));
    if (width <= 0 || height <= 0 || width > 3840 || height > 3840 || (long)width * height > 3840L * 2160)
      throw new InvalidDataException("场景视频解码尺寸超出 4K 有界缓冲区。");
    var denominator = (uint)rate;
    if (denominator == 0) throw new InvalidDataException("场景视频帧率无效。");
    var durationKey = Duration;
    Check(Call<GetPresentation>(reader, 12)(reader.Handle, 0xffffffff, ref durationKey, out var duration), "读取场景视频时长");
    double seconds;
    try
    {
      if (duration.Kind != 21 || duration.Integer <= 0 || duration.Integer > 31 * 10_000_000L)
        throw new InvalidDataException("场景视频时长超出限制。");
      seconds = duration.Integer / 10_000_000d;
    }
    finally { Native.PropVariantClear(ref duration); }
    var audioResult = Call<GetNativeType>(reader, 5)(reader.Handle, AudioStream, 0, out var audioPointer);
    var hasAudio = audioResult >= 0;
    if (audioPointer != IntPtr.Zero) Marshal.Release(audioPointer);
    if (audioResult < 0 && audioResult != unchecked((int)0xC00D36B3)) Check(audioResult, "验证场景视频无音轨");
    string? first = null, last = null;
    int? top = null, bottom = null;
    double? firstSeconds = null, lastSeconds = null;
    if (verifyMotion)
    {
      using var rgb = MediaType(); SetGuid(rgb, MajorType, Video); SetGuid(rgb, Subtype, Rgb32);
      // The source reader negotiates a partial RGB type. Specifying a stride
      // on that partial type is rejected by its built-in YUV/RGB converter.
      Check(Call<ReaderSetType>(reader, 7)(reader.Handle, VideoStream, IntPtr.Zero, rgb.Handle), "准备场景视频解码验证");
      Check(Call<GetCurrentType>(reader, 6)(reader.Handle, VideoStream, out var decodedTypePointer), "读取实际解码像素布局");
      using var decodedType = new Com(decodedTypePointer);
      var strideKey = Stride;
      Check(Call<Read32>(decodedType, 7)(decodedType.Handle, ref strideKey, out var rawStride), "读取实际解码行方向");
      var decodedStride = unchecked((int)rawStride);
      if (GetGuid(decodedType, Subtype) != Rgb32 || Get64(decodedType, FrameSize) != dimensions ||
          Math.Abs((long)decodedStride) != width * 4L)
        throw new InvalidDataException("场景视频解码格式或行布局改变，未将不明像素报告为有效画面。");
      first = DecodeHash(reader, width, height, decodedStride, 0, token, out var firstTop, out var firstBottom, out var firstStamp);
      top = firstTop; bottom = firstBottom;
      last = DecodeHash(reader, width, height, decodedStride, Math.Max(0, seconds - .15), token, out _, out _, out var lastStamp);
      firstSeconds = firstStamp; lastSeconds = lastStamp;
    }
    return new(width, height, seconds, (rate >> 32) / (double)denominator, hasAudio, first, last)
      { FirstTopRgb = top, FirstBottomRgb = bottom, FirstDecodedSeconds = firstSeconds, LastDecodedSeconds = lastSeconds };
  }

  private static string DecodeHash(Com reader, int width, int height, int stride, double seconds, CancellationToken token,
    out int topRgb, out int bottomRgb, out double decodedSeconds)
  {
    topRgb = bottomRgb = 0;
    decodedSeconds = 0;
    var frame = DecodeFrame(reader, width, height, stride, seconds, token, out decodedSeconds).Image!;
    var pixels = frame.BgraPixels;
    var topOffset = ((height / 4) * width + width / 2) * 4;
    var bottomOffset = ((height * 3 / 4) * width + width / 2) * 4;
    topRgb = pixels[topOffset] | pixels[topOffset + 1] << 8 | pixels[topOffset + 2] << 16;
    bottomRgb = pixels[bottomOffset] | pixels[bottomOffset + 1] << 8 | pixels[bottomOffset + 2] << 16;
    return Convert.ToHexString(SHA256.HashData(pixels)).ToLowerInvariant();
  }

  // Read an actual frame at its negotiated source dimensions. Input may use
  // any locally supported video codec, duration or frame rate.
  internal static WallpaperCaptureFrame ReadStillFrame(string path, CancellationToken token) =>
    ReadStill(path, token, inspectOnly: false).Image!;

  // The library scan only needs the aperture and whether any pixel is visible.
  // Keep exactly the same decoder, frame choices and fade-in retries as import,
  // but never retain a full managed copy of a 4K/8K decoder buffer for a probe.
  internal static (int Width, int Height, bool Blank) InspectStillFrame(string path, CancellationToken token)
  {
    DecodedStill frame;
    try { frame = ReadStill(path, token, inspectOnly: true, lowLatency: true); }
    catch (COMException) when (!token.IsCancellationRequested)
    {
      // Some codecs do not implement the low-latency or stream-selection
      // request. Retry with the same checks and the normal import reader.
      frame = ReadStill(path, token, inspectOnly: true);
    }
    return (frame.Width, frame.Height, frame.Blank);
  }

  private readonly record struct DecodedStill(int Width, int Height, bool Blank, WallpaperCaptureFrame? Image);

  private static DecodedStill ReadStill(string path, CancellationToken token, bool inspectOnly, bool lowLatency = false)
  {
    token.ThrowIfCancellationRequested(); SettingsStore.EnsureNoReparsePoints(path);
    using var runtime = new MediaRuntime();
    using var attributes = Attributes();
    Set32(attributes, new Guid("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d"), 1);
    if (lowLatency) Set32(attributes, LowLatency, 1);
    Check(Native.MFCreateSourceReaderFromURL(path, attributes.Handle, out var pointer), "读取本地视频");
    using var reader = new Com(pointer);
    if (lowLatency)
    {
      // The scan consumes video only. Do not buffer unused audio samples.
      Check(Call<SelectStream>(reader, 4)(reader.Handle, 0xfffffffe, 0), "暂停非视频轨道");
      Check(Call<SelectStream>(reader, 4)(reader.Handle, VideoStream, 1), "选择视频轨道");
    }
    Check(Call<GetNativeType>(reader, 5)(reader.Handle, VideoStream, 0, out var nativePointer), "读取视频原始尺寸");
    using var native = new Com(nativePointer);
    var dimensions = Get64(native, FrameSize);
    var width = checked((int)(dimensions >> 32)); var height = checked((int)(dimensions & uint.MaxValue));
    WallpaperWindowCapture.ValidateDimensions(width, height);
    using var rgb = MediaType(); SetGuid(rgb, MajorType, Video); SetGuid(rgb, Subtype, Rgb32);
    Check(Call<ReaderSetType>(reader, 7)(reader.Handle, VideoStream, IntPtr.Zero, rgb.Handle), "准备原尺寸视频静帧");
    Check(Call<GetCurrentType>(reader, 6)(reader.Handle, VideoStream, out var actualPointer), "读取视频解码格式");
    using var actual = new Com(actualPointer);
    var strideKey = Stride; Check(Call<Read32>(actual, 7)(actual.Handle, ref strideKey, out var rawStride), "读取视频静帧行方向");
    var stride = unchecked((int)rawStride);
    if (GetGuid(actual, Subtype) != Rgb32 || Get64(actual, FrameSize) != dimensions ||
        Math.Abs((long)stride) < width * 4L || Math.Abs((long)stride) * height > WallpaperWindowCapture.MaximumPixels * 4)
      throw new InvalidDataException("视频静帧像素布局超出支持范围。");
    var visible = VisibleOriginalArea(actual, width, height, new Size(width, height));
    var first = DecodeFrame(reader, width, height, stride, 0, token, out _, visible, inspectOnly: inspectOnly);
    if (!first.Blank) return first;

    // A fade-in is common. Reuse this reader and the declared visible area.
    // Bound extra work even for a long original with infrequent keyframes.
    var key = Duration;
    double seconds = 0;
    if (Call<GetPresentation>(reader, 12)(reader.Handle, 0xffffffff, ref key, out var duration) >= 0)
    {
      try { if (duration.Kind == 21 && duration.Integer > 0) seconds = duration.Integer / 10_000_000d; }
      finally { Native.PropVariantClear(ref duration); }
    }
    var candidates = seconds > 0
      ? new[] { Math.Min(seconds * .32, 3), seconds * .55, seconds * .82, seconds * .14 }
      : new[] { 1.5, .25, 4, 8 };
    var retry = Stopwatch.StartNew();
    foreach (var time in candidates)
    {
      token.ThrowIfCancellationRequested();
      if (retry.Elapsed >= TimeSpan.FromSeconds(5)) break;
      try
      {
        var next = DecodeFrame(reader, width, height, stride, time, token, out _, visible, retry, inspectOnly);
        if (!next.Blank) return next;
      }
      catch (Exception error) when (error is InvalidDataException or COMException) { /* A short or non-seekable clip. */ }
    }
    token.ThrowIfCancellationRequested();
    return first; // An intentionally black video is valid.
  }

  private static Rectangle VisibleOriginalArea(Com type, int width, int height, Size preferred)
  {
    // H.264 / HEVC buffers can be aligned beyond the actual picture (e.g.
    // 1088 stored rows for a 1080-row image). Preserve the declared aperture.
    foreach (var id in new[] { new Guid("d7388766-18fe-48c6-a177-ee894867c8c4"), new Guid("66758743-7e5f-400d-980a-aa8596c85696") })
    {
      var key = id;
      if (Call<ReadVideoArea>(type, 15)(type.Handle, ref key, out var area, 16, out var bytes) < 0) continue;
      var x = area.X + (area.XFraction >= 32768 ? 1 : 0); var y = area.Y + (area.YFraction >= 32768 ? 1 : 0);
      if (bytes != 16 || x < 0 || y < 0 || area.Width < 1 || area.Height < 1 || area.Width > width - x || area.Height > height - y)
        throw new InvalidDataException("原视频的显示区域超出已解码帧。");
      return new(x, y, area.Width, area.Height);
    }
    return preferred.Width <= width && preferred.Height <= height && width - preferred.Width < 128 && height - preferred.Height < 128
      ? new Rectangle(Point.Empty, preferred) : new Rectangle(0, 0, width, height);
  }

  private static DecodedStill DecodeFrame(Com reader, int width, int height, int stride, double seconds,
    CancellationToken token, out double decodedSeconds, Rectangle? originalArea = null, Stopwatch? retry = null, bool inspectOnly = false)
  {
    decodedSeconds = 0;
    var picture = originalArea ?? new Rectangle(0, 0, width, height);
    var format = Guid.Empty; var position = new Variant { Kind = 20, Integer = (long)(seconds * 10_000_000) };
    Check(Call<SetPosition>(reader, 8)(reader.Handle, ref format, ref position), "定位场景视频帧");
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(15) && (retry == null || retry.Elapsed < TimeSpan.FromSeconds(5)))
    {
      token.ThrowIfCancellationRequested();
      Check(Call<ReadSample>(reader, 9)(reader.Handle, VideoStream, 0, out _, out var flags, out var stamp, out var samplePointer), "解码场景视频帧");
      using var sample = samplePointer == IntPtr.Zero ? null : new Com(samplePointer);
      if (sample is null && originalArea is null) { if ((flags & 2) != 0) break; continue; }
      if ((flags & 0x20) != 0)
      {
        if (originalArea is null) throw new InvalidDataException("场景视频在解码期间改变了像素布局。");
        // Some originals report the decoded stride only with their first
        // sample. Validate its new type before accessing that sample's bytes.
        Check(Call<GetCurrentType>(reader, 6)(reader.Handle, VideoStream, out var typePointer), "读取原视频的当前像素布局");
        using var type = new Com(typePointer);
        var size = Get64(type, FrameSize);
        width = checked((int)(size >> 32)); height = checked((int)(size & uint.MaxValue));
        WallpaperWindowCapture.ValidateDimensions(width, height);
        var strideKey = Stride; Check(Call<Read32>(type, 7)(type.Handle, ref strideKey, out var row), "读取原视频的新行跨度");
        stride = unchecked((int)row);
        if (GetGuid(type, Subtype) != Rgb32 || Math.Abs((long)stride) < width * 4L ||
            Math.Abs((long)stride) * height > WallpaperWindowCapture.MaximumPixels * 4)
          throw new InvalidDataException("原视频的当前像素布局无效。");
        picture = VisibleOriginalArea(type, width, height, originalArea.Value.Size);
      }
      if (sample is null) { if ((flags & 2) != 0) break; continue; }
      if (stamp < position.Integer) continue;
      decodedSeconds = stamp / 10_000_000d;
      Check(Call<GetObject>(sample, 41)(sample.Handle, out var bufferPointer), "读取场景解码像素");
      using var buffer = new Com(bufferPointer);
      Check(Call<LockBuffer>(buffer, 3)(buffer.Handle, out var data, out var maximum, out var length), "锁定场景解码像素");
      try
      {
        var expected = checked((int)Math.Abs((long)stride) * height);
        if (data == IntPtr.Zero || length < expected || length > maximum || length > WallpaperWindowCapture.MaximumPixels * 4)
          throw new InvalidDataException("场景视频解码像素长度无效。");
        var rowBytes = checked(picture.Width * 4);
        var pixels = new byte[inspectOnly ? rowBytes : checked(rowBytes * picture.Height)];
        for (var row = 0; row < picture.Height; row++)
        {
          token.ThrowIfCancellationRequested();
          var y = picture.Y + row;
          var sourceRow = stride > 0 ? y : height - y - 1;
          Marshal.Copy(IntPtr.Add(data, checked(sourceRow * Math.Abs(stride) + picture.X * 4)), pixels,
            inspectOnly ? 0 : row * rowBytes, rowBytes);
          if (inspectOnly && !WallpaperStill.BlankRgb32(pixels)) return new(picture.Width, picture.Height, false, null);
        }
        if (inspectOnly) return new(picture.Width, picture.Height, true, null);
        // RGB32's fourth byte is unused rather than an alpha contract.
        // Normalize it so differences prove RGB motion, not padding noise.
        for (var offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 255;
        var frame = new WallpaperCaptureFrame(picture.Width, picture.Height, pixels);
        return new(frame.Width, frame.Height, WallpaperStill.Blank(frame), frame);
      }
      finally { Check(Call<Simple>(buffer, 4)(buffer.Handle), "释放场景解码像素"); }
    }
    throw new InvalidDataException("场景视频没有可验证的完整解码帧。");
  }

  internal static void EncodeFixture(string path, int width, int height, IReadOnlyList<byte[]> frames, CancellationToken token = default)
  {
    if (frames.Count is < 1 or > FramesPerSecond * 5) throw new ArgumentOutOfRangeException(nameof(frames));
    using var runtime = new MediaRuntime();
    using var session = new Session(path, width, height);
    for (var index = 0; index < frames.Count; index++) session.WriteFrame(frames[index], index, token);
    session.Complete(frames.Count, token);
  }

  private sealed class Session : IDisposable
  {
    private readonly string _path;
    private readonly int _width, _height;
    private Com? _writer, _stream;
    private uint _streamIndex;
    private int _frames;
    public Session(string path, int width, int height, bool fixtureAudio = false)
    {
      if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
          width < 2 || height < 2 || width > 3840 || height > 3840 || (width & 1) != 0 || (height & 1) != 0 ||
          (long)width * height > 3840L * 2160) throw new ArgumentException("4K 视频编码参数无效。");
      SettingsStore.EnsureNoReparsePoints(path); _path = path; _width = width; _height = height;
      try
      {
        // FAIL_IF_EXIST prevents even a raced-in file from being overwritten.
        Check(Native.MFCreateFile(3, 1, 0, path, out var streamPointer), "新建场景视频临时文件");
        _stream = new Com(streamPointer);
        using var attributes = Attributes();
        Set32(attributes, HardwareTransforms, 1); Set32(attributes, LowLatency, 1); SetGuid(attributes, ContainerType, Mp4Container);
        Check(Native.MFCreateSinkWriterFromURL(null, _stream.Handle, attributes.Handle, out var writerPointer), "创建系统 H.264 编码器");
        _writer = new Com(writerPointer);
        using var output = VideoType(width, height, H264);
        Set32(output, AverageBitrate, Bitrate); Set32(output, Profile, 100);
        Check(Call<AddStream>(_writer, 3)(_writer.Handle, output.Handle, out _streamIndex), "设置 4K / H.264 输出");
        if (fixtureAudio) _fixtureAudioStream = AddFixtureAudioTrack(_writer);
        using var input = VideoType(width, height, Rgb32); Set32(input, Stride, checked((uint)(width * 4)));
        Check(Call<SetInput>(_writer, 4)(_writer.Handle, _streamIndex, input.Handle, IntPtr.Zero), "连接场景视频像素");
        Check(Call<Simple>(_writer, 5)(_writer.Handle), "开始写入场景视频");
      }
      catch { Dispose(); throw; }
    }
    private readonly uint? _fixtureAudioStream;
    public void WriteFrame(byte[] pixels, int index, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      if (_writer is null || index != _frames || pixels.Length != checked(_width * _height * 4)) throw new InvalidDataException("场景视频帧顺序或大小错误。");
      WriteSampleAt(_writer, _streamIndex, pixels, index);
      if (_fixtureAudioStream is uint audio) WriteSampleAt(_writer, audio, FixturePcm, index);
      _frames++;
      if (_frames % FramesPerSecond == 0 && new FileInfo(_path).Length > MaximumBytes)
        throw new InvalidDataException("场景视频超过 128 MiB，已停止并清理本次录制。");
      token.ThrowIfCancellationRequested();
    }
    private static void WriteSampleAt(Com writer, uint stream, byte[] pixels, int index)
    {
      Check(Native.MFCreateMemoryBuffer((uint)pixels.Length, out var bufferPointer), "准备场景编码缓冲区");
      using var buffer = new Com(bufferPointer);
      Check(Call<LockBuffer>(buffer, 3)(buffer.Handle, out var data, out var maximum, out _), "锁定场景编码缓冲区");
      try { if (maximum < pixels.Length) throw new InvalidDataException("场景编码缓冲区不足。"); Marshal.Copy(pixels, 0, data, pixels.Length); }
      finally { Check(Call<Simple>(buffer, 4)(buffer.Handle), "释放场景编码缓冲区"); }
      Check(Call<SetLength>(buffer, 6)(buffer.Handle, (uint)pixels.Length), "设置场景像素长度");
      Check(Native.MFCreateSample(out var samplePointer), "创建场景视频帧"); using var sample = new Com(samplePointer);
      Check(Call<PutObject>(sample, 42)(sample.Handle, buffer.Handle), "附加场景视频像素");
      var time = index * 10_000_000L / FramesPerSecond;
      var end = (index + 1) * 10_000_000L / FramesPerSecond;
      Check(Call<SetTime>(sample, 36)(sample.Handle, time), "设置场景帧时间");
      Check(Call<SetTime>(sample, 38)(sample.Handle, end - time), "设置场景帧时长");
      Check(Call<WriteSample>(writer, 6)(writer.Handle, stream, sample.Handle), "编码场景媒体帧");
    }
    public void Complete(int expectedFrames, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      if (_writer is null || _frames != expectedFrames) throw new InvalidDataException("场景视频缺少完整帧。");
      Check(Call<Simple>(_writer, 11)(_writer.Handle), "完成场景 MP4 索引");
      token.ThrowIfCancellationRequested();
      if (new FileInfo(_path).Length > MaximumBytes) throw new InvalidDataException("场景视频超过 128 MiB。");
    }
    public void Dispose()
    {
      _writer?.Dispose(); _writer = null;
      if (_stream is not null) { try { _ = Call<Simple>(_stream, 17)(_stream.Handle); } finally { _stream.Dispose(); _stream = null; } }
    }
  }

  private sealed class MediaRuntime : IDisposable
  {
    private bool _com, _media;
    public MediaRuntime()
    {
      var result = Native.CoInitializeEx(IntPtr.Zero, 0);
      if (result >= 0) _com = true;
      else if (result != unchecked((int)0x80010106)) Check(result, "初始化视频编码线程");
      try { Check(Native.MFStartup(0x20070, 0), "初始化 Windows Media Foundation"); _media = true; }
      catch { Dispose(); throw; }
    }
    public void Dispose() { if (_media) { _media = false; Native.MFShutdown(); } if (_com) { _com = false; Native.CoUninitialize(); } }
  }
  private sealed class Com(IntPtr handle) : IDisposable
  {
    public IntPtr Handle { get; private set; } = handle != IntPtr.Zero ? handle : throw new InvalidOperationException("视频接口为空。");
    public void Dispose() { if (Handle != IntPtr.Zero) { Marshal.Release(Handle); Handle = IntPtr.Zero; } }
  }
  private static Com Attributes() { Check(Native.MFCreateAttributes(out var value, 8), "创建视频参数"); return new(value); }
  private static Com MediaType() { Check(Native.MFCreateMediaType(out var value), "创建视频格式"); return new(value); }
  private static Com VideoType(int width, int height, Guid subtype)
  {
    var media = MediaType();
    try
    {
      SetGuid(media, MajorType, Video); SetGuid(media, Subtype, subtype); Set32(media, Interlace, 2);
      Set64(media, FrameSize, ((ulong)width << 32) | (uint)height); Set64(media, FrameRate, ((ulong)FramesPerSecond << 32) | 1);
      Set64(media, PixelAspect, (1UL << 32) | 1); return media;
    }
    catch { media.Dispose(); throw; }
  }
  private static void Set32(Com attributes, Guid key, uint value) => Check(Call<Put32>(attributes, 21)(attributes.Handle, ref key, value), "设置视频参数");
  private static void Set64(Com attributes, Guid key, ulong value) => Check(Call<Put64>(attributes, 22)(attributes.Handle, ref key, value), "设置视频参数");
  private static void SetGuid(Com attributes, Guid key, Guid value) => Check(Call<PutGuid>(attributes, 24)(attributes.Handle, ref key, ref value), "设置视频编码格式");
  private static ulong Get64(Com attributes, Guid key) { Check(Call<Read64>(attributes, 8)(attributes.Handle, ref key, out var value), "读取视频参数"); return value; }
  private static Guid GetGuid(Com attributes, Guid key) { Check(Call<ReadGuid>(attributes, 10)(attributes.Handle, ref key, out var value), "读取视频编码格式"); return value; }
  private static T Call<T>(Com pointer, int slot) where T : Delegate =>
    Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer.Handle), slot * IntPtr.Size));
  private static void Check(int result, string operation)
  { if (result < 0) throw new COMException($"{operation}失败（0x{result:X8}）。系统需要可用的 H.264 / Media Foundation 编码支持。", result); }
  [StructLayout(LayoutKind.Explicit, Size = 24)] private struct Variant { [FieldOffset(0)] public ushort Kind; [FieldOffset(8)] public long Integer; }
  [StructLayout(LayoutKind.Sequential)] private struct VideoArea { public ushort XFraction; public short X; public ushort YFraction; public short Y; public int Width, Height; }
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadVideoArea(IntPtr self, ref Guid key, out VideoArea value, uint capacity, out uint size);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Put32(IntPtr self, ref Guid key, uint value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Put64(IntPtr self, ref Guid key, ulong value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Read64(IntPtr self, ref Guid key, out ulong value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Read32(IntPtr self, ref Guid key, out uint value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutGuid(IntPtr self, ref Guid key, ref Guid value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadGuid(IntPtr self, ref Guid key, out Guid value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddStream(IntPtr self, IntPtr media, out uint stream);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetInput(IntPtr self, uint stream, IntPtr media, IntPtr parameters);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Simple(IntPtr self);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WriteSample(IntPtr self, uint stream, IntPtr sample);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int LockBuffer(IntPtr self, out IntPtr data, out uint maximum, out uint length);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetLength(IntPtr self, uint length);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetTime(IntPtr self, long value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutObject(IntPtr self, IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetObject(IntPtr self, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetNativeType(IntPtr self, uint stream, uint index, out IntPtr media);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetCurrentType(IntPtr self, uint stream, out IntPtr media);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReaderSetType(IntPtr self, uint stream, IntPtr reserved, IntPtr media);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPresentation(IntPtr self, uint stream, ref Guid key, out Variant value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetPosition(IntPtr self, ref Guid format, ref Variant value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadSample(IntPtr self, uint stream, uint control, out uint actual, out uint flags, out long stamp, out IntPtr sample);
  private static class Native
  {
    [DllImport("ole32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern void CoUninitialize();
    [DllImport("ole32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int PropVariantClear(ref Variant value);
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFShutdown();
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateAttributes(out IntPtr value, uint count);
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateMediaType(out IntPtr value);
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateMemoryBuffer(uint length, out IntPtr value);
    [DllImport("mfplat.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateSample(out IntPtr value);
    [DllImport("mfplat.dll", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateFile(uint access, uint open, uint flags, string path, out IntPtr value);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateSinkWriterFromURL(string? url, IntPtr stream, IntPtr attributes, out IntPtr value);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr value);
  }
}
