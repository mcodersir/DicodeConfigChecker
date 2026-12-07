using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dicode.ConfigChecker.Core;

internal sealed record SelectedProfile(string Name, string Protocol, string? Country, int MedianMs,
    int AverageMs, int SpreadMs, int Successes, int Attempts, int FinalMedianMs, int FinalSuccesses, double? DownloadMbps);
internal sealed record HistoryPoint(DateTimeOffset CheckedAt, int Selected, double? AverageMs, double SuccessRate);
internal sealed record CloudStats(DateTimeOffset CheckedAt, DateTimeOffset CollectedAt, DateTimeOffset NextCheckAt,
    string Runner, int Collected, int Sources, int CompletedSources, int Tested, int Healthy, int Failed,
    int BelowThreshold, int Selected, int? MinimumMs, int? MaximumMs, double? AverageMs,
    double SuccessRate, string Xray, string SingBox, int IntervalMinutes, int Eligible, int Unresolvable);
internal sealed record Publication(CloudStats Stats, SelectedProfile[] Report, HistoryPoint[] History,
    string Subscription, string SubscriptionBase64);
internal sealed record RunHealth(DateTimeOffset UpdatedAt, string? Error);
internal sealed record CheckpointEntry(int MedianMs, int AverageMs, int SpreadMs, int Successes,
    string ExitIp, double? DownloadMbps, DateTimeOffset TestedAt);
internal sealed record CheckpointState(DateTimeOffset UpdatedAt,
    Dictionary<string, CheckpointEntry> Healthy, Dictionary<string, DateTimeOffset> Failed);
internal sealed record CollectionCache(DateTimeOffset UpdatedAt, int Sources, int CompletedSources,
    int Unique, string[] Raw);

