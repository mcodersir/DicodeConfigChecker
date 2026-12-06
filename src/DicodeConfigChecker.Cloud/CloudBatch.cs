using System.Net.Http.Headers;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Dicode.ConfigChecker.Core;

internal sealed record Observation(int MedianMs, int AverageMs, int SpreadMs, int Successes, IPAddress ExitIp, double? DownloadMbps = null)
{
    public const int Attempts = 3;
}

internal sealed class CloudBatch(RuntimeLocator runtimes, CloudNetwork network, Uri witness, int parallelism)
{
    private const int DownloadBytes = 256 * 1024;
    private static readonly Uri DownloadUrl = new("https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.419/dotnet-sdk-8.0.419-linux-x64.tar.gz");

    public async Task<IPAddress> BaselineAsync(CancellationToken token)
    {
        using var client = new HttpClient(network.DirectHandler()) { Timeout = TimeSpan.FromSeconds(6) };
        return await WitnessAsync(client, token) ?? throw new InvalidOperationException("witness_unavailable");
    }

    public async Task<Dictionary<Candidate, Observation?>> RunAsync(
        Candidate[] candidates, IPAddress baseline, CancellationToken token, bool validateDownload = false,
        IReadOnlyDictionary<Candidate, IPAddress>? expectedExit = null,
        Action<IReadOnlyDictionary<Candidate, Observation?>>? onPageCompleted = null)
    {
        var output = new Dictionary<Candidate, Observation?>();
        foreach (var group in candidates.GroupBy(item => item.Runtime))
        {
            var executable = runtimes.Find(group.Key) ?? throw new InvalidOperationException("core_missing");
            var started = false;
            foreach (var page in group.Chunk(64))
                await RunPageAsync(group.Key, executable, page);
            if (!started) throw new InvalidOperationException("core_batch_unavailable");

            async Task RunPageAsync(RuntimeKind kind, string path, Candidate[] page)
            {
                BatchRuntime session;
                try
                {
                    session = await BatchRuntime.StartAsync(kind, path, page, TimeSpan.FromSeconds(5), token, strict: true);
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is InvalidOperationException or OperationCanceledException)
                {
                    if (page.Length == 1) { output[page[0]] = null; onPageCompleted?.Invoke(output); return; }
                    var middle = page.Length / 2;
                    await RunPageAsync(kind, path, page[..middle]);
                    await RunPageAsync(kind, path, page[middle..]);
                    return;
                }
                started = true;
                await using (session)
                {
                    using var gate = new SemaphoreSlim(parallelism);
                    var samples = await Task.WhenAll(page.Select(async candidate =>
                    {
                        await gate.WaitAsync(token);
                        try { return (candidate, await ProbeAsync(session.Ports[candidate], baseline, token)); }
                        finally { gate.Release(); }
                    }));
                    using var downloads = new SemaphoreSlim(Math.Min(4, parallelism));
                    var completed = await Task.WhenAll(samples.Select(async entry =>
                    {
                        var (candidate, sample) = entry;
                        if (validateDownload && sample is { MedianMs: < CloudRun.MaximumDelayMs }
                            && (expectedExit is null || expectedExit[candidate].Equals(sample.ExitIp)))
                        {
                            await downloads.WaitAsync(token);
                            try
                            {
                                var download = await MeasureDownloadAsync(session.Ports[candidate], token);
                                return (candidate, sample with { DownloadMbps = download });
                            }
                            finally { downloads.Release(); }
                        }
                        return (candidate, validateDownload ? null : sample);
                    }));
                    foreach (var (candidate, sample) in completed) output[candidate] = sample;
                    onPageCompleted?.Invoke(output);
                }
            }
        }
        return output;
    }

    private async Task<Observation?> ProbeAsync(int port, IPAddress baseline, CancellationToken token)
    {
        var hits = new List<int>();
        for (var attempt = 0; attempt < Observation.Attempts; attempt++)
        {
            using var client = CreateProxyClient(port);
            var delay = await MeasureDelayAsync(client, token);
            if (delay is not null) hits.Add(delay.Value);
            if (hits.Count + Observation.Attempts - attempt - 1 < 2) return null;
        }
        if (hits.Count < 2) return null;

        using var verifier = CreateProxyClient(port);
        var exitAddress = await WitnessAsync(verifier, token);
        if (exitAddress is null || exitAddress.Equals(baseline)) return null;

        var ms = hits.Order().ToArray();
        var median = (ms[(ms.Length - 1) / 2] + ms[ms.Length / 2] + 1) / 2;
        return new(median, (int)Math.Round(ms.Average()), ms[^1] - ms[0], ms.Length, exitAddress);
    }

    private static HttpClient CreateProxyClient(int port) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = true,
        Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = TimeSpan.FromSeconds(5) };

    private static async Task<int?> MeasureDelayAsync(HttpClient client, CancellationToken token)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            using var response = await client.GetAsync("https://www.gstatic.com/generate_204",
                HttpCompletionOption.ResponseHeadersRead, token);
            return response.StatusCode == HttpStatusCode.NoContent
                ? (int)Math.Max(1, watch.ElapsedMilliseconds)
                : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException) { return null; }
    }

    private static async Task<double?> MeasureDownloadAsync(int port, CancellationToken token)
    {
        using var client = CreateProxyClient(port);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            const long offset = 0;
            using var request = new HttpRequestMessage(HttpMethod.Get, DownloadUrl);
            request.Headers.Range = new RangeHeaderValue(offset, offset + DownloadBytes - 1);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentLength != DownloadBytes
                || response.Content.Headers.ContentRange is not { Unit: "bytes" } range
                || range.From != offset || range.To != offset + DownloadBytes - 1)
                return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[32 * 1024];
            var remaining = DownloadBytes;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), deadline.Token);
                if (read == 0) return null;
                remaining -= read;
            }
            var mbps = DownloadBytes * 8 / (Math.Max(.001, watch.Elapsed.TotalSeconds) * 1_000_000);
            return Math.Max(0.01, Math.Round(mbps, 2));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException) { return null; }
    }

    private async Task<IPAddress?> WitnessAsync(HttpClient client, CancellationToken token)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            using var response = await client.GetAsync(witness, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                return null;
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[257];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, limit.Token);
            if (count == buffer.Length) return null;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1
                || !root.TryGetProperty("ip", out var ip) || ip.ValueKind != JsonValueKind.String
                || !IPAddress.TryParse(ip.GetString(), out var address) || !network.IsPublic(address))
                return null;
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or JsonException or OperationCanceledException) { return null; }
    }
}
