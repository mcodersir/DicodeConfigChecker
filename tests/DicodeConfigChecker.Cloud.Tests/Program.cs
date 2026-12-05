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
Console.WriteLine("Cloud checker tests passed.");

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
