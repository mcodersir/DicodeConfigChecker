using System.Net;

internal sealed class CountryDatabase
{
    private readonly Dictionary<string, string> countries = new(StringComparer.Ordinal);
    private readonly List<(IPAddress Start, IPAddress End, string Country)> ranges = [];

    public CountryDatabase(string file)
    {
        if (!File.Exists(file)) return;
        foreach (var line in File.ReadLines(file))
        {
            var fields = line.Split(',');
            if (fields.Length != 3 || !ValidCode(fields[2]) || !IPAddress.TryParse(fields[0], out var start)
                || !IPAddress.TryParse(fields[1], out var end) || start.AddressFamily != end.AddressFamily) continue;
            if (start.Equals(end)) countries[start.ToString()] = fields[2];
            else ranges.Add((start, end, fields[2]));
        }
        ranges.Sort((left, right) => Compare(left.Start, right.Start));
    }

    public string? Find(IPAddress address)
    {
        if (countries.TryGetValue(address.ToString(), out var exact)) return exact;
        var low = 0;
        var high = ranges.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var range = ranges[middle];
            if (Compare(address, range.Start) < 0) high = middle - 1;
            else if (Compare(address, range.End) > 0) low = middle + 1;
            else return range.Country;
        }
        return null;
    }

    private static int Compare(IPAddress a, IPAddress b)
    {
        var left = a.GetAddressBytes();
        var right = b.GetAddressBytes();
        return left.Length != right.Length ? left.Length.CompareTo(right.Length) : left.AsSpan().SequenceCompareTo(right);
    }

    private static bool ValidCode(string value) => value.Length == 2 && value.All(letter => letter is >= 'A' and <= 'Z')
        && value is not "ZZ" and not "XX";

    public static string Flag(string? country) => country is null ? "🌐" : string.Concat(
        char.ConvertFromUtf32(0x1F1E6 + country[0] - 'A'), char.ConvertFromUtf32(0x1F1E6 + country[1] - 'A'));
}
