using System.Net;
using System.Text;

internal static class GeoIpUpdater
{
    internal const string DefaultSource = "https://github.com/v2fly/geoip/releases/latest/download/geoip.dat";
    private static readonly TimeSpan Freshness = TimeSpan.FromHours(24);
    private const string DatFile = "geoip.dat";
    private const string CsvFile = "country.csv";
    private const string ErrorFile = "geoip-error.log";

    // Keeps /data/country.csv fresh by decoding the latest v2fly geoip.dat protobuf release.
    // Returns the path of a usable CSV, or null when none is available.
    public static async Task<string?> EnsureAsync(CloudNetwork network, string data, CancellationToken token)
    {
        var csv = Path.Combine(data, CsvFile);
        try
        {
            if (File.Exists(csv) && DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(csv) < Freshness) return csv;
            var source = Environment.GetEnvironmentVariable("DICODE_GEOIP_DAT_URL");
            if (string.IsNullOrWhiteSpace(source)) source = DefaultSource;
            using var client = new HttpClient(network.DirectHandler()) { Timeout = TimeSpan.FromSeconds(180) };
            var payload = await client.GetByteArrayAsync(source, token);
            var dat = Path.Combine(data, DatFile);
            var datTemporary = dat + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(datTemporary, payload, token);
            File.Move(datTemporary, dat, overwrite: true);
            var csvTemporary = csv + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var output = new StreamWriter(csvTemporary, false, Encoding.ASCII, 1 << 16))
                Decode(payload, output, token);
            File.Move(csvTemporary, csv, overwrite: true);
            Console.WriteLine($"GeoIP database refreshed from {source} ({payload.Length} bytes).");
            return csv;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine("geoip_refresh_failed");
            try { await File.WriteAllTextAsync(Path.Combine(data, ErrorFile), ex.ToString(), token); } catch { }
            return File.Exists(csv) ? csv : null;
        }
    }

    private static void Decode(ReadOnlySpan<byte> payload, TextWriter output, CancellationToken token)
    {
        var position = 0;
        while (position < payload.Length)
        {
            token.ThrowIfCancellationRequested();
            var tag = ReadVarint(payload, ref position);
            if ((tag >> 3) != 1 || (tag & 0x07) != 2) throw new InvalidDataException("geoip_schema");
            var length = (int)ReadVarint(payload, ref position);
            if (position + length > payload.Length) throw new InvalidDataException("geoip_truncated");
            WriteCountry(payload.Slice(position, length), output);
            position += length;
        }
    }

    private static void WriteCountry(ReadOnlySpan<byte> message, TextWriter output)
    {
        string? code = null;
        var position = 0;
        while (position < message.Length)
        {
            var tag = ReadVarint(message, ref position);
            switch (tag)
            {
                case 0x0A:
                    var codeLength = (int)ReadVarint(message, ref position);
                    code = Encoding.ASCII.GetString(message.Slice(position, codeLength));
                    position += codeLength;
                    break;
                case 0x12:
                    var rangeLength = (int)ReadVarint(message, ref position);
                    WriteRange(message.Slice(position, rangeLength), code, output);
                    position += rangeLength;
                    break;
                default:
                    SkipField(message, tag, ref position);
                    break;
            }
        }
    }

    private static void WriteRange(ReadOnlySpan<byte> range, string? code, TextWriter output)
    {
        if (code is not { Length: 2 } || code[0] is < 'A' or > 'Z' || code[1] is < 'A' or > 'Z' || code is "ZZ" or "XX") return;
        IPAddress? address = null;
        int? prefix = null;
        var position = 0;
        while (position < range.Length)
        {
            var tag = ReadVarint(range, ref position);
            switch (tag)
            {
                case 0x0A:
                    var length = (int)ReadVarint(range, ref position);
                    if (length is 4 or 16) address = new IPAddress(range.Slice(position, length).ToArray());
                    position += length;
                    break;
                case 0x10:
                    prefix = (int)ReadVarint(range, ref position);
                    break;
                default:
                    SkipField(range, tag, ref position);
                    break;
            }
        }
        if (address is null || prefix is null || prefix > address.GetAddressBytes().Length * 8) return;
        var bytes = address.GetAddressBytes();
        var start = (byte[])bytes.Clone();
        var end = (byte[])bytes.Clone();
        for (var bit = prefix.Value; bit < bytes.Length * 8; bit++)
        {
            var mask = (byte)(0x80 >> (bit & 7));
            start[bit >> 3] &= (byte)~mask;
            end[bit >> 3] |= mask;
        }
        output.Write(new IPAddress(start));
        output.Write(',');
        output.Write(new IPAddress(end));
        output.Write(',');
        output.Write(code);
        output.Write('\n');
    }

    private static void SkipField(ReadOnlySpan<byte> message, ulong tag, ref int position)
    {
        switch (tag & 0x07)
        {
            case 0: ReadVarint(message, ref position); break;
            case 1: position += 8; break;
            case 2: position += (int)ReadVarint(message, ref position); break;
            case 5: position += 4; break;
            default: throw new InvalidDataException("geoip_wiretype");
        }
        if (position > message.Length) throw new InvalidDataException("geoip_truncated");
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int position)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            if (position >= data.Length) throw new InvalidDataException("geoip_truncated");
            var current = data[position++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0) return value;
            shift += 7;
            if (shift > 63) throw new InvalidDataException("geoip_varint");
        }
    }
}
