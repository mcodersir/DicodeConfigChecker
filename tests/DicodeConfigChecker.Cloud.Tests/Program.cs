using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dicode.ConfigChecker.Core;

var network = new CloudNetwork(["8.8.8.0/24"]);
foreach (var address in new[] { "0.0.0.0", "127.0.0.1", "169.254.169.254", "10.0.0.1", "::1", "fd00::1", "::ffff:192.168.1.1", "8.8.8.8" })
    Assert(!network.IsPublic(IPAddress.Parse(address)), $"Reserved address {address}");
Assert(network.IsPublic(IPAddress.Parse("1.1.1.1")), "public IPv4");
Assert(network.IsPublic(IPAddress.Parse("2606:4700:4700::1111")), "public IPv6");
Assert(!CloudSources.ValidEndpoint(new Uri("http://example.org")), "reject HTTP source");
Assert(!CloudSources.ValidEndpoint(new Uri("https://secret@example.org")), "reject embedded credentials");

var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-128-gcm:sample")).TrimEnd('=');
var raw = $"ss://{credential}@1.1.1.1:443/#old";
var child = CloudSources.Parse(raw, "fixture");
Assert(child is not null, "SIP002 parse");
Assert(CloudSources.Parse(raw.Replace("/#old", "/?plugin=example#old"), "fixture") is null, "reject unsupported plugin");
var renamed = CloudSources.Parse(ConfigRenamer.Rename(raw, "🌐 t.me/dicodeir - 1"), "fixture");
Assert(renamed is not null && child is not null && CloudSources.Fingerprint(renamed) == CloudSources.Fingerprint(child),
    "preserve connection parameters");
var largeSubscription = string.Join('\n', Enumerable.Range(1, 80).Select(index =>
    $"vless://9bcb7ffe-8bb9-4c12-8d81-03d12bdde310@node{index}.example.org:443?security=none"));
Assert(CloudSources.ParseProfiles(largeSubscription, "github", isTelegram: false).Count() == 80,
    "read candidates beyond the Telegram cap in a direct subscription");
Assert(CloudSources.ParseProfiles(largeSubscription, "telegram", isTelegram: true).Count() == 40,
    "retain the per-channel limit for Telegram");

var geo = Path.GetTempFileName();
try
{
    File.WriteAllText(geo, "1.1.1.0,1.1.1.255,AU\n2606:4700::,2606:4700:ffff:ffff:ffff:ffff:ffff:ffff,US\n");
    var countries = new CountryDatabase(geo);
    Assert(countries.Find(IPAddress.Parse("1.1.1.1")) == "AU", "IPv4 country range");
    Assert(countries.Find(IPAddress.Parse("2606:4700::1")) == "US", "IPv6 country range");
    Assert(CountryDatabase.Flag(null) == "🌐", "unknown country");
}
finally { File.Delete(geo); }

var cycleTime = DateTimeOffset.UtcNow;
var cycleStats = new CloudStats(cycleTime, cycleTime, cycleTime.AddHours(6), "fixture",
    1, 1, 1, 1, 1, 0, 1, 1, 123, 123, 123, 1, "xray", "sing-box", 360, 1, 0);
var cycle = new Publication(cycleStats, [], [], raw, "");
var completed = new RunHealth(cycleTime, null);
Assert(PublicationDispatcher.Pending(cycle, completed, null, cycleTime), "dispatch a finished cycle");
Assert(!PublicationDispatcher.Pending(cycle, null, null, cycleTime), "wait for the successful completion record");
Assert(!PublicationDispatcher.Pending(cycle, completed, cycleTime, cycleTime), "do not dispatch an accepted cycle twice");
Assert(!PublicationDispatcher.Pending(cycle with { Subscription = "" }, completed, null, cycleTime), "skip empty publications");
Assert(!PublicationDispatcher.Pending(cycle, completed, null, cycleTime.AddDays(1)), "skip stale publications");

using var dispatchClient = new HttpClient(new DispatchFixture());
Assert(await PublicationDispatcher.DispatchAsync(dispatchClient, "test-key", CancellationToken.None),
    "send an authenticated workflow dispatch");