internal static class CloudRun
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string SnapshotFile = "publication.json";
    public const string CheckpointFile = "checkpoint.json";
    public const string CollectionCacheFile = "collection-cache-public-v3.json";
    public const string HealthFile = "run-health.json";
    internal const int MaximumDelayMs = 500;
    internal static readonly TimeSpan OutcomeTtl = TimeSpan.FromHours(48);

    public static async Task RunAsync(string data, string settingsFile, string channelsFile, CancellationToken token, bool rebuild = false)
    {
        if (Environment.GetEnvironmentVariable("DICODE_ISOLATED_WORKER") != "1")
            throw new InvalidOperationException("isolated_worker_required");
        var settings = JsonSerializer.Deserialize<SourceSettings>(await File.ReadAllTextAsync(settingsFile, token), Json)
            ?? throw new InvalidOperationException("settings_missing");
        if (settings.IntervalMinutes is < 15 or > 1440 || settings.Parallelism is < 1 or > 24)
            throw new InvalidOperationException("settings_out_of_range");
        var started = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(data);
        using var runLock = new FileStream(Path.Combine(data, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var journal = new RunJournal(data, rebuild);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(55));
        var active = budget.Token;
        var checkpointPath = Path.Combine(data, CheckpointFile);
        var checkpoint = await LoadCheckpointAsync(checkpointPath, active);
        var progressSaved = false;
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
            var geoFile = await GeoIpUpdater.EnsureAsync(network, data, active)
                ?? Environment.GetEnvironmentVariable("DICODE_GEOIP_CSV")
                ?? Path.Combine(AppContext.BaseDirectory, "country.csv");
            var collectionCachePath = Path.Combine(data, CollectionCacheFile);
            var cache = await LoadCollectionCacheAsync(collectionCachePath, active);
            var collectionTtl = double.TryParse(Environment.GetEnvironmentVariable("DICODE_COLLECTION_TTL_HOURS"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out var collectionTtlHours) ? TimeSpan.FromHours(collectionTtlHours) : TimeSpan.FromHours(12);
            var useCache = !rebuild && cache is not null
                && DateTimeOffset.UtcNow - cache.UpdatedAt < collectionTtl
                && cache.Raw.Length > 0;
            CloudSources.Collection collection;
            DateTimeOffset collectedAt;
            if (useCache)
            {
                journal.Update(RunPhase.ReusingCollection);
                var cached = cache!.Raw.Select(raw => CloudSources.Parse(raw, "cache")).OfType<Candidate>().ToArray();
                collection = new(cache.CompletedSources, cache.Sources, cache.Unique, cached);
                collectedAt = cache.UpdatedAt;
                Console.WriteLine($"Cached collection reused ({cached.Length} candidates from {cache.UpdatedAt:u}).");
            }
            else
            {
                journal.Update(RunPhase.Collecting);
                collection = await CollectionTunnel.CollectAsync(network, runtimes,
                    await File.ReadAllLinesAsync(channelsFile, active), settings, active,
                    (done, total, success, failed) => journal.Update(RunPhase.Collecting, done, total, success, failed));
                collectedAt = DateTimeOffset.UtcNow;
                await WriteAtomicAsync(collectionCachePath, new CollectionCache(collectedAt, collection.Sources,
                    collection.CompletedSources, collection.Unique, collection.Candidates.Select(item => item.Raw).ToArray()));
                if (rebuild)
                {
                    checkpoint = new(collectedAt, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                    await WriteAtomicAsync(checkpointPath, checkpoint);
                }
            }
            var previouslySelected = (previous?.Subscription ?? "").Split('\n').Select(raw => CloudSources.Parse(raw, "prior"))
                .OfType<Candidate>().Select(CloudSources.Fingerprint).ToHashSet(StringComparer.Ordinal);
            var candidates = collection.Candidates
                .OrderByDescending(item => previouslySelected.Contains(CloudSources.Fingerprint(item)))
                .ThenBy(item => OrderKey(item, started), StringComparer.Ordinal).ToArray();
            var fingerprints = candidates.ToDictionary(item => item, CloudSources.Fingerprint);
            var outcomes = new Dictionary<Candidate, Observation?>();
            foreach (var (item, fingerprint) in fingerprints)
            {
                if (checkpoint.Healthy.TryGetValue(fingerprint, out var entry)) outcomes[item] = Reconstruct(entry);
                else if (checkpoint.Failed.ContainsKey(fingerprint)) outcomes[item] = null;
            }
            var untested = candidates.Where(item => !outcomes.ContainsKey(item)).ToArray();
            journal.Update(RunPhase.Resolving, total: untested.Length);
            var pinned = new Candidate?[untested.Length];
            var resolved = 0;
            await Parallel.ForEachAsync(untested.Select((item, index) => (item, index)),
                new ParallelOptions { CancellationToken = active, MaxDegreeOfParallelism = 12 },
                async (entry, ct) =>
                {
                    pinned[entry.index] = await network.PinAsync(entry.item, ct);
                    journal.Update(RunPhase.Resolving, Interlocked.Increment(ref resolved), untested.Length);
                });
            var pinnedOriginals = new Dictionary<Candidate, Candidate>();
            for (var index = 0; index < untested.Length; index++)
                if (pinned[index] is not null) pinnedOriginals[pinned[index]!] = untested[index];
            var queue = pinnedOriginals.Keys.ToArray();
            var skipped = untested.Length - queue.Length;
            var healthySoFar = outcomes.Count(pair => pair.Value is not null);
            var failedSoFar = outcomes.Count - healthySoFar;
            journal.Update(RunPhase.Testing, outcomes.Count, candidates.Length, healthySoFar, failedSoFar, skipped);
            Console.WriteLine($"Cycle started. Collected {collection.Unique}, eligible {candidates.Length}, " +
                $"checkpointed {outcomes.Count}, queued {queue.Length}.");
            var tested = await engine.RunAsync(queue, baseline, active, onPageCompleted: page =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var (candidate, observation) in page)
                {
                    var original = pinnedOriginals[candidate];
                    var fingerprint = fingerprints[original];
                    if (observation is null) checkpoint.Failed[fingerprint] = now;
                    else checkpoint.Healthy[fingerprint] = new(observation.MedianMs, observation.AverageMs,
                        observation.SpreadMs, observation.Successes, observation.ExitIp.ToString(),
                        observation.DownloadMbps, now);
                    outcomes[original] = observation;
                }
                checkpoint = checkpoint with { UpdatedAt = now };
                WriteCheckpointSync(checkpointPath, checkpoint);
                progressSaved = true;
                healthySoFar = outcomes.Count(pair => pair.Value is not null);
                failedSoFar = outcomes.Count - healthySoFar;
                journal.Update(RunPhase.Testing, outcomes.Count, candidates.Length, healthySoFar, failedSoFar, skipped);
                Console.WriteLine($"Checked {outcomes.Count}/{candidates.Length}.");
            });
            foreach (var (candidate, observation) in tested) outcomes[pinnedOriginals[candidate]] = observation;
            var belowThreshold = outcomes.Count(pair => pair.Value is { MedianMs: < MaximumDelayMs });
            var finalists = outcomes.Where(pair => pair.Value is { MedianMs: < MaximumDelayMs })
                .Select(pair => pair.Key).ToArray();
            journal.Update(RunPhase.Retesting, 0, finalists.Length);
            var finalPins = new Candidate?[finalists.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, finalists.Length),
                new ParallelOptions { CancellationToken = active, MaxDegreeOfParallelism = 12 },
                async (index, ct) => finalPins[index] = await network.PinAsync(finalists[index], ct));
            var finalOriginals = new Dictionary<Candidate, Candidate>();
            for (var index = 0; index < finalPins.Length; index++)
                if (finalPins[index] is { } candidate) finalOriginals[candidate] = finalists[index];
            int finalDone = 0, finalHealthy = 0;
            var finalSkipped = finalists.Length - finalOriginals.Count;
            journal.Update(RunPhase.Retesting, 0, finalists.Length, 0, 0, finalSkipped);
            var verified = await engine.RunAsync(finalOriginals.Keys.ToArray(), baseline, active, validateDownload: true,
                onPageCompleted: page =>
                {
                    finalDone = page.Count;
                    finalHealthy = page.Count(pair => pair.Value is { MedianMs: < MaximumDelayMs });
                    journal.Update(RunPhase.Retesting, finalDone, finalists.Length, finalHealthy, finalDone - finalHealthy, finalSkipped);
                });
            journal.Update(RunPhase.Saving);
            var selected = verified
                .Where(pair => pair.Value is { MedianMs: < MaximumDelayMs })
                .Select(pair => (Candidate: finalOriginals[pair.Key], Score: outcomes[finalOriginals[pair.Key]]!, Final: pair.Value!))
                .OrderByDescending(row => row.Final.DownloadMbps)
                .ThenBy(row => row.Final.MedianMs)
                .ThenByDescending(row => row.Final.Successes)
                .DistinctBy(row => (row.Candidate.Protocol, row.Candidate.Host.ToLowerInvariant(), row.Candidate.Port))
                .Take(20).ToArray();

            var database = new CountryDatabase(geoFile);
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
                    score.Successes, Observation.Attempts, final.MedianMs, final.Successes, final.DownloadMbps));
            }
            var sub = lines.Count == 0 ? "" : string.Join('\n', lines) + "\n";
            var checkedAt = DateTimeOffset.UtcNow;
            var healthy = outcomes.Count(pair => pair.Value is not null);
            var stats = new CloudStats(checkedAt, collectedAt, checkedAt.AddMinutes(settings.IntervalMinutes),
                Environment.GetEnvironmentVariable("DICODE_RUNNER_LABEL") ?? "Paasta Cloud", collection.Unique,
                collection.Sources, collection.CompletedSources, outcomes.Count, healthy, outcomes.Count - healthy,
                belowThreshold, rows.Count, rows.Count == 0 ? null : rows.Min(row => row.MedianMs),
                rows.Count == 0 ? null : rows.Max(row => row.MedianMs),
                rows.Count == 0 ? null : Math.Round(rows.Average(row => row.MedianMs), 1),
                outcomes.Count == 0 ? 0 : (double)healthy / outcomes.Count, xray, singBox, settings.IntervalMinutes, candidates.Length, candidates.Length - outcomes.Count);
            var history = (previous?.History ?? []).Append(new(checkedAt, stats.Selected, stats.AverageMs, stats.SuccessRate))
                .TakeLast(96).ToArray();
            var snapshot = new Publication(stats, rows.ToArray(), history, sub, Convert.ToBase64String(Encoding.UTF8.GetBytes(sub)));
            active.ThrowIfCancellationRequested();
            await WriteAtomicAsync(snapshotPath, snapshot);
            File.Delete(checkpointPath);
            await WriteAtomicAsync(Path.Combine(data, HealthFile), new RunHealth(checkedAt, null));
            journal.Update(rows.Count == 0 ? RunPhase.Empty : RunPhase.Finished, done: rows.Count);
            Console.WriteLine($"Cycle complete. Collected {stats.Collected}, tested {stats.Tested}, selected {stats.Selected}.");
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            await WriteAtomicAsync(Path.Combine(data, HealthFile),
                new RunHealth(DateTimeOffset.UtcNow, progressSaved ? null : "cycle_timeout"));
            journal.Update(progressSaved ? RunPhase.Deferred : RunPhase.TimedOut);
            Console.WriteLine(progressSaved
                ? "Cycle budget reached; progress checkpointed for the next run."
                : "Cycle budget reached before any progress was saved.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            journal.Update(RunPhase.Cancelled);
            throw;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            var error = ex is OperationCanceledException ? "cycle_timeout" : ex is InvalidOperationException &&
                ex.Message.All(character => char.IsAsciiLetterLower(character) || character == '_') ? ex.Message : "cycle_failed";
            if (Environment.GetEnvironmentVariable("DICODE_DEBUG_ERROR") == "1")
            {
                Console.Error.WriteLine(ex.ToString());
                await File.WriteAllTextAsync(Path.Combine(data, "debug-error.log"), ex.ToString());
            }
            journal.Update(RunPhase.Failed);
            await WriteAtomicAsync(Path.Combine(data, HealthFile), new RunHealth(DateTimeOffset.UtcNow, error));
            throw new InvalidOperationException(error);
        }
    }

    private static async Task<CollectionCache?> LoadCollectionCacheAsync(string file, CancellationToken token)
    {
        try
        {
            return JsonSerializer.Deserialize<CollectionCache>(await File.ReadAllTextAsync(file, token), Json);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or IOException) { return null; }
    }

    private static async Task<CheckpointState> LoadCheckpointAsync(string file, CancellationToken token)
    {
        var cutoff = DateTimeOffset.UtcNow - OutcomeTtl;
        try
        {
            var state = JsonSerializer.Deserialize<CheckpointState>(await File.ReadAllTextAsync(file, token), Json);
            if (state is not null)
            {
                return state with
                {
                    Healthy = state.Healthy.Where(pair => pair.Value.TestedAt >= cutoff)
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                    Failed = state.Failed.Where(pair => pair.Value >= cutoff)
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                };
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or IOException) { }
        return new(DateTimeOffset.UtcNow, new Dictionary<string, CheckpointEntry>(StringComparer.Ordinal),
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal));
    }

    private static Observation Reconstruct(CheckpointEntry entry) =>
        new(entry.MedianMs, entry.AverageMs, entry.SpreadMs, entry.Successes, IPAddress.Parse(entry.ExitIp), entry.DownloadMbps);

    private static void WriteCheckpointSync(string file, CheckpointState state)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static string OrderKey(Candidate item, DateTimeOffset started) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{started:yyyyMMddHH}|{CloudSources.Fingerprint(item)}")));

    internal static async Task WriteAtomicAsync<T>(string file, T value)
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
