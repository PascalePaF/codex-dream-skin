using System.Buffers.Binary;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14OriginalStreamSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var temp = Path.GetFullPath(Path.GetTempPath());
    var root = Path.Combine(temp, "codex-a14-original-" + Guid.NewGuid().ToString("N"));
    var report = new List<string>(); var previous = SynchronizationContext.Current;
    try
    {
      Directory.CreateDirectory(root);
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960");
      var project = Path.Combine(workshop, "7777");
      Directory.CreateDirectory(project);
      var movie = Path.Combine(project, "local.mp4");
      Pump(Task.Run(() =>
      {
        var pixels = new byte[1920 * 1080 * 4]; Array.Fill(pixels, (byte)210);
        WallpaperVideoEncoder.EncodeFixture(movie, 1920, 1080, Enumerable.Repeat(pixels, 30).ToArray());
      }));
      using (var file = new FileStream(movie, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        file.Position = file.Length;
        var final = WallpaperOriginalVideoStore.MaximumBytes + 65536;
        Span<byte> padding = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(padding, (uint)(final - file.Position)); "free"u8.CopyTo(padding[4..]);
        file.Write(padding); file.SetLength(final);
      }
      var manifest = Path.Combine(project, "project.json");
      void Declare(string path) => File.WriteAllText(manifest, JsonSerializer.Serialize(new { type = "video", file = path, title = "工坊原片" }));
      foreach (var invalid in new[] { "../local.mp4", "https://invalid.example/video.mp4", "local.mp4:secret", @"\\server\share\local.mp4", "other.mp4" })
      {
        Declare(invalid);
        Require(!WorkshopOriginalStream.TryDescribe(workshop, "7777", out _), "Accepted a non-project video source.");
      }
      Declare("local.mp4"); Require(WorkshopOriginalStream.TryDescribe(workshop, "7777", out var item), "Declared large fixture was not discovered.");
      Reject(() => WorkshopOriginalStream.Validate(item with { Length = 1 }));
      var card = WorkshopMediaFiles.AsLibraryItem(item);
      Reject(() => WorkshopOriginalStream.Bind(card, _ => false));
      var validSource = WorkshopOriginalStream.Bind(card, path => path == workshop);
      Declare("removed.mp4"); Reject(() => { using var lease = validSource.OpenRead(); }); Declare("local.mp4");
      CheckExternalTrack(project, workshop, Declare);
      CheckWebm(project, workshop, manifest, Declare);
      report.Add("PASS declared local MP4/WebM, explicit Workshop trust, rejected external/traversal paths, changed metadata, invalid container and stale length");
      Exercise(runtime, root, item, path => path == workshop, report);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(temp, "codex-a14-original-stream-self-test.log"), report);
      if (Directory.Exists(root) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(temp) &&
          Path.GetFileName(root).StartsWith("codex-a14-original-", StringComparison.Ordinal))
      {
        SettingsStore.EnsureNoReparsePoints(root);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(entry);
        Directory.Delete(root, recursive: true);
      }
    }
  }
  private static void CheckExternalTrack(string project, string workshop, Action<string> declare)
  {
    static byte[] Box(string name, byte[] body)
    {
      var data = new byte[8 + body.Length];
      BinaryPrimitives.WriteUInt32BigEndian(data, (uint)data.Length);
      System.Text.Encoding.ASCII.GetBytes(name).CopyTo(data, 4); body.CopyTo(data, 8); return data;
    }
    var path = Path.Combine(project, "track-reference.mp4");
    using (var stream = File.Create(path))
    {
      stream.Write(Box("ftyp", "isom0000"u8.ToArray()));
      var external = Box("url ", new byte[4].Concat("https://invalid.example/video\0"u8.ToArray()).ToArray());
      var table = new byte[8]; table[7] = 1;
      var metadata = Box("dref", table.Concat(external).ToArray());
      foreach (var name in new[] { "dinf", "minf", "mdia", "trak", "moov" }) metadata = Box(name, metadata);
      stream.Write(metadata);
      stream.Write(new byte[] { 0,0,0,0, (byte)'m',(byte)'d',(byte)'a',(byte)'t' });
      stream.SetLength(WallpaperOriginalVideoStore.MaximumBytes + 1);
    }
    declare("track-reference.mp4");
    Require(!WorkshopOriginalStream.TryDescribe(workshop, "7777", out _), "Accepted external MP4 track references.");
    declare("local.mp4");
  }
  private static void CheckWebm(string project, string workshop, string manifest, Action<string> declare)
  {
    var webm = Path.Combine(project, "container.webm");
    using (var stream = File.Create(webm))
    {
      stream.Write(new byte[] { 0x1a,0x45,0xdf,0xa3,0x87,0x42,0x82,0x84,0x77,0x65,0x62,0x6d });
      stream.SetLength(WallpaperOriginalVideoStore.MaximumBytes + 1);
    }
    declare("container.webm");
    Require(WorkshopOriginalStream.TryDescribe(workshop, "7777", out _), "Valid WebM header not recognized.");
    using (var stream = File.OpenWrite(webm)) { stream.Position = 8; stream.Write("fake"u8); }
    Require(!WorkshopOriginalStream.TryDescribe(workshop, "7777", out _), "Wrong EBML document type accepted.");
    File.WriteAllText(manifest, "{\"type\":\"video\",\"file\":\"container.webm\",\"file\":\"local.mp4\"}");
    Require(!WorkshopOriginalStream.TryDescribe(workshop, "7777", out _), "Duplicate declaration accepted.");
    declare("local.mp4");
  }
  private static void Exercise(RuntimeProvisioner runtime, string root, WallpaperEngineItem item, Func<string, bool> trustedRoot, List<string> report)
  {
    var native = Path.Combine(root, "native"); var previewCache = Path.Combine(root, "preview");
    var host = new Host(); var commands = new List<string>();
    using var service = new DreamSkinService(runtime, (_, args, token) =>
    {
      token.ThrowIfCancellationRequested(); var action = args[args.ToList().IndexOf("-Action") + 1]; commands.Add(action);
      object reply = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture.exe") } },
        "Pause" => new { paused = true },
        _ => throw new InvalidDataException("Unexpected legacy/copy command " + action)
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(reply), ""));
    }, host, native, () => true) { IsTrustedVideoWorkshop = trustedRoot };
    var imported = Pump(service.PrepareWallpaperEngineImportAsync(item, default));
    var references = new List<WallpaperEngineReference> { imported.WallpaperEngineReference! };
    var reloaded = WallpaperEngineReferenceCatalog.ResolveAndPrune(references, null, out _).Single();
    var preview = Pump(service.GetPreviewWallpaperAsync(reloaded, mode: WallpaperMediaMode.Motion));
    Require(preview.OriginalStream is not null && preview.Path == item.MediaPath, "Motion selection did not preserve the Workshop path.");
    using (var surface = new WallpaperPreviewSurface(previewCache) { AllowAudio = false })
    {
      // Give WPF a composition target and run the same dispatcher as an actual preview.
      // This offscreen tool window cannot activate or enter the taskbar.
      using var window = new HwndSource(new HwndSourceParameters("Original stream preview", 320, 180)
      {
        WindowStyle = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
        ExtendedWindowStyle = 0x08000080, // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        PositionX = -32000,
        PositionY = -32000
      }) { RootVisual = surface };
      Pump(surface.SetSourceAsync(preview));
      Require(surface.SourcePath == item.MediaPath && surface.SourcePixelSize == new Size(1920, 1080) &&
        surface.HasVideo && surface.IsReady && surface.LastFailure is null,
        "Existing Windows video surface failed in place: " + surface.LastFailure);
      Pump(surface.ConfirmPlaybackAsync(CancellationToken.None));
      var size = surface.SourcePixelSize;
      var still = Pump(service.ReadWorkshopOriginalFrameAsync(item, default));
      Require(still.PixelWidth == size.Width && still.PixelHeight == size.Height, $"Stream {item.WorkshopId} display {size.Width}x{size.Height} / extracted {still.PixelWidth}x{still.PixelHeight}.");
      var importPreview = Pump(WallpaperImportPreview.LoadRenderedSceneAsync(still, default));
      Require(Math.Abs((double)importPreview.Bitmap!.PixelWidth / importPreview.Bitmap.PixelHeight - (double)size.Width / size.Height) < .08, "Import preview cropped the original aspect ratio.");
      Pump(service.ApplySelectionAsync(reloaded, WallpaperPresentation.Default));
      Require(host.LastPath == item.MediaPath && host.Kind == WallpaperKind.Video, "Source was copied before native Apply.");
      Pump(service.ApplySelectionAsync(reloaded, WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Still }));
      Require(host.LastPath == still.Path && host.Kind == WallpaperKind.Image, "Static Apply did not use the same full frame.");
      report.Add($"PASS {item.Length:N0} bytes, decoded {size.Width}x{size.Height} in Windows preview, complete import frame, raw path native Apply, same-card static Apply");
    }
    if (Directory.Exists(previewCache)) Require(!Directory.EnumerateFiles(previewCache, "*", SearchOption.AllDirectories).Any(), "Preview copied a large original.");
    Require(!Directory.EnumerateFiles(native, "*", SearchOption.AllDirectories).Any(WorkshopMediaFiles.IsMovie) &&
      File.Exists(item.MediaPath) && commands.All(command => command is "NativeClientInfo" or "Pause"), "Large source was copied to a theme/cache or removed.");
    using var ordinary = new WallpaperPreviewSurface(previewCache) { AllowAudio = false };
    Reject(() => Pump(ordinary.LoadAsync(item.MediaPath, WallpaperKind.Video)));
    report.Add("PASS source survives switching/disposal, no raw video in render/preview cache, ordinary local 128 MiB limit remains active");
  }
  private sealed class Host : IWallpaperHost
  {
    internal string? LastPath; internal WallpaperKind Kind;
    public bool IsActive => LastPath is not null;
    public bool IsPaused => false;
    public int RevealPercent => 35;
    public long ActiveGeneration { get; private set; }
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    { token.ThrowIfCancellationRequested(); LastPath = path; Kind = kind; ActiveGeneration++; return Task.CompletedTask; }
    public Task ApplyOriginalAsync(WorkshopOriginalStream source, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation)
    { using var lease = source.OpenRead(); return ApplyAsync(source.MediaPath, WallpaperKind.Video, clients, token, presentation); }
    public void SetReveal(int percent) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException("A14 original: " + message); }
  private static void Reject(Action action)
  {
    try { action(); } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("Invalid workshop stream was accepted.");
  }
  private static T Pump<T>(Task<T> task) { Pump((Task)task); return task.GetAwaiter().GetResult(); }
  private static void Pump(Task task)
  {
    var bounded = task.WaitAsync(TimeSpan.FromSeconds(50));
    if (!bounded.IsCompleted)
    {
      var frame = new DispatcherFrame();
      bounded.GetAwaiter().OnCompleted(() => frame.Continue = false);
      Dispatcher.PushFrame(frame);
    }
    bounded.GetAwaiter().GetResult();
  }
}
