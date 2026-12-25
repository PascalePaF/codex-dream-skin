using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed record GitHubUpdateAsset(string Name, Uri Url, long Size, string Sha256);
internal sealed record GitHubUpdateRelease(string Version, GitHubUpdateAsset Setup, GitHubUpdateAsset Checksums)
{
  internal ManagerUpdateDownloadRecord Record => new(1, Version, Setup.Name, Setup.Size, Setup.Sha256);
}

internal sealed class GitHubUpdateClient : IDisposable
{
  internal const string Repository = "PascalePaF/codex-dream-skin";
  internal static readonly Uri ReleasesUri = new("https://api.github.com/repos/" + Repository + "/releases?per_page=100");
  private readonly HttpClient _http;
  private readonly Func<int, CancellationToken, Task> _retryDelay;
  public GitHubUpdateClient(HttpMessageHandler? handler = null, Func<int, CancellationToken, Task>? retryDelay = null)
  {
    _retryDelay = retryDelay ?? Task.Delay;
    _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
      ConnectTimeout = TimeSpan.FromSeconds(12), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
      { Timeout = Timeout.InfiniteTimeSpan };
    _http.DefaultRequestHeaders.UserAgent.ParseAdd("codex-dream-skin-updater/1.0");
  }
  public async Task<GitHubUpdateRelease?> CheckAsync(string currentVersion, CancellationToken cancellation)
  {
    var current = GitHubUpdateVersion.Parse(currentVersion);
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation); limit.CancelAfter(TimeSpan.FromSeconds(45));
    var bytes = await RetryNetworkAsync(async () =>
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUri);
      request.Headers.Accept.ParseAdd("application/vnd.github+json");
      request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
      using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
      RequireOk(response);
      return await ReadBoundedAsync(response, 2 * 1024 * 1024, null, limit.Token).ConfigureAwait(false);
    }, limit.Token).ConfigureAwait(false);
    using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 24 });
    ManagerUpdateProtocol.NoDuplicates(document.RootElement);
    if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 100)
      throw new InvalidDataException("GitHub 版本列表无效。");
    JsonElement? newest = null; var newestVersion = current;
    foreach (var release in document.RootElement.EnumerateArray())
    {
      if (release.ValueKind != JsonValueKind.Object || Boolean(release, "draft") || Boolean(release, "prerelease")) continue;
      if (!GitHubUpdateVersion.TryParse(String(release, "tag_name", 48), out var version) || version.CompareTo(newestVersion) <= 0) continue;
      newest = release; newestVersion = version;
    }
    if (newest is null) return null;
    var tag = newestVersion.ToString(); var selected = newest.Value;
    if (!DateTimeOffset.TryParse(String(selected, "published_at", 48), System.Globalization.CultureInfo.InvariantCulture,
      System.Globalization.DateTimeStyles.AssumeUniversal, out var published) || published > DateTimeOffset.UtcNow.AddMinutes(5))
      throw new InvalidDataException("这个版本尚未正式公开发布。");
    if (!selected.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array || assets.GetArrayLength() > 64)
      throw new InvalidDataException("发布资产列表无效。");
    var setup = Asset(assets, tag, ManagerUpdateProtocol.SetupName(tag), ManagerUpdateProtocol.MaxSetupBytes);
    var sums = Asset(assets, tag, "SHA256SUMS.txt", 65536);
    return new(tag, setup, sums);
  }
  private static GitHubUpdateAsset Asset(JsonElement assets, string version, string name, long maximum)
  {
    var matches = assets.EnumerateArray().Where(asset => String(asset, "name", 160) == name).ToArray();
    if (matches.Length != 1) throw new InvalidDataException("正式发布缺少唯一的 Windows 安装包或校验清单。");
    var item = matches[0];
    var digest = String(item, "digest", 80);
    var expected = new Uri($"https://github.com/{Repository}/releases/download/{version}/{name}");
    if (String(item, "state", 24) != "uploaded" || !item.TryGetProperty("size", out var sizeProperty) ||
      !sizeProperty.TryGetInt64(out var size) || size < 1 || size > maximum ||
      digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !ManagerUpdateProtocol.IsHash(digest[7..]) ||
      String(item, "browser_download_url", 1024) != expected.AbsoluteUri)
      throw new InvalidDataException("发布资产的来源、大小或 GitHub 摘要不符合自动更新要求。");
    return new(name, expected, size, digest[7..]);
  }
  private static bool Boolean(JsonElement element, string name)
  {
    if (!element.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
      throw new InvalidDataException("GitHub 发布状态不完整。");
    return value.GetBoolean();
  }
  private static string? String(JsonElement element, string name, int maximum)
  {
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
    var text = value.GetString(); return text?.Length <= maximum ? text : null;
  }
  public async Task<string> DownloadAsync(ManagerUpdateInstallation installation, GitHubUpdateRelease release,
    IProgress<double>? progress, CancellationToken cancellation)
  {
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation); limit.CancelAfter(TimeSpan.FromMinutes(15));
    var token = limit.Token;
    foreach (var asset in new[] { release.Setup, release.Checksums })
    {
      var expectedName = asset == release.Setup ? ManagerUpdateProtocol.SetupName(release.Version) : "SHA256SUMS.txt";
      var maximum = asset == release.Setup ? ManagerUpdateProtocol.MaxSetupBytes : 65536;
      if (asset.Name != expectedName || asset.Url.AbsoluteUri != $"https://github.com/{Repository}/releases/download/{release.Version}/{expectedName}" ||
          asset.Size < 1 || asset.Size > maximum || !ManagerUpdateProtocol.IsHash(asset.Sha256))
        throw new InvalidDataException("更新资产来源无效。");
    }
    var sums = await RetryNetworkAsync(async () =>
    {
      using var response = await DownloadResponseAsync(release.Checksums.Url, token).ConfigureAwait(false);
      return await ReadBoundedAsync(response, 65536, release.Checksums.Size, token).ConfigureAwait(false);
    }, token).ConfigureAwait(false);
    if (Digest(sums) != release.Checksums.Sha256) throw new InvalidDataException("GitHub 校验清单摘要不一致。");
    var expected = ReadChecksum(sums, release.Setup.Name);
    if (expected != release.Setup.Sha256) throw new InvalidDataException("发布清单与 GitHub 的安装包摘要不一致。");
    var path = ManagerUpdateProtocol.DownloadPath(installation, release.Version, expected);
    using var lease = ManagerUpdateMaintenance.Acquire(installation);
    if (File.Exists(path))
    { ManagerUpdateProtocol.Verify(path, release.Setup.Size, expected, token); RecordDownload(path, release); progress?.Report(100); return path; }
    var created = ManagerUpdateMaintenance.PrepareDownload(installation, release, token);
    try { return await RetryNetworkAsync(() => DownloadSetupAsync(path, release, progress, token), token).ConfigureAwait(false); }
    catch
    {
      if (created) ManagerUpdateMaintenance.RemoveIfEmpty(Path.GetDirectoryName(path)!);
      throw;
    }
  }
  private async Task<string> DownloadSetupAsync(string path, GitHubUpdateRelease release, IProgress<double>? progress, CancellationToken token)
  {
    var directory = Path.GetDirectoryName(path)!;
    var temporary = ManagerUpdateProtocol.Child(directory, ".download-" + Guid.NewGuid().ToString("N") + ".part");
    using var response = await DownloadResponseAsync(release.Setup.Url, token).ConfigureAwait(false);
    RequireLength(response, release.Setup.Size, release.Setup.Size);
    using var parents = CacheFileHandles.HoldParents([temporary]);
    CacheFileHandles.FileFacts? completed = null;
    try
    {
      using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
      await using (var destination = CacheFileHandles.CreateStagingFile(temporary))
      {
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[65536]; long count = 0; var lastPercent = -1;
        while (true)
        {
          var read = await source.ReadAsync(buffer, token).ConfigureAwait(false); if (read == 0) break;
          count += read; if (count > release.Setup.Size) throw new InvalidDataException("下载大小超出发布清单。");
          hash.AppendData(buffer, 0, read); await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
          var percent = Math.Min(99, (int)(count * 100 / release.Setup.Size));
          if (percent != lastPercent) { lastPercent = percent; progress?.Report(percent); }
        }
        if (count != release.Setup.Size) throw new HttpIOException(HttpRequestError.ResponseEnded, "安装包下载中断。");
        if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != release.Setup.Sha256)
          throw new InvalidDataException("下载未完整通过 SHA-256 校验，未运行安装包。");
        await destination.FlushAsync(token).ConfigureAwait(false); destination.Flush(true);
        token.ThrowIfCancellationRequested();
        CacheFileHandles.MarkDeleted(destination.SafeFileHandle, delete: false);
        completed = CacheFileHandles.Facts(destination.SafeFileHandle, temporary);
      }
      token.ThrowIfCancellationRequested(); ManagerUpdateProtocol.Safe(path); ManagerUpdateProtocol.Safe(temporary);
      File.Move(temporary, path, overwrite: false); completed = null;
      RecordDownload(path, release);
      progress?.Report(100); return path;
    }
    finally
    {
      if (completed is not null) ManagerUpdateMaintenance.DiscardUnpublished(temporary, completed);
    }
  }
  private static void RecordDownload(string path, GitHubUpdateRelease release)
  {
    var recordPath = ManagerUpdateProtocol.Child(Path.GetDirectoryName(path)!, "download.json");
    var record = release.Record;
    if (File.Exists(recordPath))
    {
      if (ManagerUpdateProtocol.Read<ManagerUpdateDownloadRecord>(recordPath) != record) throw new IOException("更新缓存归属记录不一致。");
    }
    else ManagerUpdateProtocol.WriteNew(recordPath, record);
  }
  internal static string ReadChecksum(byte[] bytes, string setupName)
  {
    var text = new UTF8Encoding(false, true).GetString(bytes);
    var lines = text.TrimStart('\uFEFF').Split('\n');
    if (lines.Length > 65) throw new InvalidDataException("发布校验清单过大。");
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var raw in lines)
    {
      var line = raw.TrimEnd('\r'); if (line.Length == 0) continue;
      if (line.Length < 67 || line.Length > 256 || !ManagerUpdateProtocol.IsHash(line[..64]) || line[64] != ' ' || line[65] is not (' ' or '*'))
        throw new InvalidDataException("发布校验清单格式无效。");
      var name = line[66..];
      if (name.Length == 0 || name is "." or ".." || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
        !values.TryAdd(name, line[..64])) throw new InvalidDataException("发布校验清单含重复或非法文件名。");
    }
    return values.TryGetValue(setupName, out var hash) ? hash : throw new InvalidDataException("发布校验清单缺少 Windows 安装包。");
  }
  private async Task<HttpResponseMessage> DownloadResponseAsync(Uri original, CancellationToken cancellation)
  {
    var uri = original;
    for (var redirects = 0; redirects <= 2; redirects++)
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, uri);
      var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
      if (response.StatusCode == HttpStatusCode.OK) return response;
      if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
      {
        var next = response.Headers.Location; response.Dispose();
        if (next is null || !AllowedAssetRedirect(next)) throw new InvalidDataException("更新下载被重定向到未经允许的地址。");
        uri = next; continue;
      }
      try { RequireOk(response); } finally { response.Dispose(); }
    }
    throw new InvalidDataException("更新下载重定向次数过多。");
  }
  internal static bool AllowedAssetRedirect(Uri uri)
  {
    if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
      !uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
      uri.AbsoluteUri.Length > 8192 || uri.OriginalString.Contains('\\')) return false;
    var rawPath = uri.OriginalString.Split('?')[0];
    if (rawPath.Contains('%') || rawPath.Contains("/../", StringComparison.Ordinal) || rawPath.Contains("/./", StringComparison.Ordinal)) return false;
    var parts = uri.AbsolutePath.Split('/');
    return parts.Length == 4 && parts[1] == "github-production-release-asset" && parts[2].Length > 0 && parts[2].All(char.IsAsciiDigit) &&
      parts[3].Length > 0 && parts[3].All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
  }
  private static void RequireOk(HttpResponseMessage response)
  {
    if (response.StatusCode == HttpStatusCode.OK) return;
    if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests || response.Headers.Contains("Retry-After"))
      throw new HttpRequestException("GitHub 暂时限制检查频率，请稍后重试。", null, HttpStatusCode.TooManyRequests);
    throw new HttpRequestException("暂时无法从 GitHub 获取更新。", null, response.StatusCode);
  }
  // Retry a GET from its trusted origin, never a signed redirect or a partial
  // file. The original deadline covers all attempts and delays. Validation,
  // local disk errors, TLS failures and rate limits are terminal for this poll.
  private async Task<T> RetryNetworkAsync<T>(Func<Task<T>> operation, CancellationToken token)
  {
    for (var attempt = 0; ; attempt++)
    {
      token.ThrowIfCancellationRequested();
      try { return await operation().ConfigureAwait(false); }
      catch (Exception error) when (Transient(error))
      {
        token.ThrowIfCancellationRequested();
        if (attempt >= 2) throw;
        await _retryDelay((400 << attempt) + Random.Shared.Next(200), token).ConfigureAwait(false);
      }
    }
  }
  private static bool Transient(Exception error) => error switch
  {
    HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
      or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => true,
    HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError
      or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } => true,
    HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError } => true,
    OperationCanceledException { InnerException: TimeoutException } => true,
    _ => false
  };
  private static void RequireLength(HttpResponseMessage response, long maximum, long? exact)
  {
    var length = response.Content.Headers.ContentLength;
    if (length.HasValue && (length < 0 || length > maximum || (exact.HasValue && length != exact)))
      throw new InvalidDataException("更新响应大小与清单不符。");
    if (response.Content.Headers.ContentEncoding.Count != 0) throw new InvalidDataException("更新响应使用了未允许的内容编码。");
  }
  private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, long? exact, CancellationToken cancellation)
  {
    RequireLength(response, maximum, exact);
    await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
    using var memory = new MemoryStream(); var buffer = new byte[16384];
    while (true)
    {
      var read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false); if (read == 0) break;
      if (memory.Length + read > maximum) throw new InvalidDataException("更新响应超出大小上限。");
      memory.Write(buffer, 0, read);
    }
    if ((exact ?? response.Content.Headers.ContentLength) is long length && memory.Length != length)
      throw new HttpIOException(HttpRequestError.ResponseEnded, "更新响应不完整。");
    return memory.ToArray();
  }
  internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
  public void Dispose() => _http.Dispose();
}
