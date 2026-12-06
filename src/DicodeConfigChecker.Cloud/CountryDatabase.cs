using System.Net;

internal sealed class CountryDatabase
{
    private readonly Dictionary<string, string> countries = new(StringComparer.Ordinal);
    private readonly byte[] starts;
    private readonly byte[] ends;
    private readonly int[] offsets;
    private readonly byte[] lengths;
    private readonly int[] countryIds;
    private readonly string[] codeTable;
    private readonly int rangeCount;

    public CountryDatabase(string file)
    {
        var codeList = new List<string>();
        var codeMap = new Dictionary<string, int>(StringComparer.Ordinal);
        long addressBytes = 0;
        long counted = 0;
        if (File.Exists(file))
        {
            // Pass one counts ranges and sizes without allocating per-line objects.
            foreach (var line in File.ReadLines(file))
            {
                var fields = line.Split(',');
                if (fields.Length != 3 || !ValidCode(fields[2])) continue;
                var start = fields[0];
                var end = fields[1];
                if (start == end)
                {
                    if (IPAddress.TryParse(start, out var single)) countries[single.ToString()] = fields[2];
                    continue;
                }
                var family = start.Contains(':') || end.Contains(':') ? 16 : 4;
                addressBytes += family * 2;
                counted++;
                if (!codeMap.ContainsKey(fields[2])) { codeMap[fields[2]] = codeList.Count; codeList.Add(fields[2]); }
            }
        }
        starts = new byte[addressBytes];
        ends = new byte[addressBytes];
        offsets = new int[counted];
        lengths = new byte[counted];
        countryIds = new int[counted];
        codeTable = codeList.ToArray();
        var position = 0;
        var index = 0;
        if (File.Exists(file))
        {
            // Pass two parses each line and packs addresses into flat byte arrays.
            foreach (var line in File.ReadLines(file))
            {
                var fields = line.Split(',');
                if (fields.Length != 3 || !ValidCode(fields[2])) continue;
                if (fields[0] == fields[1]) continue;
                if (!IPAddress.TryParse(fields[0], out var start) || !IPAddress.TryParse(fields[1], out var end)
                    || start.AddressFamily != end.AddressFamily) continue;
                var startBytes = start.GetAddressBytes();
                var endBytes = end.GetAddressBytes();
                if (position + startBytes.Length > starts.Length) break;
                offsets[index] = position;
                lengths[index] = (byte)startBytes.Length;
                countryIds[index] = codeMap[fields[2]];
                Array.Copy(startBytes, 0, starts, position, startBytes.Length);
                Array.Copy(endBytes, 0, ends, position, endBytes.Length);
                position += startBytes.Length;
                index++;
            }
        }
        rangeCount = index;
        var order = new int[rangeCount];
        for (var item = 0; item < rangeCount; item++) order[item] = item;
        Array.Sort(order, CompareIndices);
        var sortedStarts = new byte[starts.Length];
        var sortedEnds = new byte[ends.Length];
        var sortedOffsets = new int[rangeCount];
        var sortedLengths = new byte[rangeCount];
        var sortedCountries = new int[rangeCount];
        var cursor = 0;
        for (var item = 0; item < rangeCount; item++)
        {
            var source = order[item];
            sortedOffsets[item] = cursor;
            sortedLengths[item] = lengths[source];
            sortedCountries[item] = countryIds[source];
            Array.Copy(starts, offsets[source], sortedStarts, cursor, lengths[source]);
            Array.Copy(ends, offsets[source], sortedEnds, cursor, lengths[source]);
            cursor += lengths[source];
        }
        starts = sortedStarts; ends = sortedEnds;
        offsets = sortedOffsets; lengths = sortedLengths; countryIds = sortedCountries;
    }

    public string? Find(IPAddress address)
    {
        if (countries.TryGetValue(address.ToString(), out var exact)) return exact;
        var bytes = address.GetAddressBytes();
        var low = 0;
        var high = rangeCount - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (CompareBytes(bytes, starts, offsets[middle], lengths[middle]) < 0) high = middle - 1;
            else if (CompareBytes(bytes, ends, offsets[middle], lengths[middle]) > 0) low = middle + 1;
            else return codeTable[countryIds[middle]];
        }
        return null;
    }

    private int CompareIndices(int left, int right)
    {
        var result = CompareSpan(starts, offsets[left], lengths[left], starts, offsets[right], lengths[right]);
        return result != 0 ? result : CompareSpan(ends, offsets[left], lengths[left], ends, offsets[right], lengths[right]);
    }

    private static int CompareBytes(byte[] value, byte[] packed, int offset, int length)
    {
        // Long addresses (IPv6) sort after short ones (IPv4), then lexicographically.
        if (value.Length != length) return value.Length.CompareTo(length);
        for (var index = 0; index < length; index++)
        {
            var result = value[index].CompareTo(packed[offset + index]);
            if (result != 0) return result;
        }
        return 0;
    }

    private static int CompareSpan(byte[] packed, int leftOffset, int leftLength, byte[] otherPacked, int rightOffset, int rightLength)
    {
        if (leftLength != rightLength) return leftLength.CompareTo(rightLength);
        for (var index = 0; index < leftLength; index++)
        {
            var result = packed[leftOffset + index].CompareTo(otherPacked[rightOffset + index]);
            if (result != 0) return result;
        }
        return 0;
    }

    private static bool ValidCode(string value) => value.Length == 2 && value.All(letter => letter is >= 'A' and <= 'Z')
        && value is not "ZZ" and not "XX";

    public static string Flag(string? country) => country is null ? "🌐" : string.Concat(
        char.ConvertFromUtf32(0x1F1E6 + country[0] - 'A'), char.ConvertFromUtf32(0x1F1E6 + country[1] - 'A'));
}
