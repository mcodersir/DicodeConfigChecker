using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dicode.ConfigChecker.Core;

internal sealed record SelectedProfile(string Name, string Protocol, string? Country, int MedianMs,
    int AverageMs, int SpreadMs, int Successes, int Attempts, int FinalMedianMs, int FinalSuccesses);
internal sealed record HistoryPoint(DateTimeOffset CheckedAt, int Selected, double? AverageMs, double SuccessRate);
internal sealed record CloudStats(DateTimeOffset CheckedAt, DateTimeOffset CollectedAt, DateTimeOffset NextCheckAt,
    string Runner, int Collected, int Sources, int CompletedSources, int Tested, int Healthy, int Failed,
    int BelowThreshold, int Selected, int? MinimumMs, int? MaximumMs, double? AverageMs,
    double SuccessRate, string Xray, string SingBox, int IntervalMinutes);
internal sealed record Publication(CloudStats Stats, SelectedProfile[] Report, HistoryPoint[] History,
    string Subscription, string SubscriptionBase64);
internal sealed record RunHealth(DateTimeOffset UpdatedAt, string? Error);

internal static class CloudRun
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string SnapshotFile = "publication.json";
    public const string HealthFile = "run-health.json";

    public static async Task RunAsync(string data, string settingsFile, string channelsFile, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("DICODE_ISOLATED_WORKER") != "1")
            throw new InvalidOperationException("isolated_worker_required");
        var settings = JsonSerializer.Deserialize<SourceSettings>(await File.ReadAllTextAsync(settingsFile, token), Json)
            ?? throw new InvalidOperationException("settings_missing");
        if (settings.IntervalMinutes is < 15 or > 1440 || settings.Parallelism is < 1 or > 24
            || settings.CandidateLimit is < 1 or > 400)
            throw new InvalidOperationException("settings_out_of_range");

        var started = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(data);
        using var runLock = new FileStream(Path.Combine(data, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(12));
        var active = budget.Token;
        try
        {
            var runtimes = new RuntimeLocator();
            var xray = await runtimes.VersionAsync(RuntimeKind.Xray, active);
            var singBox = await runtimes.VersionAsync(RuntimeKind.SingBox, active);
            if (xray is "not-installed" or "unknown" || singBox is "not-installed" or "unknown")
                throw new InvalidOperationException("core_missing");
            var snapshotPath = Path.Combine(data, SnapshotFile);
            Publication? previous = null;
            if (File.Exists(snapshotPath))
                previous = JsonSerializer.Deserialize<Publication>(await File.ReadAllTextAsync(snapshotPath, active), Json);

            var network = new CloudNetwork(settings.BlockedNetworks);
            var engine = new CloudBatch(runtimes, network, new Uri("https://api64.ipify.org?format=json"), settings.Parallelism);
            var baseline = await engine.BaselineAsync(active);
            var collection = await CollectionTunnel.CollectAsync(network, runtimes, await File.ReadAllLinesAsync(channelsFile, active), settings, active);
            var collectedAt = DateTimeOffset.UtcNow;
            var previouslySelected = (previous?.Subscription ?? "").Split('\n').Select(raw => CloudSources.Parse(raw, "prior"))
                .OfType<Candidate>().Select(CloudSources.Fingerprint).ToHashSet(StringComparer.Ordinal);
            var candidates = collection.Candidates
                .OrderByDescending(item => previouslySelected.Contains(CloudSources.Fingerprint(item)))
                .ThenBy(item => OrderKey(item, started), StringComparer.Ordinal).Take(settings.CandidateLimit);
            var pinned = new Candidate?[settings.CandidateLimit];
            await Parallel.ForEachAsync(candidates.Select((item, index) => (item, index)),
                new ParallelOptions { CancellationToken = active, MaxDegreeOfParallelism = 12 },
                async (entry, ct) => pinned[entry.index] = await network.PinAsync(entry.item, ct));

            var outcomes = await engine.RunAsync(pinned.OfType<Candidate>().ToArray(), baseline, active);
            var belowThreshold = outcomes.Count(pair => pair.Value is { MedianMs: < 400 });
            var ranked = outcomes.Where(pair => pair.Value is { MedianMs: < 400 })
                .OrderByDescending(pair => pair.Value!.Successes)
                .ThenBy(pair => pair.Value!.SpreadMs)
                .ThenBy(pair => pair.Value!.MedianMs)
                .ThenBy(pair => pair.Key.Host, StringComparer.OrdinalIgnoreCase);
            var finalists = ranked.Select(pair => pair.Key).DistinctBy(item => (item.Protocol, item.Host.ToLowerInvariant(), item.Port))
                .Take(40).ToArray();

            var best = new List<(Candidate Candidate, Observation Score, Observation Final)>();
            foreach (var group in finalists.Chunk(20))
            {
                var final = await engine.RunAsync(group, baseline, active);
                foreach (var (candidate, verification) in final)
                {
                    if (verification is not { MedianMs: < 400 } || !verification.ExitIp.Equals(outcomes[candidate]!.ExitIp)) continue;
                    best.Add((candidate, outcomes[candidate]!, verification));
                }
                if (best.Count >= 20) break;
            }

            var database = new CountryDatabase(Environment.GetEnvironmentVariable("DICODE_GEOIP_CSV")
                ?? Path.Combine(AppContext.BaseDirectory, "country.csv"));
            var selected = best.Take(20).OrderBy(row => row.Final.MedianMs).ThenBy(row => row.Score.MedianMs).ToArray();
            var rows = new List<SelectedProfile>();
            var lines = new List<string>();
            foreach (var (candidate, score, final) in selected)
            {
                var country = database.Find(final.ExitIp);
                var name = $"{CountryDatabase.Flag(country)} t.me/dicodeir - {lines.Count + 1}";
                var renamed = ConfigRenamer.Rename(candidate.Raw, name);
                var original = CloudSources.Parse(candidate.Raw, "validation");
                var parsed = CloudSources.Parse(renamed, "validation");
                if (parsed is null || original is null || CloudSources.Fingerprint(parsed) != CloudSources.Fingerprint(original))
                    throw new InvalidOperationException("rename_validation_failed");
                lines.Add(renamed);
                rows.Add(new(name, candidate.Protocol, country, final.MedianMs, final.AverageMs, final.SpreadMs,
                    score.Successes, Observation.Attempts, final.MedianMs, final.Successes));
            }
            var sub = lines.Count == 0 ? "" : string.Join('\n', lines) + "\n";
            var checkedAt = DateTimeOffset.UtcNow;
            var healthy = outcomes.Count(pair => pair.Value is not null);
            var stats = new CloudStats(checkedAt, collectedAt, started.AddMinutes(settings.IntervalMinutes),
                Environment.GetEnvironmentVariable("DICODE_RUNNER_LABEL") ?? "Paasta Cloud", collection.Unique,
                collection.Sources, collection.CompletedSources, outcomes.Count, healthy, outcomes.Count - healthy,
                belowThreshold, rows.Count, rows.Count == 0 ? null : rows.Min(row => row.MedianMs),
                rows.Count == 0 ? null : rows.Max(row => row.MedianMs),
                rows.Count == 0 ? null : Math.Round(rows.Average(row => row.MedianMs), 1),
                outcomes.Count == 0 ? 0 : (double)healthy / outcomes.Count, xray, singBox, settings.IntervalMinutes);
            var history = (previous?.History ?? []).Append(new(checkedAt, stats.Selected, stats.AverageMs, stats.SuccessRate))
                .TakeLast(96).ToArray();
            var snapshot = new Publication(stats, rows.ToArray(), history, sub, Convert.ToBase64String(Encoding.UTF8.GetBytes(sub)));
            await WriteAtomicAsync(snapshotPath, snapshot);
            await WriteAtomicAsync(Path.Combine(data, HealthFile), new RunHealth(checkedAt, null));
            Console.WriteLine($"Cycle complete. Collected {stats.Collected}, tested {stats.Tested}, selected {stats.Selected}.");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            var error = ex is OperationCanceledException ? "cycle_timeout" : ex is InvalidOperationException &&
                ex.Message.All(character => char.IsAsciiLetterLower(character) || character == '_') ? ex.Message : "cycle_failed";
            await WriteAtomicAsync(Path.Combine(data, HealthFile), new RunHealth(DateTimeOffset.UtcNow, error));
            throw new InvalidOperationException(error);
        }
    }

    private static string OrderKey(Candidate item, DateTimeOffset started) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{started:yyyyMMddHH}|{CloudSources.Fingerprint(item)}")));

    private static async Task WriteAtomicAsync<T>(string file, T value)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
