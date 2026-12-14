using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace ListaMateriais.Cad;

/// <summary>
/// The streets of OpenStreetMap from the vector tiles of OpenFreeMap (free, no key, served by a CDN): at zoom 14 a tile
/// has every road of some 2 km by 2 km, with about a meter of precision. Much faster and steadier than the public
/// Overpass servers, which are often full. Tiles are kept on disk for a month.
/// </summary>
internal static class StreetTiles
{
    private const int Zoom = 14;
    private const string TileJson = "https://tiles.openfreemap.org/planet";

    /// <summary>Kinds of the "transportation" layer that are not streets.</summary>
    private static readonly HashSet<string> NotStreets = ["rail", "transit", "ferry", "pier", "aerialway", "bridge"];

    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ListaMateriais", "ruas", "tiles");

    private static readonly HttpClient Http = CreateHttp();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _template;

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("ListaMateriais", Updater.Current.ToString()));
        return http;
    }

    /// <summary>Every street, road and path in the box; null when the tiles could not be had.</summary>
    public static async Task<List<List<(double Lat, double Lon)>>?> RoadsAsync(double south, double west, double north, double east,
        CancellationToken cancel)
    {
        var (x0, y0) = Tile(north, west, Zoom);
        var (x1, y1) = Tile(south, east, Zoom);
        if ((x1 - x0 + 1) * (y1 - y0 + 1) > 100)
            return null;
        var tiles = new List<(int X, int Y)>();
        for (var x = x0; x <= x1; x++)
        for (var y = y0; y <= y1; y++)
            tiles.Add((x, y));
        try
        {
            var roads = new List<List<(double Lat, double Lon)>>();
            var bytes = new byte[tiles.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, tiles.Count), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancel },
                async (i, token) => bytes[i] = await TileAsync(Zoom, tiles[i].X, tiles[i].Y, token).ConfigureAwait(false)).ConfigureAwait(false);
            for (var i = 0; i < tiles.Count; i++)
            {
                foreach (var (kind, line) in Decode(bytes[i], tiles[i].X, tiles[i].Y, Zoom, "transportation"))
                {
                    // A piece of a road is taken whole when it enters the box, as Overpass gives the whole way.
                    if (!NotStreets.Contains(kind) && line.Any(p => p.Lat >= south && p.Lat <= north && p.Lon >= west && p.Lon <= east))
                        roads.Add(line);
                }
            }
            return roads;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
                                      or System.Text.Json.JsonException or InvalidOperationException
                                      || e is TaskCanceledException && !cancel.IsCancellationRequested)
        {
            Trace.TraceWarning("Ruas do OpenFreeMap não disponíveis: {0}", e.Message);
            return null;
        }
    }

    /// <summary>The tile of zoom <paramref name="zoom"/> that has the point (Web Mercator, y going down).</summary>
    internal static (int X, int Y) Tile(double lat, double lon, int zoom)
    {
        var n = 1 << zoom;
        var x = (int)Math.Floor((lon + 180) / 360 * n);
        var y = (int)Math.Floor((1 - Math.Asinh(Math.Tan(lat * Math.PI / 180)) / Math.PI) / 2 * n);
        return (Math.Clamp(x, 0, n - 1), Math.Clamp(y, 0, n - 1));
    }

    /// <summary>What a map shows of a tile: roads and rivers (lines), water (areas) and the names of places.</summary>
    internal sealed record MapTile(
        List<(string Class, List<(double Lat, double Lon)> Line)> Roads,
        List<List<(double Lat, double Lon)>> Rivers,
        List<List<(double Lat, double Lon)>> Water,
        List<(string Class, string Name, (double Lat, double Lon) Point)> Places);

    /// <summary>One tile for a map, at any zoom up to 14; null when it could not be had.</summary>
    public static async Task<MapTile?> MapTileAsync(int zoom, int x, int y, CancellationToken cancel)
    {
        try
        {
            var bytes = await TileAsync(zoom, x, y, cancel).ConfigureAwait(false);
            return DecodeMap(bytes, x, y, zoom);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
                                      or System.Text.Json.JsonException or InvalidOperationException
                                      || e is TaskCanceledException && !cancel.IsCancellationRequested)
        {
            Trace.TraceWarning("Bloco do mapa não disponível: {0}", e.Message);
            return null;
        }
    }

    internal static MapTile DecodeMap(byte[] tile, int x, int y, int zoom)
    {
        var map = new MapTile([], [], [], []);
        foreach (var (layer, type, kind, name, parts) in Features(tile, x, y, zoom))
        {
            switch (layer)
            {
                case "transportation" when type == 2 && !NotStreets.Contains(kind):
                    map.Roads.AddRange(parts.Select(p => (kind, p)));
                    break;
                case "waterway" when type == 2:
                    map.Rivers.AddRange(parts);
                    break;
                case "water" when type == 3:
                    map.Water.AddRange(parts);
                    break;
                case "place" when type == 1 && name.Length > 0:
                    map.Places.AddRange(parts.SelectMany(p => p).Select(p => (kind, name, p)));
                    break;
            }
        }
        return map;
    }

    private static async Task<byte[]> TileAsync(int zoom, int x, int y, CancellationToken cancel)
    {
        var file = Path.Combine(Folder, $"{zoom}_{x}_{y}.pbf");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(30))
            return await File.ReadAllBytesAsync(file, cancel).ConfigureAwait(false);

        var template = await TemplateAsync(refresh: false, cancel).ConfigureAwait(false);
        using var response = await Http.GetAsync(Url(template, zoom, x, y), cancel).ConfigureAwait(false);
        HttpResponseMessage answer = response;
        HttpResponseMessage? again = null;
        try
        {
            // An old version of the tiles is taken down when a new one comes out.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                template = await TemplateAsync(refresh: true, cancel).ConfigureAwait(false);
                answer = again = await Http.GetAsync(Url(template, zoom, x, y), cancel).ConfigureAwait(false);
            }
            answer.EnsureSuccessStatusCode();
            var bytes = Unzip(await answer.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
            Keep(file, bytes);
            return bytes;
        }
        finally
        {
            again?.Dispose();
        }
    }

    private static Uri Url(string template, int zoom, int x, int y) =>
        new(template.Replace("{z}", zoom.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{x}", x.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{y}", y.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

    /// <summary>The address of the tiles of the current version, asked once a day.</summary>
    private static async Task<string> TemplateAsync(bool refresh, CancellationToken cancel)
    {
        var file = Path.Combine(Folder, "versao.txt");
        await Gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (!refresh && _template is not null)
                return _template;
            if (!refresh && File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(1)
                && (await File.ReadAllTextAsync(file, cancel).ConfigureAwait(false)).Trim() is { Length: > 0 } kept)
                return _template = kept;
            var json = JsonNode.Parse(await Http.GetStringAsync(new Uri(TileJson), cancel).ConfigureAwait(false));
            var template = (json?["tiles"] as JsonArray)?.FirstOrDefault()?.GetValue<string>()
                           ?? throw new InvalidDataException("O OpenFreeMap não disse onde estão as ruas.");
            Keep(file, System.Text.Encoding.UTF8.GetBytes(template));
            return _template = template;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void Keep(string file, byte[] bytes)
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (Random.Shared.Next(50) == 0)
            {
                foreach (var old in folder.GetFiles("*.pbf").Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(30)))
                    old.Delete();
            }
            File.WriteAllBytes(file, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Ruas não guardadas: {0}", e.Message);
        }
    }

    /// <summary>The tile itself, also when the server sent it still compressed.</summary>
    private static byte[] Unzip(byte[] bytes)
    {
        if (bytes.Length < 2 || bytes[0] != 0x1F || bytes[1] != 0x8B)
            return bytes;
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    // ---- Mapbox Vector Tile (protocol buffers) -------------------------------------------------

    /// <summary>The lines of one layer of a tile, with the value of their "class" field.</summary>
    internal static List<(string Class, List<(double Lat, double Lon)> Line)> Decode(byte[] tile, int x, int y, int zoom, string layer) =>
        [.. Features(tile, x, y, zoom).Where(f => f.Layer == layer && f.Type == 2).SelectMany(f => f.Parts.Select(p => (f.Class, p)))];

    /// <summary>
    /// Every feature of a tile: its layer, type (1 points, 2 lines, 3 areas), "class" and "name", and its parts (the
    /// points, the lines, or the rings of the area).
    /// </summary>
    private static List<(string Layer, ulong Type, string Class, string Name, List<List<(double Lat, double Lon)>> Parts)> Features(
        byte[] tile, int x, int y, int zoom)
    {
        var found = new List<(string, ulong, string, string, List<List<(double, double)>>)>();
        var data = Unzip(tile);
        foreach (var (field, _, start, length) in Fields(data, 0, data.Length))
        {
            if (field != 3)
                continue;
            string? name = null;
            var keys = new List<string>();
            var values = new List<string?>();
            var features = new List<(int Start, int Length)>();
            var extent = 4096;
            foreach (var (f, value, s, l) in Fields(data, start, start + length))
            {
                switch (f)
                {
                    case 1: name = System.Text.Encoding.UTF8.GetString(data, s, l); break;
                    case 2: features.Add((s, l)); break;
                    case 3: keys.Add(System.Text.Encoding.UTF8.GetString(data, s, l)); break;
                    case 4: values.Add(Text(data, s, l)); break;
                    case 5: extent = (int)value; break;
                }
            }
            if (name is null)
                continue;
            var classKey = keys.IndexOf("class");
            var nameKey = keys.IndexOf("name");
            foreach (var (s, l) in features)
            {
                var (type, kind, title, parts) = Feature(data, s, l, classKey, nameKey, values, x, y, zoom, extent);
                if (parts.Count > 0)
                    found.Add((name, type, kind, title, parts));
            }
        }
        return found;
    }

    private static (ulong Type, string Class, string Name, List<List<(double, double)>> Parts) Feature(byte[] data, int start, int length,
        int classKey, int nameKey, List<string?> values, int x, int y, int zoom, int extent)
    {
        var (kind, title) = (string.Empty, string.Empty);
        var type = 0UL;
        var geometry = new List<uint>();
        foreach (var (f, value, s, l) in Fields(data, start, start + length))
        {
            if (f == 3)
                type = value;
            else if (f == 2 || f == 4)
            {
                var packed = new List<uint>();
                for (var p = s; p < s + l;)
                    packed.Add((uint)VarInt(data, ref p));
                if (f == 4)
                    geometry = packed;
                else
                {
                    for (var i = 0; i + 1 < packed.Count; i += 2)
                    {
                        if (packed[i + 1] >= values.Count)
                            continue;
                        if (packed[i] == classKey)
                            kind = values[(int)packed[i + 1]] ?? string.Empty;
                        else if (packed[i] == nameKey)
                            title = values[(int)packed[i + 1]] ?? string.Empty;
                    }
                }
            }
        }
        var parts = new List<List<(double, double)>>();
        if (type is < 1 or > 3)
            return (type, kind, title, parts);

        var n = (double)(1 << zoom);
        (double Lat, double Lon) At(long px, long py)
        {
            var lon = (x + (double)px / extent) / n * 360 - 180;
            var lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (y + (double)py / extent) / n))) * 180 / Math.PI;
            return (lat, lon);
        }
        long cx = 0, cy = 0;
        List<(double, double)>? part = null;
        for (var i = 0; i < geometry.Count;)
        {
            var command = geometry[i] & 7;
            var count = (int)(geometry[i] >> 3);
            i++;
            if (command == 7)
            {
                // The ring closes on its first point.
                if (part is { Count: > 0 })
                    part.Add(part[0]);
                continue;
            }
            for (var k = 0; k < count && i + 1 < geometry.Count; k++, i += 2)
            {
                cx += Zigzag(geometry[i]);
                cy += Zigzag(geometry[i + 1]);
                if (command == 1)
                {
                    if (part is not null && (type == 1 || part.Count >= 2))
                        parts.Add(part);
                    part = [];
                }
                part?.Add(At(cx, cy));
            }
        }
        if (part is not null && (type == 1 ? part.Count >= 1 : part.Count >= 2))
            parts.Add(part);
        if (type == 1)
            parts = [.. parts.SelectMany(p => p).Select(p => new List<(double, double)> { p })];
        return (type, kind, title, parts);
    }

    private static long Zigzag(uint value) => (value >> 1) ^ -(long)(value & 1);

    /// <summary>A value of the layer: only texts matter here.</summary>
    private static string? Text(byte[] data, int start, int length)
    {
        foreach (var (f, _, s, l) in Fields(data, start, start + length))
        {
            if (f == 1)
                return System.Text.Encoding.UTF8.GetString(data, s, l);
        }
        return null;
    }

    /// <summary>The fields of a message: number, value (for numbers) and where the bytes are (for the others).</summary>
    private static IEnumerable<(int Field, ulong Value, int Start, int Length)> Fields(byte[] data, int start, int end)
    {
        var p = start;
        while (p < end)
        {
            var key = VarInt(data, ref p);
            var field = (int)(key >> 3);
            switch (key & 7)
            {
                case 0:
                    yield return (field, VarInt(data, ref p), 0, 0);
                    break;
                case 1:
                    yield return (field, 0, p, 8);
                    p += 8;
                    break;
                case 2:
                {
                    var length = (int)VarInt(data, ref p);
                    if (length < 0 || p + length > end)
                        throw new InvalidDataException("Bloco de ruas cortado.");
                    yield return (field, 0, p, length);
                    p += length;
                    break;
                }
                case 5:
                    yield return (field, 0, p, 4);
                    p += 4;
                    break;
                default:
                    throw new InvalidDataException("Bloco de ruas ilegível.");
            }
        }
    }

    private static ulong VarInt(byte[] data, ref int p)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            if (p >= data.Length || shift > 63)
                throw new InvalidDataException("Bloco de ruas cortado.");
            var c = data[p++];
            value |= (ulong)(c & 0x7F) << shift;
            if (c < 0x80)
                return value;
            shift += 7;
        }
    }
}
