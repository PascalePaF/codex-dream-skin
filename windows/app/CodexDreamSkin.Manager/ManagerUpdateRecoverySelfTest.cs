using System.Net;
using System.Net.Http;
using static CodexDreamSkin.Manager.ManagerUpdateProtocol;

namespace CodexDreamSkin.Manager;

internal static partial class ManagerA12UpdateSelfTest
{
  private static async Task RetryDownloads(string root)
  {
    var installation = Installation(root);
    using var http = new HttpFixture();
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var hold = false;
    using var client = new GitHubUpdateClient(http, (_, token) =>
    {
      if (!hold) return Task.CompletedTask;
      waiting.TrySetResult();
      return Task.Delay(Timeout.Infinite, token);
    });
    var metadata = 0; var sums = 0; var setups = 0;
    http.Redirect = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/123/a?sig=private-fixture");
    http.Intercept = uri =>
    {
      if (uri == GitHubUpdateClient.ReleasesUri && ++metadata == 1)
        throw new HttpRequestException(HttpRequestError.ConnectionError);
      if (uri.Host == "github.com" && uri.AbsolutePath.EndsWith("SHA256SUMS.txt") && ++sums == 1)
        return new(HttpStatusCode.BadGateway);
      if (uri == http.Redirect && http.Seen[^2].EndsWith(".exe") && ++setups == 1)
      {
        var truncated = new ByteArrayContent(http.Setup[..70000]);
        truncated.Headers.ContentLength = http.Setup.Length;
        return new(HttpStatusCode.OK) { Content = truncated };
      }
      return null;
    };
    var release = (await client.CheckAsync(installation.Manifest.Version, default))!;
    var path = await client.DownloadAsync(installation, release, null, default);
    Require(metadata == 2 && sums == 2 && setups == 2 &&
      http.Seen.Count(uri => uri == release.Setup.Url.AbsoluteUri) == 2 &&
      File.ReadAllBytes(path).SequenceEqual(http.Setup) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.part").Any(),
      "A transfer retry reused a signed address or failed to restart with clean staging.");

    foreach (var error in new[] { "rate-limit", "server-delay", "not-found", "tls" })
    {
      var before = http.Seen.Count;
      http.Intercept = _ =>
      {
        if (error == "tls") throw new HttpRequestException(HttpRequestError.SecureConnectionError);
        if (error == "server-delay")
        {
          var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
          response.Headers.Add("Retry-After", "120");
          return response;
        }
        return new(error == "rate-limit" ? HttpStatusCode.TooManyRequests : HttpStatusCode.NotFound);
      };
      await RejectAsync(() => client.CheckAsync(installation.Manifest.Version, default));
      Require(http.Seen.Count == before + 1, $"Unexpected retry for {error}.");
    }
    using var stop = new CancellationTokenSource();
    hold = true;
    http.Intercept = _ => new(HttpStatusCode.GatewayTimeout);
    var first = http.Seen.Count;
    var checking = client.CheckAsync(installation.Manifest.Version, stop.Token);
    await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
    stop.Cancel();
    await RejectAsync(() => checking.WaitAsync(TimeSpan.FromSeconds(3)));
    Require(http.Seen.Count == first + 1 && checking.IsCanceled, "Cancelled retry started another request.");

    hold = false;
    using var racing = new CancellationTokenSource();
    http.Intercept = _ => { racing.Cancel(); return new(HttpStatusCode.GatewayTimeout); };
    var racingCheck = client.CheckAsync(installation.Manifest.Version, racing.Token);
    await RejectAsync(() => racingCheck);
    Require(racingCheck.IsCanceled && http.Seen.Count == first + 2, "A concurrent failure took precedence over cancellation.");

    http.Intercept = null; http.Redirect = null; http.BadSetup = true;
    File.Delete(path);
    var previous = http.Seen.Count;
    await RejectAsync(() => client.DownloadAsync(installation, release, null, default));
    Require(http.Seen.Count == previous + 2 && !File.Exists(path), "A digest failure triggered a retry.");
  }

