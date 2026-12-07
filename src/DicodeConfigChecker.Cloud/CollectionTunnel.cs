using System.Net;
using Dicode.ConfigChecker.Core;

internal static class CollectionTunnel
{
    public static async Task<CloudSources.Collection> CollectAsync(CloudNetwork network, RuntimeLocator runtimes,
        string[] channels, SourceSettings settings, CancellationToken token, Action<int, int, int, int>? onProgress = null)
    {
        var collector = new CloudSources(network);
        var subscription = Environment.GetEnvironmentVariable("DICODE_TELEGRAM_SUB_URL");
        if (string.IsNullOrWhiteSpace(subscription))
            return await collector.CollectAsync(channels, settings, token, onProgress: onProgress);
        if (!Uri.TryCreate(subscription, UriKind.Absolute, out var url) || !CloudSources.ValidEndpoint(url))
            throw new InvalidOperationException("telegram_subscription_invalid");

        using var direct = new HttpClient(network.DirectHandler()) { Timeout = TimeSpan.FromSeconds(10) };
        var body = await CloudSources.FetchAsync(direct, url, token)
            ?? throw new InvalidOperationException("telegram_subscription_unreachable");
        if (!CloudSources.Links().IsMatch(body))
        {
            try { body = CloudSources.DecodeSubscription(body); }
            catch (FormatException) { throw new InvalidOperationException("telegram_subscription_invalid"); }
        }

        var rawProfiles = CloudSources.Links().Matches(body).Select(match => CloudSources.Parse(match.Value, "collection"))
            .OfType<Candidate>().DistinctBy(CloudSources.Fingerprint).Take(12);
        foreach (var raw in rawProfiles)
        {
            var profile = await network.PinAsync(raw, token);
            var binary = runtimes.Find(raw.Runtime);
            if (profile is null || binary is null) continue;
            BatchRuntime batch;
            try { batch = await BatchRuntime.StartAsync(raw.Runtime, binary, [profile], TimeSpan.FromSeconds(5), token, strict: true); }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is InvalidOperationException or OperationCanceledException)
            { continue; }
            await using (batch)
            {
                using var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = true,
                    Proxy = new WebProxy($"socks5://127.0.0.1:{batch.Ports[profile]}")
                };
                using var telegram = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                telegram.DefaultRequestHeaders.UserAgent.ParseAdd("DicodeConfigChecker/3.0");
                var preview = await CloudSources.FetchAsync(telegram, new Uri("https://t.me/s/dicodeir"), token);
                if (preview is null || !preview.Contains("tgme_widget_message", StringComparison.OrdinalIgnoreCase)) continue;
                return await collector.CollectAsync(channels, settings, token, telegram, onProgress);
            }
        }
        throw new InvalidOperationException("telegram_tunnel_unavailable");
    }
}
