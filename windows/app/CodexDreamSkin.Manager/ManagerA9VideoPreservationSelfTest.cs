using System.Security.Cryptography;

namespace CodexDreamSkin.Manager;

internal static class ManagerA9VideoPreservationSelfTest
{
  public static void Run()
  {
    var previous = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
    var root = Path.Combine(Path.GetTempPath(), "codex-a9-source-video-" + Guid.NewGuid().ToString("N"));
    var report = new List<string>();
    try { RunAsync(root, report).GetAwaiter().GetResult(); }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-source-video-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      if (Directory.Exists(root))
      {
        SettingsStore.EnsureNoReparsePoints(root);
        if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith("codex-a9-source-video-", StringComparison.Ordinal))
          throw new InvalidDataException("Unexpected private fixture path.");
        Directory.Delete(root, true);
      }
    }
  }

  private static async Task RunAsync(string root, List<string> report)
  {
    var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, "12345"); Directory.CreateDirectory(project);
    var source = Path.Combine(project, "source.mp4");
    var bytes = new byte[128 * 1024]; new Random(9).NextBytes(bytes);
    "ftyp"u8.CopyTo(bytes.AsSpan(4)); File.WriteAllBytes(source, bytes);
    var item = new WallpaperEngineItem("12345", "源视频", workshop, project, "source.mp4", source,
      WallpaperKind.Video, bytes.Length);
    var output = Path.Combine(root, "generated");
    var saved = await WallpaperOriginalVideoStore.PreserveAsync(item, output, CancellationToken.None);
    Require(File.ReadAllBytes(source).SequenceEqual(bytes) && File.ReadAllBytes(saved.Path).SequenceEqual(bytes),
      "Source video was changed or re-encoded.");
    Require(saved.Sha256.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase),
      "Original video receipt does not match the entire source.");
    var created = File.GetLastWriteTimeUtc(saved.Path);
    var second = await WallpaperOriginalVideoStore.PreserveAsync(item, output, CancellationToken.None);
    Require(second == saved && Directory.GetFiles(output).Length == 1 && File.GetLastWriteTimeUtc(saved.Path) == created,
      "Repeated video preparation rewrote or duplicated the original.");
    using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    report.Add("PASS byte-identical original video preservation, hash identity, no re-encode, repeat reuse, released source handle");
    await RejectAsync(() => WallpaperOriginalVideoStore.PreserveAsync(item with { Length = 1 }, output, CancellationToken.None));
    await RejectAsync(() => WallpaperOriginalVideoStore.PreserveAsync(item with { MediaPath = Path.Combine(root, "outside.mp4") }, output, CancellationToken.None));
    await RejectAsync(() => WallpaperOriginalVideoStore.PreserveAsync(item, Path.Combine(project, "output"), CancellationToken.None));
    using (var cancelled = new CancellationTokenSource())
    {
      cancelled.Cancel();
      try { await WallpaperOriginalVideoStore.PreserveAsync(item, output, cancelled.Token); throw new InvalidOperationException("Cancellation was ignored."); }
      catch (OperationCanceledException) { }
    }
    File.WriteAllText(saved.Path, "damaged");
    await RejectAsync(() => WallpaperOriginalVideoStore.PreserveAsync(item, output, CancellationToken.None));
    Require(File.ReadAllText(saved.Path) == "damaged" && Directory.GetFiles(output).Length == 1 &&
      File.ReadAllBytes(source).SequenceEqual(bytes), "A corrupt output was overwritten or the source was touched.");
    bytes[4] = 0; File.WriteAllBytes(source, bytes);
    await RejectAsync(() => WallpaperOriginalVideoStore.PreserveAsync(item, output, CancellationToken.None));
    report.Add("PASS cancellation, source containment, source-write exclusion, length/magic rejection, corrupt-cache fail-closed, zero temporary remnants");
  }

  private static async Task RejectAsync(Func<Task<WallpaperAutoRenderArtifact>> action)
  {
    try { await action(); }
    catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException) { return; }
    throw new InvalidOperationException("An unsafe source video was accepted.");
  }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
