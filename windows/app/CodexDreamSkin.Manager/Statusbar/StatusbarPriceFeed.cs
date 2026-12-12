using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed record StatusbarPriceSnapshot(StatusbarPriceCatalog Catalog, DateTimeOffset CheckedUtc, bool Persisted);

/// <summary>One anonymous request for the public price table. The caller owns refresh scheduling.</summary>
internal sealed class StatusbarPriceFeed : IDisposable
{
  private const string Endpoint = "https://developers.openai.com/api/docs/pricing.md";
  private const string CacheKind = "codex-dream-skin/openai-pricing/1";
  internal const int DocumentLimit = 256 * 1024;
  private const int CacheLimit = 6 * DocumentLimit + 512; // Worst-case JSON escaping.
  private static readonly DateTimeOffset BundledUtc = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
  private static readonly UTF8Encoding Utf8 = new(false, true);
  private sealed record Entry(string Kind, DateTimeOffset CheckedUtc, string Markdown, string Sha256);
  private readonly string _cachePath;
  private readonly HttpClient _http;
  internal Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;

  internal StatusbarPriceFeed(string cachePath, HttpMessageHandler? handler = null)
  {
    _cachePath = cachePath;
    _http = new HttpClient(handler ?? new SocketsHttpHandler
    {
      AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
      ConnectTimeout = TimeSpan.FromSeconds(8), MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0
    });
  }

  internal StatusbarPriceSnapshot? Load()
  {
    try
    {
      var entry = ReadEntry(CachePath());
      if (entry == null || entry.CheckedUtc < BundledUtc || entry.CheckedUtc > UtcNow()) return null;
      return new(StatusbarPriceCatalog.Parse(entry.Markdown), entry.CheckedUtc, true);
    }
    catch (Exception error) when (CacheError(error)) { return null; }
  }

  internal async Task<StatusbarPriceSnapshot> FetchAsync(CancellationToken token)
  {
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
    limit.CancelAfter(TimeSpan.FromSeconds(20));
    token = limit.Token;
    token.ThrowIfCancellationRequested();
    using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
    request.Headers.Accept.ParseAdd("text/markdown");
    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    if (response.StatusCode != HttpStatusCode.OK || (response.RequestMessage?.RequestUri is { } uri && uri.OriginalString != Endpoint))
      throw new HttpRequestException($"无法获取官方价格表（HTTP {(int)response.StatusCode}）。");
    var headers = response.Content.Headers;
    var type = headers.ContentType;
    var length = headers.ContentLength;
    if (!string.Equals(type?.MediaType, "text/markdown", StringComparison.OrdinalIgnoreCase) ||
        (type?.CharSet is { } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)) ||
        headers.ContentEncoding.Count != 0 || headers.ContentRange != null || length is <= 0 or > DocumentLimit)
      throw new InvalidDataException("官方价格表的格式或大小无效。");

    // Read one extra byte so a missing or understated Content-Length cannot bypass the bound.
    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
    var bytes = new byte[(int)(length ?? DocumentLimit) + 1];
    int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
    if (count == 0 || count == bytes.Length || (length.HasValue && count != length))
      throw new InvalidDataException("官方价格表不完整或超出大小限制。");
    string markdown;
    try { markdown = Utf8.GetString(bytes, 0, count); }
    catch (DecoderFallbackException error) { throw new InvalidDataException("官方价格表编码无效。", error); }
    var catalog = StatusbarPriceCatalog.Parse(markdown);
    token.ThrowIfCancellationRequested();
    var now = UtcNow();
    var entry = new Entry(CacheKind, now, markdown, Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, count))));
    try { Save(entry, token); }
    catch (Exception error) when (CacheError(error)) { return new(catalog, now, false); }
    return new(catalog, now, true);
  }

  private string CachePath()
  {
    if (!Path.IsPathFullyQualified(_cachePath)) throw new IOException();
    var path = Path.GetFullPath(_cachePath);
    if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0 || Path.GetFileName(path).Length == 0)
      throw new IOException();
    SettingsStore.EnsureNoReparsePoints(path);
    return path;
  }

  // Only replace a cache in our own format. A foreign or damaged file stays untouched.
  private static Entry? ReadEntry(string path)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    if (!File.Exists(path)) return null;
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    var length = input.Length;
    if (length is < 1 or > CacheLimit) throw new InvalidDataException();
    var bytes = new byte[(int)length];
    input.ReadExactly(bytes);
    using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
    var root = document.RootElement;
    if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
        root.Deserialize<Entry>() is not { Kind: CacheKind, Markdown.Length: > 0 and <= DocumentLimit } value ||
        value.CheckedUtc == default || value.CheckedUtc.Offset != TimeSpan.Zero || Utf8.GetByteCount(value.Markdown) > DocumentLimit ||
        value.Sha256 != Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value.Markdown)))) throw new InvalidDataException();
    return value;
  }

  private void Save(Entry entry, CancellationToken token)
  {
    var path = CachePath();
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    SettingsStore.EnsureNoReparsePoints(temporary);
    var created = false;
    try
    {
      using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        created = true;
        JsonSerializer.Serialize(output, entry);
        output.Flush(true);
      }
      var previous = ReadEntry(path);
      SettingsStore.EnsureNoReparsePoints(temporary);
      token.ThrowIfCancellationRequested();
      File.Move(temporary, path, overwrite: previous != null);
      created = false;
    }
    finally
    {
      if (created) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); }
    }
  }

  private static bool CacheError(Exception error) => error is IOException or UnauthorizedAccessException or
    InvalidDataException or JsonException or ArgumentException or NotSupportedException or System.Security.SecurityException;

  public void Dispose() => _http.Dispose();
}
