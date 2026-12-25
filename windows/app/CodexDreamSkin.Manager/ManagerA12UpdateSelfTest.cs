using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Every HTTP response is supplied by a private handler. Dummy executable
// bytes are never executed; launch/reservation callbacks are recording fakes.
internal static partial class ManagerA12UpdateSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a12-update-" + Guid.NewGuid().ToString("N"));
    if (!string.Equals(Path.GetPathRoot(root), @"D:\", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
      throw new IOException("Local update fixtures must stay on D:.");
    Directory.CreateDirectory(root); var context = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      Versions(); report.Add("PASS product A/B numeric ordering / complete versions / reject runtime and malformed versions");
      Metadata().GetAwaiter().GetResult(); report.Add("PASS fixed public repository / formal releases only / exact win-x64 asset / digest, size, duplicate and URL checks");
      Downloads(Path.Combine(root, "downloads")).GetAwaiter().GetResult(); report.Add("PASS in-memory download / two SHA-256 sources / atomic cache / corrupt, oversized, redirect and cancelled streams leave no executable");
      RetryDownloads(Path.Combine(root, "retry")).GetAwaiter().GetResult(); report.Add("PASS bounded metadata, checksum and stream retries / fresh redirects / no retry on cancellation, rate limits, TLS or invalid bytes");
      RecoverChecks(Path.Combine(root, "recovery")).GetAwaiter().GetResult(); report.Add("PASS failed check cooldown survives restart / withdrawn release invalidates handoff / verified cache reused after recovery");
      MaintainUpdates(Path.Combine(root, "maintenance")).GetAwaiter().GetResult(); report.Add("PASS installed downloads and completed history / lock, age, playback, identity, tampering, unknown files and capacity safeguards");
      Protocol(Path.Combine(root, "protocol")); report.Add("PASS installed manifest identity and all owned digests / tamper, replay target, traversal, duplicate JSON and reparse refusal");
      Lifecycle(Path.Combine(root, "lifecycle")).GetAwaiter().GetResult(); report.Add("PASS disabled options / check throttle / deferred idle installation / verified handoff / cancellable stop never waits for Setup");
      CancelBeforeHandoff(Path.Combine(root, "handoff")).GetAwaiter().GetResult(); report.Add("PASS preferences changed during release recheck or reservation invalidate automatic handoff; explicit install still works");
      ReservationFailure(Path.Combine(root, "reservation")).GetAwaiter().GetResult(); report.Add("PASS unfinished edits or failed save refuse install / no manager or official client start-stop calls");
      Portable(Path.Combine(root, "portable")).GetAwaiter().GetResult(); report.Add("PASS portable run only reports available version and never guesses installation root");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-update-self-test.log"), report);
      var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("codex-a12-update-"), "Unexpected fixture cleanup root.");
      ManagerUpdateProtocol.Safe(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) ManagerUpdateProtocol.Safe(path);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void Versions()
  {
    var values = new[] { "V1.0.0", "V1.0.0.A1", "V1.0.0.A9", "V1.0.0.A10", "V1.0.0.A12", "V1.0.0.A100", "V1.0.0.B1", "V1.0.0.B10",
      "V1.0.1", "V1.0.1.A1", "V1.0.1.A2", "V1.0.1.B1", "V1.0.2", "V2.0.0" };
    for (var i = 1; i < values.Length; i++) Require(GitHubUpdateVersion.Parse(values[i]).CompareTo(GitHubUpdateVersion.Parse(values[i - 1])) > 0, "Product ordering failed.");
    foreach (var value in new[] { "1.8.8", "v1.0.0.A12", "V1.0.0.A0", "V1.0.0.A01", "V1.0.0.A2147483648", "V01.0.0", "V1.0.0.A12/evil", "V1.0.0.A12+build", "V1.0.0.A12\n" })
      Require(!GitHubUpdateVersion.TryParse(value, out _), "Unsafe or non-product version accepted.");
  }
  private static async Task Metadata()
  {
    using var fixture = new HttpFixture();
    fixture.Releases = new[] { fixture.Release("V1.0.0.A9"), fixture.Release("V1.0.0.A13"), fixture.Release("V1.0.0.B99", draft: true), fixture.Release("V9.0.0", prerelease: true) };
    using var client = new GitHubUpdateClient(fixture);
    Require((await client.CheckAsync("V1.0.0.A12", default))?.Version == "V1.0.0.A13", "Draft/prerelease or lexical version won.");
    Require(await client.CheckAsync("V2.0.0", default) is null, "Older release offered as upgrade.");
    fixture.Releases = new[] { fixture.Release("V1.0.1.A1"), fixture.Release("V1.0.1"), fixture.Release("V1.0.0.B10") };
    Require((await client.CheckAsync("V1.0.1", default))?.Version == "V1.0.1.A1", "First update after a complete release was missed.");
    Require(await client.CheckAsync("V1.0.1.A1", default) is null, "The current version offered itself as an upgrade.");
    foreach (var field in new[] { "missing-digest", "wrong-url", "oversize", "duplicate", "wrong-name" })
    {
      var release = fixture.Release("V1.0.0.A13");
      var assets = (List<Dictionary<string, object?>>)release["assets"]!;
      switch (field)
      {
        case "missing-digest": assets[0]["digest"] = null; break;
        case "wrong-url": assets[0]["browser_download_url"] = "https://github.com/other/repo/releases/download/V1.0.0.A13/x.exe"; break;
        case "oversize": assets[0]["size"] = ManagerUpdateProtocol.MaxSetupBytes + 1; break;
        case "duplicate": assets.Add(new(assets[0])); break;
        case "wrong-name": assets[0]["name"] = "codex-dream-skin-setup-V1.0.0.A13-win-arm64.exe"; break;
      }
      fixture.Releases = new[] { release }; await RejectAsync(() => client.CheckAsync("V1.0.0.A12", default));
    }
    fixture.ApiRedirect = true;
    await RejectAsync(() => client.CheckAsync("V1.0.0.A12", default));
    Require(fixture.Seen.All(uri => uri == GitHubUpdateClient.ReleasesUri.AbsoluteUri), "Metadata followed a redirect.");
  }
  private static async Task Downloads(string root)
  {
    var installation = Installation(root);
    using var fixture = new HttpFixture(); using var client = new GitHubUpdateClient(fixture);
    var release = (await client.CheckAsync("V1.0.0.A12", default))!;
    fixture.Redirect = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/123/abc-123?signature=private-fixture");
    var path = await client.DownloadAsync(installation, release, null, default);
    Require(File.ReadAllBytes(path).SequenceEqual(fixture.Setup) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.part").Any(), "Atomic download did not preserve exact bytes.");
    Require(await client.DownloadAsync(installation, release, null, default) == path, "Verified cache was not reusable.");
    File.AppendAllText(path, "tamper"); await RejectAsync(() => client.DownloadAsync(installation, release, null, default)); File.Delete(path);
    fixture.BadSetup = true; await RejectAsync(() => client.DownloadAsync(installation, release, null, default));
    Require(!File.Exists(path) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.part").Any(), "Bad digest left executable or temporary file."); fixture.BadSetup = false;
    fixture.BadChecksums = true; await RejectAsync(() => client.DownloadAsync(installation, release, null, default)); fixture.BadChecksums = false;
    fixture.Oversized = true; await RejectAsync(() => client.DownloadAsync(installation, release, null, default)); fixture.Oversized = false;
    foreach (var redirect in new[] { "http://release-assets.githubusercontent.com/github-production-release-asset/1/a", "https://example.com/payload.exe",
      "https://release-assets.githubusercontent.com.evil.invalid/github-production-release-asset/1/a", "https://user@release-assets.githubusercontent.com/github-production-release-asset/1/a",
      "https://release-assets.githubusercontent.com/github-production-release-asset/1/%2e%2e/evil" })
      Require(!GitHubUpdateClient.AllowedAssetRedirect(new Uri(redirect)), "Unsafe redirect accepted.");
    fixture.Redirect = new Uri("https://example.com/payload.exe"); var before = fixture.Seen.Count;
    await RejectAsync(() => client.DownloadAsync(installation, release, null, default));
    Require(fixture.Seen.Skip(before).All(uri => !uri.StartsWith("https://example.com/")), "Untrusted redirect was contacted.");
    fixture.Redirect = null; fixture.HoldSetup = true;
    using (var cancellation = new CancellationTokenSource())
    {
      var downloading = client.DownloadAsync(installation, release, null, cancellation.Token);
      await fixture.SetupEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)); cancellation.Cancel();
      await RejectAsync(() => downloading.WaitAsync(TimeSpan.FromSeconds(3)));
    }
    Require(!File.Exists(path) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.part").Any(), "Cancellation committed an executable.");
    var hash = GitHubUpdateClient.Digest(fixture.Setup);
    foreach (var sum in new[] { hash + "  ../evil.exe", hash + "  " + release.Setup.Name + "\n" + hash + "  " + release.Setup.Name,
      hash + "  C:evil.exe", new string('0', 63) + "  " + release.Setup.Name })
      Reject(() => GitHubUpdateClient.ReadChecksum(Encoding.UTF8.GetBytes(sum), release.Setup.Name));
  }
  private static void Protocol(string root)
  {
    var install = Installation(root); Require(ManagerUpdateProtocol.Inspect(install.Executable).Manifest.Version == "V1.0.0.A12", "Installed manifest not recognized.");
    Reject(() => ManagerUpdateProtocol.Child(install.Cache, "..", "outside.exe"));
    Reject(() => ManagerUpdateProtocol.Child(install.Cache, "a:b"));
    var original = File.ReadAllBytes(install.Executable); File.AppendAllText(install.Executable, "changed");
    Reject(() => ManagerUpdateProtocol.Inspect(install.Executable)); File.WriteAllBytes(install.Executable, original);
    var manifest = ManagerUpdateProtocol.Child(root, ManagerUpdateProtocol.ManifestName); var json = File.ReadAllText(manifest);
    File.WriteAllText(manifest, json.Replace("\"Schema\": 1", "\"Schema\": 1, \"Schema\": 1"));
    Reject(() => ManagerUpdateProtocol.Inspect(install.Executable)); File.WriteAllText(manifest, json);
    var directory = Path.Combine(root, "link-target"); Directory.CreateDirectory(directory);
    var link = Path.Combine(root, "link"); Directory.CreateSymbolicLink(link, directory);
    try { Reject(() => ManagerUpdateProtocol.Child(link, "update.exe")); } finally { Directory.Delete(link); }
    Directory.CreateDirectory(install.Cache);
    var data = Encoding.UTF8.GetBytes("nonexecutable-update-fixture"); var digest = GitHubUpdateClient.Digest(data);
    var setup = ManagerUpdateProtocol.DownloadPath(install, "V1.0.0.A13", digest); Directory.CreateDirectory(Path.GetDirectoryName(setup)!); File.WriteAllBytes(setup, data);
    var ticket = new ManagerUpdateTicket(1, Guid.NewGuid().ToString("N"), root, install.Manifest.InstallationId, "V1.0.0.A12", install.ManifestSha256,
      "V1.0.0.A13", setup, data.Length, digest, 1, 1, DateTime.UtcNow.Ticks);
    var ticketPath = ManagerUpdateProtocol.TicketPath(ticket); ManagerUpdateProtocol.WriteNew(ticketPath, ticket);
    Require(ManagerUpdateProtocol.ReadTicket(ticketPath, setup) == ticket, "Valid ticket rejected.");
    Reject(() => ManagerUpdateProtocol.ReadTicket(ticketPath, Path.Combine(root, "other.exe")));
    File.WriteAllText(ticketPath, JsonSerializer.Serialize(ticket with { Root = Path.Combine(root, "outside") }, ManagerUpdateProtocol.Json));
    Reject(() => ManagerUpdateProtocol.ReadTicket(ticketPath, setup));
    var oldPath = ManagerUpdateProtocol.DownloadPath(install, "V1.0.0.A11", digest); Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!); File.WriteAllBytes(oldPath, data);
    var oldRecord = ManagerUpdateProtocol.Child(Path.GetDirectoryName(oldPath)!, "download.json");
    ManagerUpdateProtocol.WriteNew(oldRecord, new ManagerUpdateDownloadRecord(1, "V1.0.0.A11", Path.GetFileName(oldPath), data.Length, digest));
    var unrelated = ManagerUpdateProtocol.Child(Path.GetDirectoryName(oldPath)!, "user-note.txt"); File.WriteAllText(unrelated, "preserve");
    ManagerUpdateMaintenance.Run(install, default);
    Require(!File.Exists(oldPath) && !File.Exists(oldRecord) && File.ReadAllText(unrelated) == "preserve" && File.Exists(setup),
      "Cache cleanup removed unknown or pending files instead of only verified installed-version downloads.");
  }
  private static async Task Lifecycle(string root)
  {
    var install = Installation(root); var now = DateTime.UtcNow.AddHours(-2).AddMinutes(-2); var canInstall = false; var reservations = 0; var releases = 0; ManagerUpdateTicket? launched = null;
    using var http = new HttpFixture();
    using var updates = new ManagerUpdateCoordinator("V1.0.0.A12", install.Executable, new GitHubUpdateClient(http), () => canInstall,
      _ => { reservations++; return Task.FromResult(true); }, () => releases++, ticket => launched = ticket, () => now);
    updates.Start(false, false, runTimer: false); await updates.TickAsync(); Require(http.Seen.Count == 0, "Disabled updater contacted network.");
    Require(updates.VerifiedManagerHash == ManagerUpdateProtocol.Hash(install.Executable), "Build ID did not match the installed manager with updates off.");
    await updates.CheckAsync(); Require(http.Seen.Count == 1 && !updates.Status.Ready && updates.Status.CanInstall, "Manual check downloaded despite opt-out.");
    await updates.CheckAsync(); Require(http.Seen.Count == 1, "Manual check frequency limit failed.");
    now = now.AddMinutes(2); updates.SetOptions(true, true); await updates.CheckAsync();
    Require(updates.Status.Ready && launched is null && reservations == 0, "Download unexpectedly launched installer.");
    await updates.TickAsync(); Require(launched is null && reservations == 0, "Busy manager was reserved.");
    await updates.DeferAsync(); canInstall = true; await updates.TickAsync(); Require(launched is null, "Deferred update installed.");
    now = now.AddHours(2); await updates.TickAsync();
    Require(launched is not null && reservations == 1 && updates.Status.Busy, "Idle verified update was not handed off.");
    Require(ManagerUpdateProtocol.ReadTicket(ManagerUpdateProtocol.TicketPath(launched!), launched!.SetupPath) == launched, "Launch ticket failed independent validation.");
    await updates.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
    Require(releases == 0, "Stopping during normal IPC shutdown re-enabled manager operations.");
  }
  private static async Task CancelBeforeHandoff(string root)
  {
    foreach (var action in new[] { "opt-out", "disable-check", "defer", "toggle", "reserve" })
    {
      var install = Installation(Path.Combine(root, action));
      var now = DateTime.UtcNow;
      int launched = 0, reservations = 0, released = 0;
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var http = new HttpFixture();
      using var updates = new ManagerUpdateCoordinator("V1.0.0.A12", install.Executable, new GitHubUpdateClient(http),
        () => true, async _ =>
        {
          reservations++;
          if (action == "reserve") { entered.TrySetResult(); await resume.Task; }
          return true;
        }, () => released++, _ => launched++, () => now);
      updates.Start(true, true, false);
      await updates.CheckAsync();
      Require(updates.Status.Ready, "Could not prepare update cancellation fixture.");
      if (action != "reserve") http.BeforeMetadata = () => { entered.TrySetResult(); return resume.Task; };
      var pending = updates.TickAsync();
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
      if (action == "defer" || action == "reserve") await updates.DeferAsync();
      else updates.SetOptions(action != "disable-check", action == "disable-check");
      if (action == "toggle") updates.SetOptions(true, true);
      now = now.AddSeconds(31);
      resume.TrySetResult();
      await pending.WaitAsync(TimeSpan.FromSeconds(5));
      Require(launched == 0 && reservations == released && !updates.Status.Busy && updates.Status.Ready &&
        updates.Status.CanInstall && !updates.Status.Error, $"A superseded update attempt survived {action}: {updates.Status}");
      if (action != "toggle") await updates.TickAsync();
      Require(launched == 0, $"An automatic retry ignored {action}.");
      await updates.InstallAsync();
      Require(launched == 1, $"Explicit install was lost after {action}.");
      await updates.StopAsync();
    }
  }

  private static async Task ReservationFailure(string root)
  {
    var install = Installation(root); var launched = false; var reserved = 0;
    using var http = new HttpFixture();
    using var updates = new ManagerUpdateCoordinator("V1.0.0.A12", install.Executable, new GitHubUpdateClient(http), () => true,
      _ => { reserved++; return Task.FromResult(false); }, () => { }, _ => launched = true);
    updates.Start(false, true, false); await updates.CheckAsync(); await updates.InstallAsync();
    Require(!launched && reserved == 1 && updates.Status.Ready && !updates.Status.Busy,
      $"Update reservation should keep the download ready. Launched={launched}, reservations={reserved}, status={updates.Status}.");
    await updates.StopAsync();
  }
  private static async Task Portable(string root)
  {
    Directory.CreateDirectory(root); var path = Path.Combine(root, "portable-manager.exe"); File.WriteAllText(path, "private-placeholder");
    using var http = new HttpFixture(); var launched = false;
    using var updates = new ManagerUpdateCoordinator("V1.0.0.A12", path, new GitHubUpdateClient(http), () => true,
      _ => Task.FromResult(true), () => { }, _ => launched = true);
    updates.Start(true, true, false); await updates.CheckAsync(); await updates.InstallAsync();
    Require(updates.VerifiedManagerHash is null, "Portable run presented an unverified build as installed.");
    Require(!launched && !updates.Status.CanInstall && !Directory.Exists(Path.Combine(root, "Updates")) && http.Seen.Count == 1, "Portable run guessed or downloaded an install target.");
    await updates.StopAsync();
  }
  internal static ManagerUpdateInstallation Installation(string root)
  {
    Directory.CreateDirectory(Path.Combine(root, "payload"));
    var files = new Dictionary<string, ManagerUpdateOwnedFile>(StringComparer.Ordinal);
    foreach (var name in ManagerUpdateProtocol.Owned)
    {
      var path = Path.Combine(root, name); var bytes = Encoding.UTF8.GetBytes("private-fixture-" + name); File.WriteAllBytes(path, bytes);
      files.Add(name, new(bytes.Length, GitHubUpdateClient.Digest(bytes)));
    }
    ManagerUpdateProtocol.WriteNew(Path.Combine(root, ManagerUpdateProtocol.ManifestName), new ManagerUpdateManifest(1, ManagerUpdateProtocol.Product,
      Guid.NewGuid().ToString("N"), root, "V1.0.0.A12", files));
    return ManagerUpdateProtocol.Inspect(Path.Combine(root, ManagerUpdateProtocol.ManagerName));
  }
  private sealed class HttpFixture : HttpMessageHandler
  {
    public readonly byte[] Setup = Enumerable.Range(0, 180000).Select(index => (byte)(index % 251)).ToArray();
    public readonly List<string> Seen = new();
    public object[] Releases;
    public bool ApiRedirect, BadSetup, BadChecksums, Oversized, HoldSetup;
    public Func<Task>? BeforeMetadata;
    public Func<Uri, HttpResponseMessage?>? Intercept;
    public Uri? Redirect;
    public readonly TaskCompletionSource<bool> SetupEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HttpFixture() { Releases = new object[] { Release("V1.0.0.A13") }; }
    private byte[] Sums(string version) => Encoding.UTF8.GetBytes(GitHubUpdateClient.Digest(Setup) + "  " + ManagerUpdateProtocol.SetupName(version) + "\n");
    public Dictionary<string, object?> Release(string version, bool draft = false, bool prerelease = false)
    {
      Dictionary<string, object?> Asset(string name, byte[] bytes) => new() { ["name"] = name, ["state"] = "uploaded", ["size"] = bytes.Length,
        ["digest"] = "sha256:" + GitHubUpdateClient.Digest(bytes), ["browser_download_url"] = $"https://github.com/{GitHubUpdateClient.Repository}/releases/download/{version}/{name}" };
      return new() { ["tag_name"] = version, ["draft"] = draft, ["prerelease"] = prerelease, ["published_at"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
        ["assets"] = new List<Dictionary<string, object?>> { Asset(ManagerUpdateProtocol.SetupName(version), Setup), Asset("SHA256SUMS.txt", Sums(version)) } };
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      await Task.Yield(); cancellationToken.ThrowIfCancellationRequested();
      var uri = request.RequestUri!; Seen.Add(uri.AbsoluteUri);
      if (Intercept?.Invoke(uri) is { } response) return response;
      if (uri == GitHubUpdateClient.ReleasesUri)
      {
        if (BeforeMetadata != null) await BeforeMetadata();
        if (ApiRedirect) return Moved(new Uri("https://example.com/releases"));
        return Bytes(JsonSerializer.SerializeToUtf8Bytes(Releases));
      }
      Require(uri.Host is "github.com" or "release-assets.githubusercontent.com", "Fixture received unexpected network host.");
      if (Redirect is not null && uri.Host == "github.com") return Moved(Redirect);
      var sums = uri.AbsolutePath.EndsWith("SHA256SUMS.txt") || (uri.Host == "release-assets.githubusercontent.com" &&
        Seen.Count > 1 && Seen[^2].EndsWith("SHA256SUMS.txt"));
      if (sums) return Bytes(BadChecksums ? Encoding.UTF8.GetBytes("corrupt") : Sums("V1.0.0.A13"));
      if (HoldSetup) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream(Setup, SetupEntered)) };
      var result = Bytes(BadSetup ? Setup.Select(value => (byte)(value ^ 1)).ToArray() : Setup);
      if (Oversized) result.Content.Headers.ContentLength = Setup.Length + 1;
      return result;
    }
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static HttpResponseMessage Moved(Uri target)
    { var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = target; return response; }
    private sealed class HeldStream(byte[] bytes, TaskCompletionSource<bool> entered) : MemoryStream(bytes, writable: false)
    {
      public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
      {
        if (Position > 0) { entered.TrySetResult(true); await Task.Delay(Timeout.Infinite, cancellationToken); }
        return await base.ReadAsync(buffer, cancellationToken);
      }
    }
  }
  private static async Task RejectAsync(Func<Task> action)
  { try { await action(); } catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or JsonException) { return; } throw new InvalidOperationException("Unsafe update was accepted."); }
  private static void Reject(Action action)
  { try { action(); } catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { return; } throw new InvalidOperationException("Unsafe update input was accepted."); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
