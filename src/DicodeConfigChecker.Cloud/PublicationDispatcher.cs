using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

internal sealed class PublicationDispatcher(string data, string key, ILogger<PublicationDispatcher> logger) : BackgroundService
{
    private static readonly Uri Workflow = new(
        "https://api.github.com/repos/mcodersir/DicodeConfigChecker/actions/workflows/p-publish.yml/dispatches");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        var receiptFile = Path.Combine(data, "publication-dispatch.json");
        var dispatched = await ReadAsync<DateTimeOffset?>(receiptFile, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(15);
            try
            {
                var snapshot = await ReadAsync<Publication>(Path.Combine(data, CloudRun.SnapshotFile), stoppingToken);
                var health = await ReadAsync<RunHealth>(Path.Combine(data, CloudRun.HealthFile), stoppingToken);
                if (Pending(snapshot, health, dispatched, DateTimeOffset.UtcNow))
                {
                    if (await DispatchAsync(client, key, stoppingToken))
                    {
                        dispatched = snapshot!.Stats.CheckedAt;
                        await CloudRun.WriteAtomicAsync(receiptFile, dispatched);
                        logger.LogInformation("Requested GitHub publication for cycle {CheckedAt}.", dispatched);
                    }
                    else
                    {
                        logger.LogWarning("GitHub did not accept the publication request. Retrying in one minute.");
                        delay = TimeSpan.FromMinutes(1);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested &&
                ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                logger.LogWarning("Publication dispatch is temporarily unavailable. Retrying in one minute.");
                delay = TimeSpan.FromMinutes(1);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }

    internal static bool Pending(Publication? snapshot, RunHealth? health, DateTimeOffset? dispatched, DateTimeOffset now) =>
        snapshot is { Stats.Selected: > 0 } && !string.IsNullOrWhiteSpace(snapshot.Subscription)
        && health is { Error: null } && health.UpdatedAt >= snapshot.Stats.CheckedAt
        && (dispatched is null || snapshot.Stats.CheckedAt > dispatched)
        && snapshot.Stats.NextCheckAt.AddMinutes(15) >= now;

    internal static async Task<bool> DispatchAsync(HttpClient client, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Workflow)
        {
            Content = JsonContent.Create(new { @ref = "main" })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.UserAgent.ParseAdd("DicodeConfigChecker");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK;
    }

    private static async Task<T?> ReadAsync<T>(string file, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            return await JsonSerializer.DeserializeAsync<T>(stream, CloudRun.Json, token);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (JsonException) { return default; }
    }
}
