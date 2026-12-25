using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal static class ManagerA6PriceFeedSelfTest
{
  internal static void Run()
  {
    var folder = Directory.CreateTempSubdirectory("codex-price-feed-");
    var path = Path.Combine(folder.FullName, "prices.json");
    try
    {
      var now = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
      var handler = new OfflineHandler();
      using var feed = new StatusbarPriceFeed(path, handler) { UtcNow = () => now };
      StatusbarPriceSnapshot Fetch(CancellationToken token = default) => feed.FetchAsync(token).GetAwaiter().GetResult();
      Require(feed.Load() == null && handler.Requests == 0, "Cold load made a request.");
      var first = Fetch();
      Require(first.Persisted && first.CheckedUtc == now && first.Catalog.SameRates(StatusbarPriceCatalog.Bundled) &&
        feed.Load() is { Persisted: true } cached && cached.CheckedUtc == now && cached.Catalog.SameRates(first.Catalog) &&
        handler.Requests == 1, "The validated price table did not round-trip.");

      var original = File.ReadAllText(path);
      foreach (var stamp in new[] { now.AddTicks(-1), now.AddDays(2) })
      {
        File.WriteAllText(path, original.Replace(JsonSerializer.Serialize(now), JsonSerializer.Serialize(stamp)));
        Require(feed.Load() == null, "A future or pre-snapshot timestamp was accepted.");
      }
      now = now.AddDays(1);
      var changed = StatusbarPriceCatalog.Snapshot.Replace("| gpt-6.3-astra | $8.00 |", "| gpt-6.3-astra | $8.10 |");
      handler.Next = new(HttpStatusCode.OK) { Content = new StringContent(changed, Encoding.UTF8, "text/markdown") };
      var updated = Fetch();
      Require(updated.Persisted && !updated.Catalog.SameRates(first.Catalog) && feed.Load() is { } restored &&
        restored.CheckedUtc == now && restored.Catalog.SameRates(updated.Catalog), "The updated rates were not persisted.");
      var valid = File.ReadAllText(path);
      void Reject(HttpResponseMessage response)
      {
        var before = handler.Requests;
        handler.Next = response;
        try { Fetch(); throw new InvalidOperationException("Invalid price response was accepted."); }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException) { }
        Require(handler.Requests == before + 1 && File.ReadAllText(path) == valid, "A failed check retried or changed the cache.");
      }

      var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
      redirect.Headers.Location = new Uri("https://example.invalid/price");
      Reject(redirect);
      Reject(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = Table() });
      Reject(new(HttpStatusCode.OK) { Content = new StringContent(StatusbarPriceCatalog.Snapshot, Encoding.UTF8, "text/html") });
      Reject(new(HttpStatusCode.OK) { Content = new StringContent("no price table", Encoding.UTF8, "text/markdown") });
      var clipped = Table();
      clipped.Headers.ContentLength = Encoding.UTF8.GetByteCount(StatusbarPriceCatalog.Snapshot) + 1;
      Reject(new(HttpStatusCode.OK) { Content = clipped });
      var encoded = Table();
      encoded.Headers.ContentEncoding.Add("gzip");
      Reject(new(HttpStatusCode.OK) { Content = encoded });
      var invalid = new ByteArrayContent([.. Encoding.UTF8.GetBytes(StatusbarPriceCatalog.Snapshot), 0xff]);
      invalid.Headers.ContentType = new("text/markdown");
      Reject(new(HttpStatusCode.OK) { Content = invalid });
      var large = new StreamContent(new Unseekable(new byte[StatusbarPriceFeed.DocumentLimit + 1]));
      large.Headers.ContentType = new("text/markdown");
      Require(large.Headers.ContentLength == null, "Oversize fixture must omit the length header.");
      Reject(new(HttpStatusCode.OK) { Content = large });

      var calls = handler.Requests;
      try { Fetch(new CancellationToken(true)); throw new InvalidOperationException("Pre-cancelled fetch succeeded."); }
      catch (OperationCanceledException) { }
      Require(handler.Requests == calls, "Pre-cancelled fetch made a request.");
      using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        Require(feed.Load() == null && !Fetch().Persisted, "A locked cache was replaced.");
      Require(File.ReadAllText(path) == valid, "Failed writes changed the last good table.");
      File.WriteAllText(path, valid.Replace("\"Sha256\":\"", "\"Sha256\":\"0"));
      Require(feed.Load() == null, "A damaged table passed its content check.");
      File.WriteAllText(path, """{"foreign":true}""");
      var live = Fetch();
      Require(!live.Persisted && live.Catalog.SameRates(first.Catalog) && feed.Load() == null &&
        File.ReadAllText(path) == """{"foreign":true}""" && Directory.GetFiles(folder.FullName).Length == 1,
        "An unrelated cache was overwritten, a temp file survived, or live rates were discarded.");
      CheckRefreshSchedule(Path.Combine(folder.FullName, "daily.json"), now, changed);
    }
    finally
    {
      SettingsStore.EnsureNoReparsePoints(folder.FullName);
      SettingsStore.EnsureNoReparsePoints(path);
      File.Delete(path);
      folder.Delete();
    }
  }

  private static void CheckRefreshSchedule(string file, DateTimeOffset now, string changed)
  {
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var handler = new OfflineHandler();
      var feed = new StatusbarPriceFeed(file, handler) { UtcNow = () => now };
      using var sync = new StatusbarPriceSync(feed, () => { });
      static void Pump(Task pending)
      {
        var task = pending.WaitAsync(TimeSpan.FromSeconds(8));
        if (!task.IsCompleted)
        {
          var frame = new DispatcherFrame();
          task.GetAwaiter().OnCompleted(() => frame.Continue = false);
          Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
      }
      Pump(sync.RefreshAsync());
      now = now.AddHours(23);
      Pump(sync.RefreshAsync());
      Require(handler.Requests == 1 && !sync.Busy, "A fresh snapshot triggered another update.");
      now = now.AddHours(1);
      handler.Next = new(HttpStatusCode.OK) { Content = new StringContent(changed, Encoding.UTF8, "text/markdown") };
      Pump(sync.RefreshAsync());
      var latest = sync.Catalog;
      Require(handler.Requests == 2 && !latest.SameRates(StatusbarPriceCatalog.Bundled), "A due update was not adopted.");
      handler.Next = new(HttpStatusCode.ServiceUnavailable);
      Pump(sync.RefreshAsync(force: true));
      Require(handler.Requests == 3 && sync.Label.Contains("更新失败") && sync.DetailSource.Contains("更新失败") &&
        ReferenceEquals(sync.Catalog, latest),
        "A failed manual update discarded the last good prices.");
      var rows = new List<StatusbarDetailRow>();
      StatusbarApiCost.Empty.AddRows(rows, priceSource: sync.DetailSource);
      Require(rows.Single(r => r.Label == "价格来源").Value.Contains("沿用"), "Missing price freshness in session cost rows.");
      var second = new OfflineHandler();
      using var reopened = new StatusbarPriceSync(new StatusbarPriceFeed(file, second) { UtcNow = () => now }, () => { });
      Pump(reopened.RefreshAsync());
      Require(second.Requests == 0 && reopened.Catalog.SameRates(latest) && reopened.DetailSource.Contains("核对于"),
        "A warm restart ignored a fresh price cache.");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(file);
      File.Delete(file);
    }
  }

  private static HttpContent Table() => new StringContent(StatusbarPriceCatalog.Snapshot, Encoding.UTF8, "text/markdown");
  private sealed class Unseekable(byte[] data) : MemoryStream(data, writable: false)
  { public override bool CanSeek => false; }

  private sealed class OfflineHandler : HttpMessageHandler
  {
    internal int Requests;
    internal HttpResponseMessage? Next;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Requests++;
      Require(request.Method == HttpMethod.Get && request.RequestUri?.OriginalString == "https://developers.openai.com/api/docs/pricing.md" &&
        request.Content == null && request.Headers.All(header => header.Key == "Accept") && cancellationToken.CanBeCanceled,
        "The feed must use an anonymous, cancellable GET to the fixed official URL.");
      var response = Next ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = Table() };
      Next = null;
      return Task.FromResult(response);
    }
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("Price feed: " + message); }
}
