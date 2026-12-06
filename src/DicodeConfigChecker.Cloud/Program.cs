using System.Diagnostics;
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
// Do not write request paths to application logs. The manual trigger uses a private URL.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var app = builder.Build();
var expectedHost = Environment.GetEnvironmentVariable("DICODE_PUBLIC_HOST");
var publishKey = Environment.GetEnvironmentVariable("DICODE_READ_KEY");
var statusHash = ReadTriggerHash(Environment.GetEnvironmentVariable("DICODE_STATUS_SHA256"));
var triggerHash = ReadTriggerHash(Environment.GetEnvironmentVariable("DICODE_TRIGGER_SHA256"));
var triggerLock = new object();
Process? manualWorker = null;
app.Use(async (context, next) =>
{
    if (expectedHost is not null && !string.Equals(context.Request.Host.Host, expectedHost, StringComparison.OrdinalIgnoreCase)
        && context.Request.Path != "/healthz")
    {
        context.Response.StatusCode = 404;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    await next();
});
app.MapGet("/healthz", () => Results.Text("ok"));
app.MapGet("/healch", () => Results.Text(StatusPage.FormHtml(), "text/html"));
app.MapGet("/healch/{code}", (string code) => Results.Text(
    StatusAuthorized(code, statusHash) ? StatusPage.DashboardHtml(code) : StatusPage.FormHtml(), "text/html"));
app.MapGet("/healch/data/{code}", async (string code, CancellationToken token) => StatusAuthorized(code, statusHash)
    ? Results.Json(await StatusPage.BuildDataAsync(data, token), CloudRun.Json) : Results.NotFound());
app.MapGet("/ping/{secret}", (string secret) =>
{
    if (triggerHash is null || secret.Length is < 16 or > 128 || !CryptographicOperations.FixedTimeEquals(
            triggerHash, SHA256.HashData(Encoding.UTF8.GetBytes(secret))))
        return Results.NotFound();

    lock (triggerLock)
    {
        if (manualWorker is { HasExited: false } || IsWorkerRunning(data)) return Results.Text("OK");
        manualWorker?.Dispose();
        manualWorker = null;
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add(typeof(CloudRun).Assembly.Location);
        start.ArgumentList.Add("check");
        start.Environment.Remove("DICODE_READ_KEY");
        start.Environment.Remove("DICODE_TRIGGER_SHA256");
        start.Environment["DICODE_ISOLATED_WORKER"] = "1";
        start.Environment["DICODE_RUNNER_LABEL"] = "Tehran";
        try
        {
            manualWorker = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Results.StatusCode(503);
        }
        return manualWorker is null ? Results.StatusCode(503) : Results.Text("OK");
    }
});
app.MapGet("/api/publication", async (HttpContext context, CancellationToken token) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    if (string.IsNullOrEmpty(publishKey) || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes("Bearer " + publishKey), Encoding.UTF8.GetBytes(authorization)))
        return Results.NotFound();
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

static byte[]? ReadTriggerHash(string? value)
{
    if (value is not { Length: 64 }) return null;
    try { return Convert.FromHexString(value); }
    catch (FormatException) { return null; }
}

static bool StatusAuthorized(string code, byte[]? expected)
{
    if (expected is null || code.Length is < 4 or > 128) return false;
    return CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(code)));
}

static bool IsWorkerRunning(string data)
{
    Directory.CreateDirectory(data);
    try
    {
        using var runLock = new FileStream(Path.Combine(data, ".lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        return false;
    }
    catch (IOException) { return true; }
}
