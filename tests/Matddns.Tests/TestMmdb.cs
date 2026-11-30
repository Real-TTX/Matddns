using System.Net;
using System.Text;

namespace Matddns.Tests;

/// <summary>
/// Writes a small MaxMind DB file (IPv4, 24-bit records) whose records are <c>{"country": {"iso_code": "XX"}}</c>, the shape of DB-IP Lite and GeoLite2
/// Country: enough for the region block to be tested against the real reader, without a download. Format: https://maxmind.github.io/MaxMind-DB/.
/// </summary>
internal static class TestMmdb
{
    /// <summary>Writes the networks (<c>"203.0.113.0/24"</c> → <c>"DE"</c>) to <paramref name="path"/>.</summary>
    public static void Write(string path, IReadOnlyDictionary<string, string> networks)
    {
        // the data section: one record per country
        var data = new List<byte>();
        var offsets = new Dictionary<string, int>();
        foreach (var country in networks.Values.Distinct())
        {
            offsets[country] = data.Count;
            data.Add(0xE1); String(data, "country");
            data.Add(0xE1); String(data, "iso_code"); String(data, country);
        }

        // the search tree: node -> (left, right); a record is a node, a data offset, or empty
        var nodes = new List<Record[]> { new[] { Record.Empty, Record.Empty } };
        foreach (var (cidr, country) in networks)
        {
            var parts = cidr.Split('/');
            var bits = IPAddress.Parse(parts[0]).GetAddressBytes();
            var length = int.Parse(parts[1]);
            var node = 0;
            for (var depth = 0; depth < length; depth++)
            {
                var bit = (bits[depth / 8] >> (7 - depth % 8)) & 1;
                if (depth == length - 1)
                {
                    nodes[node][bit] = Record.Data(offsets[country]);
                    break;
                }
                if (nodes[node][bit].Kind != 'n')
                {
                    nodes.Add(new[] { Record.Empty, Record.Empty });
                    nodes[node][bit] = Record.Node(nodes.Count - 1);
                }
                node = nodes[node][bit].Value;
            }
        }

        var count = nodes.Count;
        var file = new List<byte>();
        foreach (var n in nodes)
            foreach (var r in n)
            {
                var value = r.Kind switch { 'n' => r.Value, 'd' => count + 16 + r.Value, _ => count };
                file.Add((byte)(value >> 16)); file.Add((byte)(value >> 8)); file.Add((byte)value);
            }
        file.AddRange(new byte[16]);
        file.AddRange(data);

        // the metadata
        file.AddRange(new byte[] { 0xAB, 0xCD, 0xEF });
        file.AddRange(Encoding.ASCII.GetBytes("MaxMind.com"));
        file.Add(0xE9); // a map of nine
        String(file, "binary_format_major_version"); file.AddRange(new byte[] { 0xA1, 2 });
        String(file, "binary_format_minor_version"); file.Add(0xA0);
        String(file, "build_epoch"); file.AddRange(new byte[] { 0x04, 0x02 }); file.AddRange(BigEndian(1_764_460_800, 4)); // uint64, 2025-11-30
        String(file, "database_type"); String(file, "Test-Country");
        String(file, "description"); file.Add(0xE1); String(file, "en"); String(file, "test");
        String(file, "ip_version"); file.AddRange(new byte[] { 0xA1, 4 });
        String(file, "languages"); file.AddRange(new byte[] { 0x01, 0x04 }); String(file, "en"); // an array of one
        String(file, "node_count"); file.Add(0xC4); file.AddRange(BigEndian(count, 4));
        String(file, "record_size"); file.AddRange(new byte[] { 0xA1, 24 });

        File.WriteAllBytes(path, file.ToArray());
    }

    private static void String(List<byte> to, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length >= 29) throw new ArgumentException("Too long for this writer.", nameof(text));
        to.Add((byte)(0x40 | bytes.Length));
        to.AddRange(bytes);
    }

    private static byte[] BigEndian(long value, int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[size - 1 - i] = (byte)(value >> (8 * i));
        return bytes;
    }

    private readonly record struct Record(char Kind, int Value)
    {
        public static readonly Record Empty = new('e', 0);
        public static Record Node(int index) => new('n', index);
        public static Record Data(int offset) => new('d', offset);
    }
}