  private static async Task RecoverChecks(string root)
  {
    var install = Installation(root);
    var now = DateTime.UtcNow;
    var launched = 0;
    var idle = true;
    ManagerUpdateCoordinator Create(HttpFixture http) => new(install.Manifest.Version, install.Executable, new GitHubUpdateClient(http),
      () => idle, _ => Task.FromResult(true), () => { }, _ => launched++, () => now);
    using (var http = new HttpFixture())
    using (var failed = Create(http))
    {
      http.Intercept = uri => uri.AbsolutePath.EndsWith(".exe")
        ? throw new HttpRequestException(HttpRequestError.ConnectionError, "https://example.invalid/?sig=private-fixture") : null;
      failed.Start(true, true, false);
      await failed.TickAsync();
      var schedule = Read<ManagerUpdateSchedule>(Child(install.Cache, "update-schedule.json"));
      Require(http.Seen.Count(uri => uri.EndsWith(".exe")) == 3 && schedule.NextCheckUtcTicks == now.AddMinutes(30).Ticks &&
        schedule.PendingVersion is null && failed.Status.Error && !failed.Status.CanInstall &&
        !Directory.EnumerateFileSystemEntries(Child(install.Cache, "Downloads")).Any() &&
        !failed.Status.Text.Contains("private-fixture") && launched == 0, "Failed download left files, leaked a URL, bypassed cooldown or retried on the same tick.");
      await failed.StopAsync();
    }
    using var recovered = new HttpFixture();
    using var updates = Create(recovered);
    updates.Start(true, true, false);
    now = now.AddMinutes(29); await updates.TickAsync();
    Require(recovered.Seen.Count == 0, "Restart bypassed failure cooldown.");
    idle = false; now = now.AddMinutes(1); await updates.TickAsync();
    Require(updates.Status.Ready && launched == 0, "Failed download did not recover automatically.");
    var original = recovered.Releases;
    recovered.Releases = [];
    idle = true; await updates.TickAsync();
    Require(!updates.Status.CanInstall && !updates.Status.Ready && updates.Status.Error && launched == 0,
      "A withdrawn release remained eligible for install.");
    recovered.Releases = original;
    now = now.AddMinutes(1); await updates.TickAsync();
    Require(launched == 1 && recovered.Seen.Count(uri => uri.EndsWith(".exe")) == 1,
      "An invalidated release was not rechecked or the verified package was downloaded again.");
    await updates.StopAsync();
  }

  private static async Task MaintainUpdates(string root)
  {
    var install = Installation(root);
    var remaining = ManagerUpdateMaintenance.Reserve(ManagerUpdateMaintenance.Capacity, MaxSetupBytes);
    Require(ManagerUpdateMaintenance.Reserve(remaining, remaining) == 0, "Exact-fit cache reservation failed.");
    Reject(() => ManagerUpdateMaintenance.Reserve(remaining, remaining + 1));
    Reject(() => ManagerUpdateMaintenance.Reserve(remaining, long.MaxValue));
    var part = Child(root, ".download-" + Guid.NewGuid().ToString("N") + ".part");
    using (var interrupted = CacheFileHandles.CreateStagingFile(part))
    {
      interrupted.Write("incomplete"u8);
      interrupted.Flush();
    }
    Require(!File.Exists(part), "Closing an incomplete write left a download fragment.");
    File.WriteAllText(part, "unrelated");
    try { using var unexpected = CacheFileHandles.CreateStagingFile(part); throw new InvalidOperationException("Staging adopted an existing file."); }
    catch (System.ComponentModel.Win32Exception) { }
    Require(File.ReadAllText(part) == "unrelated", "A name collision changed existing data.");
    using var http = new HttpFixture();
    using var client = new GitHubUpdateClient(http);
    var release = (await client.CheckAsync(install.Manifest.Version, default))!;
    var pending = await client.DownloadAsync(install, release, null, default);
    var setup = DownloadPath(install, "V1.0.0.A11", release.Setup.Sha256);
    var folder = Directory.CreateDirectory(Path.GetDirectoryName(setup)!).FullName;
    var owner = Child(folder, "download.json");
    WriteNew(owner, new ManagerUpdateDownloadRecord(1, "V1.0.0.A11", Path.GetFileName(setup), http.Setup.Length, release.Setup.Sha256));
    File.WriteAllBytes(setup, new byte[http.Setup.Length]);
    ManagerUpdateMaintenance.Run(install, default);
    Require(File.Exists(setup) && File.Exists(owner), "A changed setup was deleted.");
    File.WriteAllBytes(setup, http.Setup);
    var manifest = Child(root, ManifestName);
    var installedBytes = File.ReadAllBytes(manifest);
    File.AppendAllText(manifest, " ");
    ManagerUpdateMaintenance.Run(install, default);
    Require(File.Exists(setup) && File.Exists(owner), "Maintenance used a changed installation.");
    File.WriteAllBytes(manifest, installedBytes);
    using (File.OpenRead(setup)) ManagerUpdateMaintenance.Run(install, default);
    Require(File.Exists(setup) && File.Exists(owner), "An in-use setup lost its package or record.");
    using (ManagerUpdateMaintenance.Acquire(install))
    {
      ManagerUpdateMaintenance.Run(install, default);
      Require(File.Exists(setup), "Concurrent maintenance ignored the download lease.");
      await RejectAsync(() => client.DownloadAsync(install, release, null, default));
    }
    var history = HistoryFixtures(install, release);
    using (File.OpenRead(history.Locked))
      ManagerUpdateMaintenance.Run(install, default);
    Require(!Directory.Exists(folder) && File.Exists(pending) && history.Removed.All(file => !File.Exists(file)) &&
      history.Kept.All(File.Exists), "Maintenance failed to distinguish completed, pending, recent, locked or mismatched records.");

    File.Delete(pending);
    var dir = Path.GetDirectoryName(pending)!;
    var unknown = Enumerable.Range(0, 15).Select(i => Child(dir, $"note-{i}.txt")).ToArray();
    foreach (var file in unknown) File.WriteAllText(file, "preserve");
    var before = http.Seen.Count;
    await RejectAsync(() => client.DownloadAsync(install, release, null, default));
    Require(http.Seen.Count == before + 1 && !File.Exists(pending) && unknown.All(File.Exists),
      "Incoming file was not included in the entry budget or unknown files were removed.");
  }

