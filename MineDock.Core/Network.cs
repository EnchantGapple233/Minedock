using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;

namespace MineDock.Core;

public sealed class Network : IDisposable
{
    private const int SegmentCount = 16;
    private static readonly SemaphoreSlim SegmentGate = new(SegmentCount);
    private readonly HttpClient _client;
    public SourceMode Source { get; set; }
    public Network(HttpMessageHandler? handler = null)
    {
        _client = new(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxResponseDrainSize = 0
        });
        _client.Timeout = Timeout.InfiniteTimeSpan;
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"MineDock/{UpdateService.CurrentVersion} (Windows desktop)");
    }
    public static string? Mirror(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        return u.Host switch
        {
            "libraries.minecraft.net" => "https://bmclapi2.bangbang93.com/maven" + u.PathAndQuery,
            "resources.download.minecraft.net" => "https://bmclapi2.bangbang93.com/assets" + u.PathAndQuery,
            "piston-meta.mojang.com" or "piston-data.mojang.com" or "launchermeta.mojang.com"
                or "launcher.mojang.com"
                => "https://bmclapi2.bangbang93.com" + u.PathAndQuery,
            _ => null
        };
    }
    public IEnumerable<string> Candidates(string url)
    {
        var mirror = Mirror(url);
        if (Source == SourceMode.Official || mirror is null) return [url];
        return Source == SourceMode.Bmclapi ? [mirror] : [mirror, url];
    }
    public async Task<JsonNode> Json(string url, CancellationToken ct = default)
    {
        Exception? last = null;
        var lastHost = new Uri(url).Host;
        foreach (var candidate in Candidates(url))
        {
            lastHost = new Uri(candidate).Host;
            for (var attempt = 0; attempt < 2; attempt++)
            {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                using var response = await _client.GetAsync(candidate, timeout.Token);
                response.EnsureSuccessStatusCode();
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token))
                       ?? throw new InvalidDataException("服务器返回了空数据。");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { last = ex; if (attempt == 0) await Task.Delay(300, ct); }
            }
        }
        throw new IOException($"获取数据失败：{lastHost}。{Friendly(last)}", last);
    }
    public async Task<JsonNode> Post(string url, object body, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var response = await _client.PostAsJsonAsync(url, body, timeout.Token);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token))!;
    }
    public async Task<string> Text(string url, CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var candidate in Candidates(url))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try { return await _client.GetStringAsync(candidate, timeout.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { last = ex; }
        }
        throw new IOException($"获取校验信息失败：{new Uri(url).Host}。{Friendly(last)}", last);
    }
    public Task Download(PlannedFile file, string cache, Action<long>? progress, CancellationToken ct)
        => DownloadFile(file, cache, progress is null ? null : update =>
        {
            if (update.Transferred > 0) progress(update.Transferred);
        }, ct);

    internal async Task DownloadFile(PlannedFile file, string cache, Action<FileDownloadProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file.Hash)) throw new InvalidDataException("远程文件缺少上游校验值：" + file.Label);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(cache);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            file.Url + "|" + file.HashAlgorithm + "|" + file.Hash)));
        var target = Path.Combine(cache, key);
        if (File.Exists(target) && await Valid(target, file, ct)) { file.CachePath = target; return; }
        var partial = target + ".part";
        long? expectedLength = file.Size > 0 ? file.Size : null;
        var meter = new TransferMeter(progress);
        void Complete()
        {
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target, true);
            DeleteSegments(partial);
            file.CachePath = target;
        }

        Exception? last = null;
        await foreach (var candidate in DownloadCandidates(file.Url, ct))
        {
            var rangesAllowed = true;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var offset = ExistingLength(partial, expectedLength);
                    if (offset > 0 && offset == expectedLength)
                    {
                        if (await Valid(partial, file, ct)) { Complete(); return; }
                        File.Delete(partial);
                        DeleteSegments(partial);
                        offset = 0;
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(30));
                    using var request = PayloadRequest(new Uri(candidate), offset > 0 ? offset : null);
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        throw new InvalidDataException("下载来源无法从该断点继续。");
                    response.EnsureSuccessStatusCode();
                    if (offset == 0 && rangesAllowed && file.Size >= 16L * 1024 * 1024 &&
                        response.StatusCode == HttpStatusCode.OK &&
                        response.Content.Headers.ContentLength == file.Size && response.Headers.AcceptRanges.Contains("bytes"))
                    {
                        var resolved = response.RequestMessage?.RequestUri ?? request.RequestUri!;
                        response.Dispose();
                        await DownloadSegments(resolved, partial, file.Size, meter, timeout.Token);
                    }
                    else
                    {
                        await DownloadBody(response, partial, offset, expectedLength, meter, timeout.Token);
                    }
                    if (!await Valid(partial, file, ct))
                        throw new InvalidDataException("文件大小或校验和不匹配。");
                    Complete();
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    last = ex;
                    if (ex is InvalidDataException or NotSupportedException)
                    {
                        rangesAllowed = false;
                        DeleteSegments(partial);
                        File.Delete(partial);
                        meter.Reset(0, expectedLength);
                    }
                    if (attempt == 0) await Task.Delay(400, ct);
                }
            }
        }
        throw new IOException($"下载失败：{file.Label}。{Friendly(last)}", last);
    }
    private static HttpRequestMessage PayloadRequest(Uri uri, long? start = null, long? end = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (start.HasValue)
        {
            request.Headers.Range = new RangeHeaderValue(start, end);
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }
        if (uri.Host == "api.github.com" && uri.AbsolutePath.Contains("/releases/assets/", StringComparison.Ordinal))
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return request;
    }

    private static long ExistingLength(string path, long? limit)
    {
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (limit.HasValue && length > limit.Value)
        {
            File.Delete(path);
            return 0;
        }
        return length;
    }

    private static long ValidateRange(HttpResponseMessage response, long start, long? end, long? expectedLength)
    {
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
            range.Length is not long length || length <= start || range.From != start ||
            range.To != (end ?? length - 1) || (expectedLength.HasValue && length != expectedLength.Value))
            throw new InvalidDataException("下载来源返回了不正确的文件分段。");
        return length;
    }

    private static async Task DownloadBody(HttpResponseMessage response, string path, long offset, long? expectedLength,
        TransferMeter meter, CancellationToken ct)
    {
        long? length;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (offset <= 0) throw new InvalidDataException("下载来源返回了未请求的文件分段。");
            length = ValidateRange(response, offset, null, expectedLength);
        }
        else
        {
            offset = 0;
            length = expectedLength ?? response.Content.Headers.ContentLength;
        }

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(path, offset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, true);
        if (output.Length != offset) throw new InvalidDataException("下载缓存的大小发生变化。");
        meter.Reset(offset, length);
        await CopyProgress(input, output, length - offset, meter, ct);
    }

    private static async Task CopyProgress(Stream input, Stream output, long? limit, TransferMeter meter, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (limit.HasValue && read > limit.Value - received)
                throw new InvalidDataException("下载数据超过了预期大小。");
            // Finish the current buffer so the recorded offset matches the saved data when paused.
            await output.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
            received += read;
            meter.Add(read);
            ct.ThrowIfCancellationRequested();
        }
        if (limit.HasValue && received != limit.Value)
            throw new IOException("下载的数据不完整，可以从当前断点重试。");
    }

    private async Task DownloadSegments(Uri uri, string partial, long length, TransferMeter meter, CancellationToken ct)
    {
        var size = (length - 1) / SegmentCount + 1;
        var chunks = Enumerable.Range(0, SegmentCount)
            .Select(i =>
            {
                var start = i * size;
                var end = start + Math.Min(size, length - start) - 1;
                var path = partial + ".segment-" + i;
                return (Path: path, Start: start, End: end, Existing: ExistingLength(path, end - start + 1));
            }).ToArray();
        meter.Reset(chunks.Sum(chunk => chunk.Existing), length);
        using var failure = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAll(chunks.Select(async chunk =>
        {
            var start = chunk.Start + chunk.Existing;
            if (start > chunk.End) return;
            await SegmentGate.WaitAsync(failure.Token);
            try
            {
                using var request = PayloadRequest(uri, start, chunk.End);
                using var reply = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, failure.Token);
                if (reply.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                    throw new NotSupportedException("下载来源未响应分段请求，将改为普通下载。");
                reply.EnsureSuccessStatusCode();
                ValidateRange(reply, start, chunk.End, length);
                await using var input = await reply.Content.ReadAsStreamAsync(failure.Token);
                await using var output = new FileStream(chunk.Path, FileMode.Append, FileAccess.Write, FileShare.None, 81920, true);
                if (output.Length != chunk.Existing) throw new InvalidDataException("下载分段的大小发生变化。");
                await CopyProgress(input, output, chunk.End - start + 1, meter, failure.Token);
            }
            catch { failure.Cancel(); throw; }
            finally { SegmentGate.Release(); }
        }));
        var mergePath = partial + ".merge";
        try
        {
            await using (var merged = new FileStream(mergePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                foreach (var chunk in chunks)
                {
                    await using var input = File.OpenRead(chunk.Path);
                    await input.CopyToAsync(merged, ct);
                }
            }
            File.Move(mergePath, partial, true);
        }
        finally { File.Delete(mergePath); }
    }
    private static void DeleteSegments(string partial)
    {
        for (var i = 0; i < SegmentCount; i++) File.Delete(partial + ".segment-" + i);
    }

    private sealed class TransferMeter(Action<FileDownloadProgress>? report)
    {
        private readonly object _sync = new();
        private long _received;
        private long? _length;

        public void Reset(long received, long? length)
        {
            lock (_sync)
            {
                _received = received;
                _length = length;
                report?.Invoke(new(_received, _length));
            }
        }

        public void Add(int count)
        {
            lock (_sync)
            {
                _received += count;
                report?.Invoke(new(_received, _length, count));
            }
        }
    }
    private async IAsyncEnumerable<string> DownloadCandidates(string url, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var candidate in Candidates(url)) yield return candidate;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "github.com") yield break;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6 || parts[2] != "releases" || parts[3] != "download") yield break;
        string? alternate = null;
        try
        {
            var release = await Json($"https://api.github.com/repos/{parts[0]}/{parts[1]}/releases/tags/{parts[4]}", ct);
            var filename = Uri.UnescapeDataString(parts[5]);
            alternate = release["assets"]?.AsArray().FirstOrDefault(a => a.Str("name") == filename).Str("url");
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        if (Uri.TryCreate(alternate, UriKind.Absolute, out var asset) && asset.Scheme == "https" && asset.Host == "api.github.com")
            yield return asset.AbsoluteUri;
    }
    public static async Task<bool> Valid(string path, PlannedFile file, CancellationToken ct = default)
    {
        if (file.Size > 0 && new FileInfo(path).Length != file.Size) return false;
        if (string.IsNullOrWhiteSpace(file.Hash)) return false;
        await using var stream = File.OpenRead(path);
        using HashAlgorithm algorithm = file.HashAlgorithm.ToUpperInvariant() switch
        {
            "SHA512" => SHA512.Create(), "SHA256" => SHA256.Create(), _ => SHA1.Create()
        };
        var actual = Convert.ToHexString(await algorithm.ComputeHashAsync(stream, ct));
        return actual.Equals(file.Hash, StringComparison.OrdinalIgnoreCase);
    }
    public static string Friendly(Exception? ex) => ex switch
    {
        OperationCanceledException => "请求超时，请重试或切换来源。",
        HttpRequestException h when h.StatusCode == HttpStatusCode.TooManyRequests => "上游请求频率受限，请稍后重试。",
        HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } => "上游 HTTPS 证书校验失败，请切换来源或稍后重试。",
        _ => ex?.Message ?? "未知网络错误。"
    };
    public void Dispose() => _client.Dispose();
}