if (args.Length == 1)
{
    var location = new RuntimeLocator(args[0]);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    foreach (var rawProfile in new[]
    {
        "vless://9bcb7ffe-8bb9-4c12-8d81-03d12bdde310@127.0.0.1:1?security=none",
        "hy2://fixture@127.0.0.1:1?sni=example.org"
    })
    {
        var item = ProfileParser.Parse(rawProfile)!;
        Assert(await network.PinAsync(item, timeout.Token) is null, "Cloud blocks loopback before core invocation");
        var executable = location.Find(item.Runtime) ?? throw new Exception("Test core missing.");
        if (item.Runtime == RuntimeKind.SingBox && Environment.GetEnvironmentVariable("DICODE_RUN_SINGBOX_INTEGRATION") != "1")
        {
            var fixture = Path.GetTempFileName();
            try
            {
                var configuration = BatchRuntime.SingBoxConfig([item], new Dictionary<Candidate, int> { [item] = 10889 }, strict: true);
                await File.WriteAllTextAsync(fixture, configuration.ToJsonString(), timeout.Token);
                var command = new ProcessStartInfo(executable);
                foreach (var argument in new[] { "check", "-c", fixture }) command.ArgumentList.Add(argument);
                using var process = Process.Start(command) ?? throw new InvalidOperationException("sing-box could not start.");
                await process.WaitForExitAsync(timeout.Token);
                Assert(process.ExitCode == 0, "sing-box validates strict Hysteria2 batch");
            }
            finally { File.Delete(fixture); }
            continue;
        }
        await using var core = await BatchRuntime.StartAsync(item.Runtime, executable, [item], TimeSpan.FromSeconds(5),
            timeout.Token, strict: true);
        using var socks = new TcpClient();
        await socks.ConnectAsync(IPAddress.Loopback, core.Ports[item], timeout.Token);
        var stream = socks.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, timeout.Token);
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting, timeout.Token);
        Assert(greeting.SequenceEqual(new byte[] { 5, 0 }), "Strict batch starts real SOCKS listener");
    }
}
var journalDir = Path.Combine(Path.GetTempPath(), "dicode-status-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(journalDir);
try
{
    var statusFile = Path.Combine(journalDir, RunJournal.FileName);
    using var journal = new RunJournal(journalDir, manual: true);
    RunJournalState ReadJournal() => System.Text.Json.JsonSerializer.Deserialize<RunJournalState>(
        File.ReadAllText(statusFile), CloudRun.Json)!;
    Assert(ReadJournal().Current.Phase == RunPhase.Preparing, "first phase persisted before waiting");
    journal.Update(RunPhase.Testing, 4, 10, 3, 1, 2);
    journal.Update(RunPhase.Testing, 3, 10, 2, 1, 2);
    Assert(ReadJournal().Current.Done == 4, "out-of-order callback cannot reduce progress");
    for (var index = 0; index < 49; index++)
    {
        journal.Update(RunPhase.Resolving, index, 49);
        journal.Update(RunPhase.Testing, index, 49);
    }
    journal.Update(RunPhase.Finished, done: 13);
    journal.Update(RunPhase.Collecting);
    var final = ReadJournal();
    Assert(final.Ended && final.Current.Phase == RunPhase.Finished && final.Current.Done == 13,
        "terminal phase cannot be clobbered");
    Assert(final.Events.Length == RunJournal.MaximumEvents && final.Events.All(item => item.At >= final.StartedAt),
        "only current-cycle events, bounded to 30");
    using var oldWorker = new FileStream(Path.Combine(journalDir, ".lock"),
        FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    var api = await StatusPage.BuildDataAsync(journalDir, CancellationToken.None);
    using var data = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(api, CloudRun.Json));
    Assert(data.RootElement.GetProperty("worker").GetProperty("running").GetBoolean(), "old worker lock retained");
    Assert(data.RootElement.GetProperty("progress").GetProperty("total").ValueKind == System.Text.Json.JsonValueKind.Null,
        "legacy active run does not invent a total");
    Assert(data.RootElement.GetProperty("liveRun").GetProperty("current").GetProperty("done").GetInt32() == 13,
        "dashboard picks up real bounded journal");
}
finally { Directory.Delete(journalDir, recursive: true); }

Console.WriteLine("Cloud checker tests passed.");

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}


sealed class DispatchFixture : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri?.Host != "api.github.com"
            || !request.RequestUri.AbsolutePath.EndsWith("/p-publish.yml/dispatches", StringComparison.Ordinal)
            || request.Headers.Authorization?.ToString() != "Bearer test-key"
            || await request.Content!.ReadAsStringAsync(token) != "{\"ref\":\"main\"}")
            throw new InvalidOperationException("Unexpected dispatch request.");
        return new(HttpStatusCode.NoContent);
    }
}
