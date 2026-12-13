using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexDreamSkin.Manager;

// Cache and command construction only. This suite never discovers, launches,
// controls or captures Wallpaper Engine or an official client window.
internal static class ManagerA9RendererSelfTest
{
  public static void Run()
  {
    var root = Path.Combine(AppContext.BaseDirectory, "a9-renderer-fixture-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root); Directory.CreateDirectory(root);
    try { Commands(root); Cache(root); }
    finally
    {
      var prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a9-renderer-fixture-", StringComparison.Ordinal))
        throw new IOException("Unexpected renderer fixture location.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(item);
      Directory.Delete(root, true);
    }
  }

  private static void Commands(string root)
  {
    var entry = Path.Combine(root, "名字 with spaces & text", "project.json");
    var name = "codex-dream-skin-render-" + new string('a', 32);
    var args = WallpaperSceneRenderer.OpenArguments(entry, name, 3840, 2160, 8000, -100);
    Require(args.SequenceEqual(new[] { "-control", "openWallpaper", "-file", entry, "-playInWindow", name,
      "-width", "3840", "-height", "2160", "-x", "8000", "-y", "-100", "-borderless" }),
      "Official scene command changed its isolated-window, full-resolution contract.");
    Require(!args.Contains("-activate") && !args.Contains("-monitor") && !args.Contains("pause") && !args.Contains("stop") && !args.Contains("mute"),
      "Scene renderer command gained activation or a global wallpaper operation.");
    Reject(() => WallpaperSceneRenderer.OpenArguments(entry, "existing-user-window", 3840, 2160, 0, 0));
    Reject(() => WallpaperSceneRenderer.OpenArguments(entry, name, 20000, 2160, 0, 0));
    Reject(() => new WallpaperSceneRenderer("relative-cache"));
  }

  private static void Cache(string root)
  {
    var project = Path.Combine(root, "steamapps", "workshop", "content", "431960", "123456");
    var cache = Path.Combine(root, "cache", "scene-renders"); Directory.CreateDirectory(cache); Directory.CreateDirectory(project);
    var source = Path.Combine(project, "scene.pkg"); var projectPath = Path.Combine(project, "project.json");
    var sceneBytes = JsonSerializer.SerializeToUtf8Bytes(new { general = new { orthogonalprojection = new { width = 7, height = 3 } } });
    using (var output = File.Create(source)) using (var writer = new BinaryWriter(output, Encoding.UTF8))
    { writer.Write(8); writer.Write("PKGV0023"u8); writer.Write(1); writer.Write(10); writer.Write("scene.json"u8); writer.Write(0); writer.Write(sceneBytes.Length); writer.Write(sceneBytes); }
    File.WriteAllText(projectPath, "{\"type\":\"scene\",\"file\":\"scene.json\"}");
    byte[] png;
    using (var bitmap = new Bitmap(7, 3))
    {
      bitmap.SetPixel(3, 1, Color.CornflowerBlue); using var bytes = new MemoryStream(); bitmap.Save(bytes, ImageFormat.Png); png = bytes.ToArray();
    }
    var hash = Digest(png); var image = Path.Combine(cache, hash + ".png"); File.WriteAllBytes(image, png);
    var manifestPath = Path.Combine(cache, WallpaperSceneRenderer.SourceKey(source) + ".json");
    var manifest = new JsonObject
    {
      ["Schema"] = 1, ["SourcePath"] = source, ["PackageSha256"] = Digest(File.ReadAllBytes(source)),
      ["ProjectSha256"] = Digest(File.ReadAllBytes(projectPath)), ["Width"] = 7, ["Height"] = 3, ["ImageSha256"] = hash,
    };
    void Save() => File.WriteAllText(manifestPath, manifest.ToJsonString());
    Save(); var renderer = new WallpaperSceneRenderer(cache);
    var expected = new WallpaperRenderedScene(image, 7, 3, hash);
    Require(renderer.TryReadCached(source) == expected && renderer.TryReadCached(source, requireCurrentSource: true) == expected,
      "Valid exact source/canvas cache did not load.");
    ManagerCacheReviewSelfTest.ReviewValidRender(cache, image, project, projectPath);
    using (var cancelledRead = new CancellationTokenSource())
    {
      cancelledRead.Cancel();
      foreach (var verifySource in new[] { false, true })
      {
        try
        {
          renderer.TryReadCached(source, requireCurrentSource: verifySource, token: cancelledRead.Token);
          throw new InvalidOperationException("Cancelled preview validation returned a cache hit or miss instead of propagating cancellation.");
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancelledRead.Token) { }
      }
    }
    void SetProject(string json)
    {
      File.WriteAllText(projectPath, json);
      manifest["ProjectSha256"] = Digest(File.ReadAllBytes(projectPath));
      Save();
    }
    foreach (var sceneType in new[] { "scene", "Scene", "SCENE", "sCeNe" })
    {
      SetProject(JsonSerializer.Serialize(new { type = sceneType, file = "scene.json" }));
      Require(renderer.TryReadCached(source, requireCurrentSource: true) == expected,
        "A valid scene type differing only by case was rejected by the real source validator.");
    }
    foreach (var invalidProject in new[]
    {
      "{\"type\":\"Web\",\"file\":\"scene.json\"}", "{\"type\":\"scene-web\",\"file\":\"scene.json\"}",
      "{\"type\":\"scene \",\"file\":\"scene.json\"}", "{\"type\":\" scene\",\"file\":\"scene.json\"}",
      "{\"type\":null,\"file\":\"scene.json\"}", "{\"type\":1,\"file\":\"scene.json\"}", "{\"file\":\"scene.json\"}",
    })
    {
      // Keep both hashes valid so rejection must come from the actual input
      // declaration check, not a stale cache or a fabricated invalid package.
      SetProject(invalidProject);
      Require(renderer.TryReadCached(source, requireCurrentSource: true) is null && renderer.TryReadCached(source) == expected,
        "A non-scene, lookalike or missing type declaration was accepted as a scene.");
    }
    SetProject("{\"type\":\"scene\",\"file\":\"scene.json\"}");
    File.AppendAllText(projectPath, " ");
    Require(renderer.TryReadCached(source, requireCurrentSource: true) is null && renderer.TryReadCached(source) == expected,
      "Source changes did not invalidate reuse or incorrectly broke offline finished images.");
    File.Delete(source); File.Delete(projectPath);
    Require(renderer.TryReadCached(source) == expected && renderer.TryReadCached(source, true) is null,
      "Offline composed PNG still requires its original Workshop files.");
    manifest["ImageSha256"] = "../outside"; Save(); Require(renderer.TryReadCached(source) is null, "Manifest cache traversal was accepted.");
    manifest["ImageSha256"] = hash; manifest["Width"] = 8; Save();
    Require(renderer.TryReadCached(source) is null, "A cached image with mismatched dimensions was accepted.");
    manifest["Width"] = 7; manifest["SourcePath"] = source + "different"; Save();
    Require(renderer.TryReadCached(source) is null, "A different source's manifest was accepted.");
    manifest["SourcePath"] = source; Save(); File.WriteAllText(image, "tampered PNG fixture");
    Require(renderer.TryReadCached(source) is null && File.ReadAllText(image) == "tampered PNG fixture", "Corrupt cache was accepted or overwritten.");
    File.WriteAllBytes(image, png); Save();
    manifest["UnknownField"] = "not part of the private cache schema"; Save();
    Require(renderer.TryReadCached(source) is null, "Unknown cache metadata fields were accepted.");
    manifest.Remove("UnknownField"); Save();
    File.WriteAllText(manifestPath, "{\"Schema\":1,\"Schema\":1}");
    Require(renderer.TryReadCached(source) is null, "Duplicate cache metadata fields were accepted.");
    File.WriteAllText(manifestPath, "{\"Schema\":1,\"schema\":1}");
    Require(renderer.TryReadCached(source) is null, "Case-conflicting cache metadata fields were accepted.");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { renderer.RenderAsync(source, cancelled.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Pre-cancelled render was started."); }
    catch (OperationCanceledException) { }
    Require(!Directory.EnumerateFiles(cache, ".render-*").Any(), "Pre-cancelled render created an output file.");
  }
  private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private static void Reject(Action action)
  {
    try { action(); }
    catch (Exception exception) when (exception is ArgumentException or InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid renderer fixture was accepted.");
  }
}