  private static (string Locked, List<string> Kept, List<string> Removed) HistoryFixtures(
    ManagerUpdateInstallation install, GitHubUpdateRelease release)
  {
    var kept = new List<string>();
    var removed = new List<string>();
    string Add(int days, string kind)
    {
      var id = Guid.NewGuid().ToString("N");
      var when = DateTime.UtcNow.AddDays(-days);
      var next = kind == "current" ? install.Manifest.Version : "V1.0.0.A11";
      var digest = release.Setup.Sha256;
      var ticket = new ManagerUpdateTicket(1, id, install.Root, kind == "foreign" ? Guid.NewGuid().ToString("N") : install.Manifest.InstallationId,
        "V1.0.0.A10", install.ManifestSha256, next, DownloadPath(install, next, digest), release.Setup.Size, digest,
        1, when.AddHours(-1).Ticks, when.Ticks, digest);
      var files = kind == "completed" ? removed : kept;
      void Save<T>(string path, T data)
      {
        WriteNew(path, data);
        File.SetLastWriteTimeUtc(path, when);
        files.Add(path);
      }
      var marker = new { ticket.Id, ticket.Version };
      var claimed = Child(install.Cache, "claimed-" + id + ".json");
      Save(TicketPath(ticket), ticket);
      Save(claimed, marker);
      Save(ReceiptPath(ticket), new ManagerUpdateReceipt(1, id, kind != "failed", next, "fixture", true));
      if (kind == "fresh") File.SetLastWriteTimeUtc(ReceiptPath(ticket), DateTime.UtcNow);
      if (kind == "draft") Save(Child(install.Cache, "playback-" + id + ".json"), new { Draft = "preserve" });
      if (kind != "unfinished") Save(Child(install.Cache, "resumed-" + id + ".json"), marker);
      if (kind == "bad-marker") { File.WriteAllText(claimed, "{}"); File.SetLastWriteTimeUtc(claimed, when); }
      return claimed;
    }
    Add(1, "recent"); Add(8, "keep"); Add(9, "keep"); Add(10, "completed");
    Add(11, "current"); Add(12, "foreign"); Add(13, "failed"); Add(14, "unfinished");
    Add(15, "draft"); Add(16, "fresh"); Add(17, "bad-marker");
    return (Add(18, "locked"), kept, removed);
  }
}
