using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dicode.ConfigChecker.Core;

internal sealed record SourceSettings(string[] AuthorizedChannels, string[] Subscriptions, string[] BlockedNetworks,
    int Parallelism = 24, int IntervalMinutes = 60, bool UseRepositoryChannels = false);

internal sealed partial class CloudSources(CloudNetwork network)
{
    private const int DefaultSourceBytes = 512 * 1024;
    private const int SubscriptionBytes = 4 * 1024 * 1024;
    private const int TelegramProfiles = 40;

    internal sealed record Collection(int CompletedSources, int Sources, int Unique, Candidate[] Candidates);

    public async Task<Collection> CollectAsync(string[] channels, SourceSettings settings, CancellationToken token, HttpClient? telegramClient = null,
        Action<int, int, int, int>? onProgress = null)
    {
        var authorized = settings.AuthorizedChannels.Select(ChannelCollector.NormalizeChannel)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var telegram = channels.Select(ChannelCollector.NormalizeChannel).Concat(authorized).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(channel => (Url: new Uri($"https://t.me/s/{channel}"), Authorized: settings.UseRepositoryChannels || authorized.Contains(channel)));
        var subscriptions = settings.Subscriptions.Distinct(StringComparer.Ordinal).Select(url => (Url: new Uri(url), Authorized: true));
        var sources = telegram.Concat(subscriptions).ToArray();
        if (sources.Any(source => !ValidEndpoint(source.Url))) throw new InvalidOperationException("invalid_source_url");
        var all = new ConcurrentDictionary<string, Candidate>(StringComparer.Ordinal);
        var eligible = new ConcurrentDictionary<string, Candidate>(StringComparer.Ordinal);
        var complete = 0;
        var completedAuthorized = 0;
        var progressGate = new object();
        var finishedCount = 0;
        var respondingCount = 0;
        onProgress?.Invoke(0, sources.Length, 0, 0);
        using var client = new HttpClient(network.DirectHandler()) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DicodeConfigChecker/3.0");
        await Parallel.ForEachAsync(sources, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token },
            async (source, ct) =>
            {
                var responded = false;
                try
                {
                    var isTelegram = source.Url.Host == "t.me";
                    var body = await FetchAsync(isTelegram ? telegramClient ?? client : client, source.Url, ct,
                        isTelegram ? DefaultSourceBytes : SubscriptionBytes);
                    if (body is null) return;
                    var text = WebUtility.HtmlDecode(body).Replace("\\u0026", "&");
                    if (isTelegram && !text.Contains("tgme_widget_message", StringComparison.OrdinalIgnoreCase))
                        return;
                    if (!isTelegram && !Links().IsMatch(text))
                    {
                        try { text = DecodeSubscription(text); }
                        catch (FormatException) { return; }
                    }

                    foreach (var item in ParseProfiles(text, source.Url.Host, isTelegram))
                    {
                        var key = Fingerprint(item);
                        all.TryAdd(key, item);
                        if (source.Authorized) eligible.TryAdd(key, item);
                    }
                    responded = true;
                    Interlocked.Increment(ref complete);
                    if (source.Authorized) Interlocked.Increment(ref completedAuthorized);
                }
                finally
                {
                    if (onProgress is not null && !ct.IsCancellationRequested)
                    {
                        lock (progressGate)
                        {
                            finishedCount++;
                            if (responded) respondingCount++;
                            onProgress(finishedCount, sources.Length, respondingCount, finishedCount - respondingCount);
                        }
                    }
                }
            });
        var authorizedSources = sources.Count(source => source.Authorized);
        if (authorizedSources == 0) throw new InvalidOperationException("no_authorized_sources");
        if (completedAuthorized == 0 || (eligible.IsEmpty && completedAuthorized < authorizedSources))
            throw new InvalidOperationException("authorized_source_unavailable");
        return new(complete, sources.Length, all.Count, eligible.Values.ToArray());
    }

    internal static IEnumerable<Candidate> ParseProfiles(string text, string source, bool isTelegram)
    {
        var count = 0;
        foreach (Match match in Links().Matches(text))
        {
            var profile = Parse(match.Value, source);
            if (profile is null) continue;
            yield return profile;
            if (isTelegram && ++count == TelegramProfiles) yield break;
        }
    }

    internal static async Task<string?> FetchAsync(HttpClient client, Uri uri, CancellationToken token,
        int maximumBytes = DefaultSourceBytes)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                    if (response.Content.Headers.ContentLength > maximumBytes) return null;
                    var buffer = new byte[maximumBytes + 1];
                    var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
                    return length < buffer.Length ? Encoding.UTF8.GetString(buffer, 0, length) : null;
                }
                if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500) return null;
                if (attempt == 0 && response.Headers.RetryAfter?.Delta > TimeSpan.FromSeconds(15)) return null;
                if (attempt == 0) await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (attempt == 0) await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
        }
        return null;
    }

    public static bool ValidEndpoint(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https"
        && uri.UserInfo.Length == 0 && uri.Port == 443;

    public static Candidate? Parse(string raw, string source)
    {
        if (raw.Length is < 8 or > 8192 || raw.Any(char.IsControl)) return null;
        var candidate = ProfileParser.Parse(raw, source);
        if (candidate?.Outbound is null) return null;
        // The shared parser does not represent SIP003 plugins, alternate ports, or Hysteria obfuscation.
        if (raw.Split('#')[0].Contains("plugin=", StringComparison.OrdinalIgnoreCase)
            || raw.Split('#')[0].Contains("mport=", StringComparison.OrdinalIgnoreCase)
            || raw.Split('#')[0].Contains("obfs=", StringComparison.OrdinalIgnoreCase)) return null;
        return candidate;
    }

    public static string Fingerprint(Candidate item)
    {
        // Preserve connection query fields the shared parser may not represent.
        return item.Protocol == "vmess"
            ? item.Outbound!.ToJsonString()
            : item.Raw.Split('#')[0];
    }

    internal static string DecodeSubscription(string body)
    {
        var text = new string(body.Where(character => !char.IsWhiteSpace(character)).ToArray())
            .Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')));
    }

    [GeneratedRegex(@"(?:vmess|vless|trojan|ss|hysteria2|hy2|tuic)://[^\s<>""'`]+", RegexOptions.IgnoreCase)]
    internal static partial Regex Links();
}
