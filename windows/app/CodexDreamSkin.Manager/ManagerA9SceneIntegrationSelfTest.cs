using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Private, content-addressed PNG fixtures and fake native/process boundaries.
// No renderer, Wallpaper Engine process, official client or real settings runs.
internal static class ManagerA9SceneIntegrationSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var directory = Path.Combine(Path.GetTempPath(), "codex-a9-scene-integration-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(directory); Directory.CreateDirectory(directory);
    var report = new List<string>();
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(null);
    try
    {
      var images = Path.Combine(directory, "rendered"); Directory.CreateDirectory(images);
      var small = CreatePng(images, 1280, 720, noisy: false, seed: 9);
      // A genuine lossless PNG larger than the portable ZIP limit verifies
      // that native scene paths preserve the existing ZIP contract separately.
      var large = CreatePng(images, 3200, 1800, noisy: true, seed: 19);
      Require(new FileInfo(large.Path).Length > 16L * 1024 * 1024 &&
        new FileInfo(large.Path).Length <= RenderedSceneFiles.MaximumBytes, "The full-resolution fixture must cross both the theme ZIP and previous native image size limits.");
      CheckStore(directory, small, large, report);
      var scene = CheckLibrary(directory, small, large, report);
      CheckServiceAsync(runtime, directory, scene, large, report).GetAwaiter().GetResult();
      report.Add("PASS original PNG resolution/content retained; no Wallpaper Engine, CDP, SetWallpaper, real process or user-data operation");
    }
    catch (Exception exception) { report.Add("FAIL " + exception); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-scene-integration-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(context);
      var full = Path.GetFullPath(directory);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(full).StartsWith("codex-a9-scene-integration-", StringComparison.Ordinal), "Unexpected scene fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(full);
      Directory.Delete(full, recursive: true);
    }
  }

  private static WallpaperRenderedScene CreatePng(string directory, int width, int height, bool noisy, int seed)
  {
    var pixels = new byte[checked(width * height * 4)];
    if (noisy) new Random(seed).NextBytes(pixels);
    for (var offset = 0; offset < pixels.Length; offset += 4)
    {
      if (!noisy) { pixels[offset] = (byte)(offset / 4 % width * 255L / width); pixels[offset + 1] = 115; pixels[offset + 2] = 195; }
      pixels[offset + 3] = 255;
    }
    var bitmap = Imaging.BitmapSource.Create(width, height, 96, 96, Media.PixelFormats.Bgra32, null, pixels, width * 4);
    bitmap.Freeze();
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
    using (var stream = File.Create(temporary)) encoder.Save(stream);
    var hash = Hash(temporary); var path = Path.Combine(directory, hash + ".png"); File.Move(temporary, path);
    return new WallpaperRenderedScene(path, width, height, hash);
  }

  private static void CheckStore(string directory, WallpaperRenderedScene small, WallpaperRenderedScene large, List<string> report)
  {
    var root = Path.Combine(directory, "saved-scenes"); var store = new NativeSceneThemeStore(root);
    Require(store.List().Count == 0, "An empty native theme store reported entries.");
    var smallTheme = store.Save("  完整场景 1280×720  ", small);
    var largeTheme = store.Save("完整场景超过 10 MiB", large);
    var listed = store.List();
    Require(listed.Count == 2 && listed.All(theme => theme.Kind == WallpaperKind.Image && NativeSceneThemeStore.Owns(theme.Id)) &&
      listed.Any(theme => theme.Id == smallTheme.Id && theme.Name == "完整场景 1280×720"),
      "Native scene save/list lost a name, type or identity.");
    var smallRead = store.Read(smallTheme.Id); var largeRead = store.Read(largeTheme.Id);
    Require(smallRead.Scene == small && largeRead.Scene == large && largeRead.Theme == largeTheme &&
      Hash(large.Path) == large.Sha256, "Native theme read resized or rewrote the full-resolution PNG.");
    using (File.Open(small.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    using (File.Open(large.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    report.Add("PASS native save/list/read of full-resolution PNGs including >10 MiB / stable hashes / released file handles");

    var outside = Path.Combine(directory, "outside-sentinel.json"); File.WriteAllText(outside, "do-not-change");
    foreach (var id in new[] { "", "../outside-sentinel", @"..\outside-sentinel", outside,
      "native-scene-123", "native-scene-" + new string('g', 32), smallTheme.Id + @"\..\..\outside-sentinel" })
      Reject(() => store.Read(id));
    Require(File.ReadAllText(outside) == "do-not-change" && Directory.GetFiles(root).Length == 2,
      "An invalid theme ID traversed or wrote outside the store.");
    foreach (var name in new[] { "", "   ", "bad\nname", new string('x', 121) }) Reject(() => store.Save(name, small));
    Reject(() => RenderedSceneFiles.Validate(small with { Path = Path.GetFileName(small.Path) }));
    Reject(() => RenderedSceneFiles.Validate(small with { Path = Path.Combine(directory, "not-the-hash.png") }));
    Reject(() => RenderedSceneFiles.Validate(small with { PixelWidth = 16385 }));
    Reject(() => RenderedSceneFiles.Validate(small with { PixelWidth = 10000, PixelHeight = 10000 }));
    Reject(() => RenderedSceneFiles.Validate(small with { PixelWidth = small.PixelWidth + 1 }));
    report.Add("PASS invalid IDs/names, path traversal, relative/non-addressed paths and mismatched/bounded image dimensions");

    var entryPath = Path.Combine(root, smallTheme.Id + ".json"); var original = File.ReadAllBytes(entryPath);
    Mutate("Schema", JsonValue.Create(2));
    Mutate("UnknownField", JsonValue.Create("invalid"));
    Mutate("Id", JsonValue.Create(largeTheme.Id));
    File.WriteAllText(entryPath, "{\"schema\":1," + System.Text.Encoding.UTF8.GetString(original)[1..]);
    Reject(() => store.Read(smallTheme.Id)); File.WriteAllBytes(entryPath, original);
    var node = JsonNode.Parse(original)!.AsObject(); node["Scene"]!["PixelHeight"] = small.PixelHeight + 1;
    File.WriteAllText(entryPath, node.ToJsonString()); Reject(() => store.Read(smallTheme.Id)); File.WriteAllBytes(entryPath, original);
    node = JsonNode.Parse(original)!.AsObject(); node["Scene"]!["Path"] = "../outside-sentinel.json";
    File.WriteAllText(entryPath, node.ToJsonString()); Reject(() => store.Read(smallTheme.Id)); File.WriteAllBytes(entryPath, original);
    using (var file = new FileStream(small.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      file.Position = file.Length - 1; var value = file.ReadByte(); file.Position = file.Length - 1; file.WriteByte((byte)(value ^ 1));
    }
    Reject(() => store.Read(smallTheme.Id));
    Reject(() => store.Save("damaged", small));
    using (var file = new FileStream(small.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      file.Position = file.Length - 1; var value = file.ReadByte(); file.Position = file.Length - 1; file.WriteByte((byte)(value ^ 1));
    }
    Require(store.Read(smallTheme.Id).Scene == small && Hash(small.Path) == small.Sha256, "Tamper fixture did not restore its source.");
    using (var cancelled = new CancellationTokenSource())
    {
      cancelled.Cancel();
      Reject(() => store.Save("cancelled", small, cancelled.Token));
      Reject(() => store.Read(smallTheme.Id, cancelled.Token));
    }
    Require(store.List().Count == 2 && Directory.GetFiles(root, "*.tmp").Length == 0, "Rejected/cancelled saves committed a theme or leaked staging files.");
    report.Add("PASS metadata schema/ID/path and PNG content tamper fail closed / cancelled saves leave no entry or temporary file");

    void Mutate(string property, JsonNode? value)
    {
      var changed = JsonNode.Parse(original)!.AsObject(); changed[property] = value;
      File.WriteAllText(entryPath, changed.ToJsonString()); Reject(() => store.Read(smallTheme.Id)); File.WriteAllBytes(entryPath, original);
    }
  }

  private static WallpaperItem CheckLibrary(string directory, WallpaperRenderedScene first, WallpaperRenderedScene second, List<string> report)
  {
    var workshop = Path.Combine(directory, "Steam", "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, "123456"); Directory.CreateDirectory(project);
    var source = Path.Combine(project, "scene.pkg"); File.WriteAllText(source, "private fixture - never render this");
    var reference = new WallpaperEngineReference
    {
      WorkshopId = "123456", WorkshopRoot = workshop, RelativePath = "scene.pkg", Name = "离线完整场景",
      ExtensionData = new() { ["fixturePreserved"] = JsonSerializer.SerializeToElement("original metadata") },
    };
    reference = RenderedSceneFiles.Attach(reference, first);
    var item = new WallpaperItem(source, reference.Name, ".PKG", WallpaperKind.Scene, new FileInfo(source).Length,
      File.GetLastWriteTime(source), WallpaperSource.WallpaperEngine, reference);
    var settings = new AppSettings { LibraryPath = Path.Combine(directory, "library"), StartWithWindows = true, WallpaperCardWidth = 300 };
    var group = WallpaperLibraryState.CreateGroup(settings, "我的场景");
    WallpaperLibraryState.AddToGroup(settings, group.Id, item);
    var groups = JsonSerializer.Serialize(settings.LibraryGroups);
    var updated = item with { WallpaperEngineReference = RenderedSceneFiles.Attach(reference, second) };
    Require(WallpaperLibraryState.RestoreToLibrary(settings, updated), "Reimport did not update the rendered reference.");
    var saved = settings.WallpaperEngineImports.Single();
    Require(saved.RenderedImagePath == second.Path && saved.RenderedImageSha256 == second.Sha256 &&
      saved.RenderedWidth == second.PixelWidth && saved.RenderedHeight == second.PixelHeight &&
      saved.ExtensionData?["fixturePreserved"].GetString() == "original metadata" &&
      JsonSerializer.Serialize(settings.LibraryGroups) == groups && settings.StartWithWindows && settings.WallpaperCardWidth == 300,
      "Reimport lost its new PNG reference, group membership or unrelated settings.");
    File.Delete(source);
    var resolved = WallpaperEngineReferenceCatalog.ResolveAndPrune(settings.WallpaperEngineImports, null, out var pruned);
    Require(!pruned && settings.WallpaperEngineImports.Count == 1 && resolved.Count == 1 &&
      resolved[0].Path == source && resolved[0].Kind == WallpaperKind.Scene &&
      WallpaperEngineReferenceCatalog.GetPreviewPath(resolved[0]) == second.Path &&
      RenderedSceneFiles.Read(resolved[0].WallpaperEngineReference!) == second,
      "An offline workshop source pruned a valid complete rendered scene.");
    var stateStore = new SettingsStore(Path.Combine(directory, "settings", "manager.json"));
    stateStore.Save(settings); var reloaded = stateStore.Load();
    Require(reloaded.WallpaperEngineImports.Single().RenderedImagePath == second.Path &&
      reloaded.WallpaperEngineImports.Single().RenderedWidth == second.PixelWidth &&
      JsonSerializer.Serialize(reloaded.LibraryGroups) == groups, "Scene references did not survive settings persistence.");
    foreach (var unsafePath in new[] { @"..\..\outside\scene.pkg", source })
    {
      var bad = RenderedSceneFiles.Attach(reference, second); bad.RelativePath = unsafePath;
      var references = new List<WallpaperEngineReference> { bad };
      Require(WallpaperEngineReferenceCatalog.ResolveAndPrune(references, null, out _).Count == 0, "A cached PNG bypassed workshop path containment.");
    }
    Require(Hash(first.Path) == first.Sha256 && Hash(second.Path) == second.Sha256, "Reference changes rewrote a rendered image.");
    report.Add("PASS reimport updates render metadata without losing groups / settings round trip / offline source retains valid PNG / traversal still refused");
    return resolved[0];
  }

  private static async Task CheckServiceAsync(RuntimeProvisioner runtime, string directory, WallpaperItem scene,
    WallpaperRenderedScene rendered, List<string> report)
  {
    var actions = new List<string>(); var host = new FakeHost();
    var native = Path.Combine(directory, "native");
    Task<ProcessResult> Execute(string script, IReadOnlyList<string> arguments, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      Require(script == runtime.ManagerCommandScript, "Scene operations invoked an unrelated script.");
      var actionIndex = arguments.ToList().IndexOf("-Action");
      if (actionIndex < 0 || actionIndex + 1 >= arguments.Count) throw new InvalidOperationException("Missing fake action.");
      var action = arguments[actionIndex + 1]; actions.Add(action);
      return Task.FromResult(action switch
      {
        "NativeClientInfo" => new ProcessResult(0, JsonSerializer.Serialize(new { codexRunning = true,
          executables = new[] { Path.Combine(directory, "verified-official-fixture", "ChatGPT.exe") } }), ""),
        "Pause" => new ProcessResult(0, "{}", ""),
        "ListThemes" => new ProcessResult(0, "{\"themes\":[]}", ""),
        _ => throw new InvalidOperationException("Rendered scenes must not request WE/CDP/SetWallpaper: " + action),
      });
    }
    using var service = new DreamSkinService(runtime, Execute, host, native, () => true);
    var preview = await service.GetPreviewWallpaperAsync(scene);
    Require(preview.Source == WallpaperSource.RenderedScene && preview.Kind == WallpaperKind.Image && preview.Path == rendered.Path &&
      preview.WallpaperEngineReference?.RenderedWidth == rendered.PixelWidth &&
      preview.WallpaperEngineReference?.RenderedHeight == rendered.PixelHeight && host.ApplyCount == 0 && actions.Count == 0 &&
      service.GetStatus().ActiveTheme is null, "Reading a cached offline scene preview changed active state or used a thumbnail/script.");
    await RejectAsync(() => service.SaveCurrentThemeAsync("not applied"));
    Require(actions.Count == 0 && !Directory.Exists(Path.Combine(native, "saved-scenes")) && !File.Exists(Path.Combine(native, "preferences.json")),
      "Saving before Apply modified native state or invoked the legacy store.");
    report.Add("PASS cached scene preview is a read-only full-resolution PNG; Save before Apply is rejected without active state mutation");

    var presentation = WallpaperPresentation.Default with { RevealPercent = 37, Fit = WallpaperFitMode.Center,
      ZoomPercent = 145, OffsetXPercent = -12, OffsetYPercent = 8, Brightness = 7, Contrast = 14, Saturation = -9, Gamma = 1.25 };
    await service.ApplySelectionAsync(scene, presentation);
    Require(host.ApplyCount == 1 && host.LastPath == rendered.Path && host.LastKind == WallpaperKind.Image &&
      host.Width == rendered.PixelWidth && host.Height == rendered.PixelHeight && host.Presentation == presentation &&
      actions.SequenceEqual(new[] { "NativeClientInfo", "Pause" }) && service.GetStatus().MediaPath == rendered.Path,
      "Explicit cached scene Apply did not preserve original PNG and presentation or entered a legacy wallpaper command.");
    var preferences = Path.Combine(native, "preferences.json"); var preferenceBytes = File.ReadAllBytes(preferences);
    var active = service.GetStatus(); var actionCount = actions.Count;
    var saved = await service.SaveCurrentThemeAsync("我的原分辨率场景");
    var savedPreview = await service.GetSavedThemeWallpaperAsync(saved);
    var listed = await service.ListSavedThemesAsync();
    Require(saved.Kind == WallpaperKind.Image && NativeSceneThemeStore.Owns(saved.Id) &&
      savedPreview.Path == rendered.Path && savedPreview.Source == WallpaperSource.RenderedScene &&
      RenderedSceneFiles.Read(savedPreview.WallpaperEngineReference!).PixelWidth == rendered.PixelWidth &&
      listed.Any(theme => theme.Id == saved.Id) && host.ApplyCount == 1 &&
      service.GetStatus() == active && File.ReadAllBytes(preferences).SequenceEqual(preferenceBytes) &&
      actions.Skip(actionCount).SequenceEqual(new[] { "ListThemes" }) && Hash(rendered.Path) == rendered.Sha256,
      "Save/read/list changed the active wallpaper, used the 10 MiB pipeline, or changed original pixels.");
    report.Add("PASS explicit native Apply / full-resolution Save and saved-theme preview/list / no SetWallpaper or active change during Save/read");

    actionCount = actions.Count;
    var afterPreview = await service.GetPreviewWallpaperAsync(scene);
    Require(afterPreview.Path == rendered.Path && actions.Count == actionCount && host.ApplyCount == 1 && service.GetStatus() == active,
      "A second preview changed the already active scene.");
    using (var cancelled = new CancellationTokenSource())
    {
      cancelled.Cancel(); await RejectAsync(() => service.ApplySelectionAsync(savedPreview, presentation, cancelled.Token));
    }
    Require(host.ApplyCount == 1 && service.GetStatus() == active && File.ReadAllBytes(preferences).SequenceEqual(preferenceBytes),
      "Cancelled scene Apply replaced a valid active scene.");
    await service.ApplySelectionAsync(savedPreview, presentation);
    Require(host.ApplyCount == 2 && host.LastPath == rendered.Path && host.Width == rendered.PixelWidth &&
      host.Height == rendered.PixelHeight && actions.Skip(actionCount).SequenceEqual(new[] { "NativeClientInfo", "Pause" }),
      "Applying a selected native saved theme did not use the original cached PNG.");
    actionCount = actions.Count;
    var applied = await service.ApplySavedThemeAsync(saved.Id);
    Require(applied == saved && host.ApplyCount == 3 && host.LastPath == rendered.Path &&
      actions.Skip(actionCount).SequenceEqual(new[] { "NativeClientInfo", "Pause" }), "Direct native saved-theme Apply entered the legacy theme path.");
    await RejectAsync(() => service.GetSavedThemeWallpaperAsync(saved with { Id = "native-scene-../../escape" }));
    Require(actions.All(action => action is "NativeClientInfo" or "Pause" or "ListThemes") && Hash(rendered.Path) == rendered.Sha256,
      "A scene operation used an unrelated command or rewrote its original image.");
    report.Add("PASS cancelled Apply preserves the active scene / selected and direct native saved-theme Apply retain source pixels / unsafe IDs never reach scripts");
  }

  private sealed class FakeHost : IWallpaperHost
  {
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public long ActiveGeneration { get; private set; }
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public int RevealPercent => Presentation.RevealPercent;
    public WallpaperFitMode FitMode => Presentation.Fit;
    public int ApplyCount { get; private set; }
    public string? LastPath { get; private set; }
    public WallpaperKind LastKind { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables,
      CancellationToken token, WallpaperPresentation? presentation = null)
    {
      token.ThrowIfCancellationRequested();
      Require(kind == WallpaperKind.Image && executables.Count == 1, "The fake host received a scene renderer or unknown client set.");
      using (var file = File.OpenRead(path))
      {
        var decoder = Imaging.BitmapDecoder.Create(file, Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnLoad);
        Require(decoder is Imaging.PngBitmapDecoder && decoder.Frames.Count == 1, "The native host did not receive a complete PNG.");
        Width = decoder.Frames[0].PixelWidth; Height = decoder.Frames[0].PixelHeight;
      }
      LastPath = path; LastKind = kind; ApplyCount++; ActiveGeneration++; Presentation = presentation ?? Presentation;
      IsActive = true; IsPaused = false; return Task.CompletedTask;
    }
    public void SetReveal(int percent) => Presentation = Presentation with { RevealPercent = percent };
    public void Pause() { IsPaused = IsActive; IsActive = false; }
    public void Resume() { IsActive = IsPaused; IsPaused = false; }
    public void Remove() { IsActive = IsPaused = false; }
    public void Dispose() => Remove();
  }
  private static string Hash(string path)
  { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(); }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A9 scene integration: " + message); }
  private static void Reject(Action operation)
  {
    try { operation(); }
    catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException or FormatException or
      NotSupportedException or OperationCanceledException or System.Runtime.InteropServices.ExternalException) { return; }
    throw new InvalidOperationException("A9 scene integration: invalid scene data was accepted.");
  }
  private static async Task RejectAsync(Func<Task> operation)
  {
    try { await operation(); }
    catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException or FormatException or
      InvalidOperationException or NotSupportedException or OperationCanceledException or System.Runtime.InteropServices.ExternalException) { return; }
    throw new InvalidOperationException("A9 scene integration: invalid scene operation was accepted.");
  }
}
