using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dicode.ConfigChecker.Core;

internal sealed class CloudNetwork(string[] blockedNetworks)
{
    private static readonly string[] Reserved =
    [
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    ];
    private readonly IPNetwork[] denied = Reserved.Concat(blockedNetworks).Select(IPNetwork.Parse).ToArray();
    private static readonly IPNetwork GlobalIpv6 = IPNetwork.Parse("2000::/3");

    public bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return (address.AddressFamily == AddressFamily.InterNetwork || GlobalIpv6.Contains(address))
            && !denied.Any(network => network.Contains(address));
    }

    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
                ? new[] { literal } : await Dns.GetHostAddressesAsync(host, timeout.Token);
            return addresses.All(IsPublic) ? addresses : [];
        }
        catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return [];
        }
    }

    public async Task<Candidate?> PinAsync(Candidate candidate, CancellationToken token)
    {
        var addresses = await ResolveAsync(candidate.Host, token);
        if (addresses.Length == 0) return null;
        var address = addresses.OrderByDescending(x => x.AddressFamily == AddressFamily.InterNetwork).First().ToString();
        var outbound = candidate.Outbound!.DeepClone().AsObject();
        if (candidate.Runtime == RuntimeKind.SingBox)
        {
            outbound["server"] = address;
            if (outbound["tls"] is JsonObject tls && tls["server_name"] is null) tls["server_name"] = candidate.Host;
        }
        else
        {
            var key = candidate.Protocol is "vless" or "vmess" ? "vnext" : "servers";
            outbound["settings"]![key]![0]!["address"] = address;
            var stream = outbound["streamSettings"];
            if (stream?["tlsSettings"] is JsonObject tls && tls["serverName"] is null) tls["serverName"] = candidate.Host;
            if (stream?["xhttpSettings"] is JsonObject xhttp && xhttp["host"] is null) xhttp["host"] = candidate.Host;
            if (stream?["wsSettings"] is JsonObject ws && ws["headers"] is null)
                ws["headers"] = new JsonObject { ["Host"] = candidate.Host };
            if (stream?["httpupgradeSettings"] is JsonObject upgrade && upgrade["host"] is null)
                upgrade["host"] = candidate.Host;
        }
        return candidate with { Outbound = outbound };
    }

    public SocketsHttpHandler DirectHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, token) =>
        {
            foreach (var address in await ResolveAsync(context.DnsEndPoint.Host, token))
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) { socket.Dispose(); }
                catch { socket.Dispose(); throw; }
            }
            throw new HttpRequestException("No permitted public destination responded.");
        }
    };
}
