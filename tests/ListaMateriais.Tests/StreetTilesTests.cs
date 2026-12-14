using System.IO.Compression;
using System.Text;
using ListaMateriais.Cad;

namespace ListaMateriais.Tests;

public class StreetTilesTests
{
    private const int X = 6103, Y = 9277, Zoom = 14;

    private static void VarInt(List<byte> b, ulong value)
    {
        while (value >= 0x80)
        {
            b.Add((byte)(value | 0x80));
            value >>= 7;
        }
        b.Add((byte)value);
    }

    private static void Bytes(List<byte> b, int field, IReadOnlyCollection<byte> bytes)
    {
        VarInt(b, (ulong)(field << 3 | 2));
        VarInt(b, (ulong)bytes.Count);
        b.AddRange(bytes);
    }

    private static void Number(List<byte> b, int field, ulong value)
    {
        VarInt(b, (ulong)(field << 3));
        VarInt(b, value);
    }

    private static void Packed(List<byte> b, int field, IEnumerable<uint> values)
    {
        var packed = new List<byte>();
        foreach (var value in values)
            VarInt(packed, value);
        Bytes(b, field, packed);
    }

    private static uint Zigzag(int n) => (uint)((n << 1) ^ (n >> 31));

    /// <summary>MoveTo and LineTo commands for lines given in tile pixels.</summary>
    private static List<uint> Geometry(params (int X, int Y)[][] lines)
    {
        var commands = new List<uint>();
        var (cx, cy) = (0, 0);
        foreach (var line in lines)
        {
            commands.Add(1 | 1 << 3);
            commands.AddRange([Zigzag(line[0].X - cx), Zigzag(line[0].Y - cy)]);
            (cx, cy) = line[0];
            commands.Add((uint)(2 | (line.Length - 1) << 3));
            foreach (var point in line.Skip(1))
            {
                commands.AddRange([Zigzag(point.X - cx), Zigzag(point.Y - cy)]);
                (cx, cy) = point;
            }
        }
        return commands;
    }

    private static byte[] Feature(uint kind, uint type, List<uint> geometry)
    {
        var b = new List<byte>();
        Packed(b, 2, [0, kind]);
        Number(b, 3, type);
        Packed(b, 4, geometry);
        return [.. b];
    }

    private static byte[] Layer(string name, string[] classes, params byte[][] features)
    {
        var b = new List<byte>();
        Number(b, 15, 2);
        Bytes(b, 1, Encoding.UTF8.GetBytes(name));
        foreach (var feature in features)
            Bytes(b, 2, feature);
        Bytes(b, 3, Encoding.UTF8.GetBytes("class"));
        foreach (var kind in classes)
        {
            var value = new List<byte>();
            Bytes(value, 1, Encoding.UTF8.GetBytes(kind));
            Bytes(b, 4, value);
        }
        Number(b, 5, 4096);
        return [.. b];
    }

    private static byte[] Tile()
    {
        var b = new List<byte>();
        Bytes(b, 3, Layer("water", ["lake"], Feature(0, 2, Geometry([(0, 0), (10, 10)]))));
        Bytes(b, 3, Layer("transportation", ["minor", "rail"],
            Feature(0, 2, Geometry([(0, 0), (4096, 4096)])),
            Feature(1, 2, Geometry([(0, 4096), (2048, 2048), (4096, 0)])),
            // A street in two pieces, and an area that is not a line.
            Feature(0, 2, Geometry([(100, 100), (200, 100)], [(300, 300), (300, 400)])),
            Feature(0, 3, Geometry([(0, 0), (10, 0), (10, 10)]))));
        return [.. b];
    }

    private static (double Lat, double Lon) Corner(int x, int y)
    {
        var n = 1 << Zoom;
        return (Math.Atan(Math.Sinh(Math.PI * (1 - 2.0 * y / n))) * 180 / Math.PI, x * 360.0 / n - 180);
    }

    [Fact]
    public void Decode_ReadsTheLinesOfTheLayerWithTheirClass()
    {
        var lines = StreetTiles.Decode(Tile(), X, Y, Zoom, "transportation");

        Assert.Equal(["minor", "rail", "minor", "minor"], lines.Select(l => l.Class));
        var (first, last) = (lines[0].Line[0], lines[0].Line[^1]);
        var (north, west) = Corner(X, Y);
        var (south, east) = Corner(X + 1, Y + 1);
        Assert.Equal(north, first.Lat, 9);
        Assert.Equal(west, first.Lon, 9);
        Assert.Equal(south, last.Lat, 9);
        Assert.Equal(east, last.Lon, 9);
        Assert.Equal(3, lines[1].Line.Count);
        // The second piece starts where the commands say, not where the first one ended.
        Assert.Equal(lines[3].Line[0].Lon, west + (east - west) * 300 / 4096, 9);
    }

    [Fact]
    public void Decode_ReadsACompressedTile()
    {
        using var zipped = new MemoryStream();
        using (var gzip = new GZipStream(zipped, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(Tile());

        Assert.Equal(4, StreetTiles.Decode(zipped.ToArray(), X, Y, Zoom, "transportation").Count);
    }

    [Fact]
    public void Decode_IgnoresOtherLayers() => Assert.Empty(StreetTiles.Decode(Tile(), X, Y, Zoom, "transportation_name"));

    [Fact]
    public void Decode_RefusesACutTile() =>
        Assert.Throws<InvalidDataException>(() => StreetTiles.Decode(Tile()[..^5], X, Y, Zoom, "transportation"));

    [Theory]
    [InlineData(-23.188, -45.887, 14, 6103, 9277)]
    [InlineData(0.0001, 0.0001, 1, 1, 0)]
    [InlineData(-0.0001, -0.0001, 1, 0, 1)]
    public void Tile_GivesTheTileThatHasThePoint(double lat, double lon, int zoom, int x, int y) =>
        Assert.Equal((x, y), StreetTiles.Tile(lat, lon, zoom));
}
