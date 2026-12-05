using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var data = Environment.GetEnvironmentVariable("DICODE_DATA_DIR") ?? "/data";
if (args.FirstOrDefault() == "check")
{
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    try
    {
        await CloudRun.RunAsync(data, Environment.GetEnvironmentVariable("DICODE_SETTINGS")
            ?? Path.Combine(AppContext.BaseDirectory, "sources.json"), Path.Combine(AppContext.BaseDirectory, "channels.txt"), cancellation.Token);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex is InvalidOperationException && ex.Message.All(x => char.IsAsciiLetterLower(x) || x == '_')
            ? ex.Message : "check_failed");
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
var app = builder.Build();
var expectedHost = Environment.GetEnvironmentVariable("DICODE_PUBLIC_HOST");
var publishKey = Environment.GetEnvironmentVariable("DICODE_READ_KEY");
app.Use(async (context, next) =>
{
    if (expectedHost is not null && !string.Equals(context.Request.Host.Host, expectedHost, StringComparison.OrdinalIgnoreCase)
        && context.Request.Path != "/healthz")
    {
        context.Response.StatusCode = 404;
        return;
    }
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self'; script-src 'self'; object-src 'none'; frame-ancestors 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/healthz", () => Results.Text("ok"));
app.MapGet("/api/status", async (CancellationToken token) =>
{
    var snapshot = await ReadAsync<Publication>(CloudRun.SnapshotFile, token);
    var health = await ReadAsync<RunHealth>(CloudRun.HealthFile, token);
    return Results.Json(new
    {
        stale = IsStale(snapshot, health),
        stats = snapshot?.Stats,
        report = snapshot?.Report ?? [],
        history = snapshot?.History ?? [],
        error = health?.Error
    });
});
app.MapGet("/api/publication", async (HttpContext context, CancellationToken token) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    if (string.IsNullOrEmpty(publishKey) || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes("Bearer " + publishKey), Encoding.UTF8.GetBytes(authorization)))
        return Results.Unauthorized();
    context.Response.Headers.CacheControl = "no-store";
    var snapshot = await ReadAsync<Publication>(CloudRun.SnapshotFile, token);
    var health = await ReadAsync<RunHealth>(CloudRun.HealthFile, token);
    return IsStale(snapshot, health) ? Results.StatusCode(503) : Results.Json(snapshot);
});
await app.RunAsync();
return 0;

async Task<T?> ReadAsync<T>(string name, CancellationToken token)
{
    try
    {
        await using var stream = new FileStream(Path.Combine(data, name), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<T>(stream, CloudRun.Json, token);
    }
    catch (FileNotFoundException) { return default; }
    catch (DirectoryNotFoundException) { return default; }
}

static bool IsStale(Publication? snapshot, RunHealth? health) => snapshot is null
    || snapshot.Stats.NextCheckAt.AddMinutes(15) < DateTimeOffset.UtcNow
    || health?.Error is not null && health.UpdatedAt >= snapshot.Stats.CheckedAt;
