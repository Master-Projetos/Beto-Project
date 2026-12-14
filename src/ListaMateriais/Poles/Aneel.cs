using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>A pole of the network of an electricity distributor, as registered at ANEEL.</summary>
/// <param name="Code">The distributor's code for it.</param>
/// <param name="City">IBGE code of the municipality.</param>
/// <param name="Structure">ANEEL codes as given: structure (CI, DT...), material (CO, MA...), height, strength.</param>
internal sealed record Pole(string Code, double Latitude, double Longitude, int City, string Structure, string Material, string Height, string Strength)
{
    public GeoPoint Point => new(Latitude, Longitude);
}

/// <summary>One distributor's latest BDGD on ANEEL's open data portal.</summary>
/// <param name="Code">ANEEL's number for the distributor (391 is EDP SP).</param>
internal sealed record Distributor(string Id, string Name, int Code, DateOnly Date, long Size);

/// <summary>Something the user should see while the poles are on their way.</summary>
internal sealed record PoleProgress(string Text, double? Fraction = null);

/// <summary>
/// The poles of ANEEL's BDGD (Base de Dados Geográfica da Distribuidora), public open data: every
/// distributor sends ANEEL its network each year, poles included, with the IBGE code of their municipality.
/// Each distributor's base is a zipped file geodatabase of hundreds of megabytes; only the two tables needed
/// are taken out of it, straight from the server (the zip is read in pieces): the area the distributor
/// serves (ARAT) and its points (PONNOT), of which the poles are kind "POS". Both are kept on disk.
/// </summary>
internal static class Aneel
{
    private const string Search = "https://dadosabertos-aneel.opendata.arcgis.com/api/search/v1/collections/all/items";
    private const string Download = "https://www.arcgis.com/sharing/rest/content/items/{0}/data";

    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ListaMateriais", "postes");

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ListaMateriais", Updater.Current.ToString()));
        return http;
    }

    // ---- The distributors ----------------------------------------------------------------------

    /// <summary>The latest base of each distributor. The list is asked again once a week.</summary>
    public static async Task<List<Distributor>> DistributorsAsync(CancellationToken cancel)
    {
        var file = Path.Combine(Folder, "distribuidoras.json");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(7))
        {
            try
            {
                if (JsonSerializer.Deserialize<List<Distributor>>(await File.ReadAllTextAsync(file, cancel).ConfigureAwait(false)) is { Count: > 0 } kept)
                    return kept;
            }
            catch (JsonException e)
            {
                Trace.TraceWarning("Lista de distribuidoras ilegível: {0}", e.Message);
            }
        }

        var all = new List<Distributor>();
        for (var start = 1; ; start += 100)
        {
            // Without an order the pages overlap and some bases are never listed.
            var url = $"{Search}?type=File%20Geodatabase&limit=100&sortBy=properties.created&startindex={start}";
            var json = JsonNode.Parse(await Http.GetStringAsync(url, cancel).ConfigureAwait(false));
            var features = json?["features"]?.AsArray() ?? [];
            foreach (var feature in features)
            {
                var item = feature?["properties"];
                if (item?["title"]?.GetValue<string>() is { } title && item["id"]?.GetValue<string>() is { } id && Parse(title, id) is { } distributor)
                    all.Add(distributor with { Size = item["size"]?.GetValue<long>() ?? 0 });
            }
            if (features.Count < 100)
                break;
        }
        // The latest base of each distributor.
        var latest = all.GroupBy(d => d.Code).Select(g => g.MaxBy(d => d.Date)!).ToList();
        // Distributors that stopped sending (merged into others) left old bases behind.
        var newest = latest.Select(d => d.Date).DefaultIfEmpty().Max();
        latest = [.. latest.Where(d => d.Date >= newest.AddYears(-2)).OrderBy(d => d.Name)];
        if (latest.Count == 0)
            throw new AppException("O portal de dados abertos da ANEEL não listou nenhuma base de distribuidora. Tente de novo mais tarde.");
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(latest), cancel).ConfigureAwait(false);
        return latest;
    }

    /// <summary>"EDP_SP_391_2025-12-31_V11_20260830-0340": the name, the code and the date of the base.</summary>
    internal static Distributor? Parse(string title, string id)
    {
        var match = Regex.Match(title, @"^(.+?)_(\d+)_(\d{4}-\d{2}-\d{2})_");
        if (!match.Success || !DateOnly.TryParseExact(match.Groups[3].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;
        return new Distributor(id, match.Groups[1].Value.Replace('_', ' '), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), date, 0);
    }

    // ---- Where each one is ---------------------------------------------------------------------

    /// <summary>The area a distributor serves, simplified to some 50 m; rings in longitude and latitude.</summary>
    internal sealed record Area(int Code, double West, double South, double East, double North, List<GeoPoint[]> Rings)
    {
        public bool Contains(GeoPoint point) =>
            point.Longitude >= West && point.Longitude <= East && point.Latitude >= South && point.Latitude <= North && Geometry.Inside(Rings, point);
    }

    /// <summary>
    /// The areas of every distributor. The first time, each one is taken out of its base (some 20 MB in
    /// all); then they are kept for a year.
    /// </summary>
    public static async Task<List<Area>> AreasAsync(IReadOnlyList<Distributor> distributors, IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        var areas = new List<Area>();
        var missing = new List<Distributor>();
        foreach (var distributor in distributors)
        {
            if (ReadArea(distributor.Code) is { } area)
                areas.Add(area);
            else if (!Unreadable.ContainsKey(distributor.Id))
                missing.Add(distributor);
        }
        if (missing.Count == 0)
            return areas;

        var done = 0;
        var failed = 0;
        using var gate = new SemaphoreSlim(6);
        var tasks = missing.Select(async distributor =>
        {
            await gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                var area = await Task.Run(() => LoadArea(distributor, cancel), cancel).ConfigureAwait(false);
                lock (areas)
                    areas.Add(area);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or AppException or TaskCanceledException
                                          && !cancel.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                // A base that cannot be read is not tried again while the app is open.
                if (e is InvalidDataException or AppException)
                    Unreadable[distributor.Id] = e.Message;
                Trace.TraceWarning("Área da distribuidora {0} não lida: {1}", distributor.Name, e.Message);
            }
            finally
            {
                gate.Release();
                var count = Interlocked.Increment(ref done);
                progress?.Report(new PoleProgress(
                    $"Descobrindo qual distribuidora atende o lugar (só na primeira vez): {count} de {missing.Count}...", (double)count / missing.Count));
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
        // A few bases with something unexpected are left out; most of them failing means no connection.
        if (failed > Math.Max(5, distributors.Count / 4))
            throw new AppException("Não foi possível baixar as áreas das distribuidoras do portal da ANEEL. Confira a internet e tente de novo.");
        return areas;
    }

    /// <summary>The bases whose area could not be read, by id, with why.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Unreadable = new();

    private static string AreaFile(int code) => Path.Combine(Folder, $"area-{code}.bin");

    private static Area? ReadArea(int code)
    {
        var file = AreaFile(code);
        if (!File.Exists(file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(365))
            return null;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(file));
            var rings = new List<GeoPoint[]>();
            var count = reader.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var ring = new GeoPoint[reader.ReadInt32()];
                for (var k = 0; k < ring.Length; k++)
                    ring[k] = new GeoPoint(reader.ReadDouble(), reader.ReadDouble());
                rings.Add(ring);
            }
            return MakeArea(code, rings);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static Area MakeArea(int code, List<GeoPoint[]> rings)
    {
        var all = rings.SelectMany(r => r).ToList();
        return all.Count == 0
            ? new Area(code, 0, 0, -1, -1, rings)
            : new Area(code, all.Min(p => p.Longitude), all.Min(p => p.Latitude), all.Max(p => p.Longitude), all.Max(p => p.Latitude), rings);
    }

    private static Area LoadArea(Distributor distributor, CancellationToken cancel)
    {
        using var gdb = RemoteGdb.Open(string.Format(CultureInfo.InvariantCulture, Download, distributor.Id), cancel);
        var rings = new List<GeoPoint[]>();
        using (var stream = gdb.OpenTable("ARAT"))
        {
            var table = new GdbTableReader(stream);
            var shape = table.Fields.First(f => f.Type == GdbFieldType.Geometry);
            while (table.Next() is { } row)
            {
                // The outline of a state has thousands of points: some 50 m is precise enough to say who serves a street.
                rings.AddRange(GdbTableReader.Parts(shape, row[shape.Name] as byte[])
                    .Select(ring => MapSimplifier.Reduce(ring, 50).ToArray()).Where(ring => ring.Length >= 3));
            }
        }
        Directory.CreateDirectory(Folder);
        var temp = AreaFile(distributor.Code) + ".tmp";
        using (var writer = new BinaryWriter(File.Create(temp)))
        {
            writer.Write(rings.Count);
            foreach (var ring in rings)
            {
                writer.Write(ring.Length);
                foreach (var point in ring)
                {
                    writer.Write(point.Latitude);
                    writer.Write(point.Longitude);
                }
            }
        }
        File.Move(temp, AreaFile(distributor.Code), overwrite: true);
        return MakeArea(distributor.Code, rings);
    }

    // ---- The poles -----------------------------------------------------------------------------

    private static string PolesFile(Distributor distributor) => Path.Combine(Folder, $"postes-{distributor.Code}-{distributor.Date:yyyyMMdd}.bin");

    /// <summary>
    /// The poles of a distributor that <paramref name="keep"/> accepts. The first time, its PONNOT table is
    /// downloaded (from a few MB to some hundreds for the biggest ones) and kept until ANEEL publishes a newer base.
    /// </summary>
    public static async Task<List<Pole>> PolesAsync(Distributor distributor, Func<Pole, bool> keep, IProgress<PoleProgress>? progress,
        CancellationToken cancel)
    {
        var file = PolesFile(distributor);
        if (!File.Exists(file))
            await Task.Run(() => DownloadPoles(distributor, file, progress, cancel), cancel).ConfigureAwait(false);
        progress?.Report(new PoleProgress($"Separando os postes da {distributor.Name}..."));
        return await Task.Run(() => ReadPoles(file, keep, cancel), cancel).ConfigureAwait(false);
    }

    private static void DownloadPoles(Distributor distributor, string file, IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        using var gdb = RemoteGdb.Open(string.Format(CultureInfo.InvariantCulture, Download, distributor.Id), cancel);
        var size = gdb.CompressedSize("PONNOT");
        var start = gdb.Fetched;
        Directory.CreateDirectory(Folder);
        var temp = file + ".tmp";
        var count = 0;
        using (var stream = gdb.OpenTable("PONNOT"))
        using (var writer = new BinaryWriter(File.Create(temp)))
        {
            var table = new GdbTableReader(stream);
            var shape = table.Fields.First(f => f.Type == GdbFieldType.Geometry);
            var clock = Stopwatch.StartNew();
            while (table.Next() is { } row)
            {
                if (clock.ElapsedMilliseconds > 300)
                {
                    clock.Restart();
                    cancel.ThrowIfCancellationRequested();
                    var fraction = Math.Clamp((double)(gdb.Fetched - start) / Math.Max(1, size), 0, 1);
                    progress?.Report(new PoleProgress(
                        $"Baixando os postes da {distributor.Name} da ANEEL (só na primeira vez): {(gdb.Fetched - start) / 1e6:0} de {size / 1e6:0} MB...", fraction));
                }
                if (Text(row, "TIP_PN") != "POS" || GdbTableReader.Point(shape, row[shape.Name] as byte[]) is not { } point)
                    continue;
                writer.Write(Text(row, "COD_ID"));
                writer.Write(point.Latitude);
                writer.Write(point.Longitude);
                writer.Write(int.TryParse(Text(row, "MUN"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var city) ? city : 0);
                writer.Write(Text(row, "ESTR"));
                writer.Write(Text(row, "MAT"));
                writer.Write(Text(row, "ALT"));
                writer.Write(Text(row, "ESF"));
                count++;
            }
        }
        if (count == 0)
        {
            File.Delete(temp);
            throw new AppException($"A base da {distributor.Name} na ANEEL não tem nenhum poste cadastrado.");
        }
        // The older bases of the same distributor are not needed any more.
        foreach (var old in Directory.EnumerateFiles(Folder, $"postes-{distributor.Code}-*.bin"))
            TryDelete(old);
        File.Move(temp, file, overwrite: true);
    }

    private static string Text(Dictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var value) ? value switch
        {
            string text => text.Trim(),
            double number => number.ToString(CultureInfo.InvariantCulture),
            _ => string.Empty,
        } : string.Empty;

    private static List<Pole> ReadPoles(string file, Func<Pole, bool> keep, CancellationToken cancel)
    {
        var poles = new List<Pole>();
        using var reader = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16));
        var length = reader.BaseStream.Length;
        var read = 0;
        while (reader.BaseStream.Position < length)
        {
            var pole = new Pole(reader.ReadString(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadInt32(),
                reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());
            if (keep(pole))
                poles.Add(pole);
            if (++read % 100_000 == 0)
                cancel.ThrowIfCancellationRequested();
        }
        return poles;
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Não foi possível apagar {0}: {1}", file, e.Message);
        }
    }

    // ---- The base, read in pieces --------------------------------------------------------------

    /// <summary>A zipped file geodatabase on a server that answers byte ranges: only the tables asked for are downloaded.</summary>
    private sealed class RemoteGdb : IDisposable
    {
        private readonly RangeStream _stream;
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, string> _tables;

        private RemoteGdb(RangeStream stream)
        {
            _stream = stream;
            _zip = new ZipArchive(stream, ZipArchiveMode.Read);
            _tables = Catalog();
        }

        public static RemoteGdb Open(string url, CancellationToken cancel)
        {
            var stream = new RangeStream(Http, url, cancel);
            try
            {
                return new RemoteGdb(stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public long Fetched => _stream.Fetched;

        /// <summary>The names of the tables, from the catalog of the geodatabase (its table a00000001).</summary>
        private Dictionary<string, string> Catalog()
        {
            var table = Read(Entry("a00000001.gdbtable"));
            var offsets = GdbIndex.Offsets(Read(Entry("a00000001.gdbtablx")));
            var tables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var memory = new MemoryStream(table);
            var reader = new GdbTableReader(memory);
            for (var id = 1; id <= offsets.Length; id++)
            {
                if (offsets[id - 1] == 0)
                    continue;
                memory.Position = offsets[id - 1];
                if (reader.Next()?["Name"] is string name)
                    tables[name] = $"a{id:x8}.gdbtable";
            }
            return tables;
        }

        private ZipArchiveEntry Entry(string file) =>
            _zip.Entries.FirstOrDefault(e => e.Name.Equals(file, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"A base da ANEEL não tem o arquivo {file}.");

        private ZipArchiveEntry Table(string name) =>
            _tables.TryGetValue(name, out var file) ? Entry(file) : throw new InvalidDataException($"A base da ANEEL não tem a tabela {name}.");

        private static byte[] Read(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }

        public long CompressedSize(string table) => Table(table).CompressedLength;

        /// <summary>The table as it is unzipped, read from start to end.</summary>
        public Stream OpenTable(string name) => new BufferedStream(Table(name).Open(), 1 << 16);

        public void Dispose()
        {
            _zip.Dispose();
            _stream.Dispose();
        }
    }

    /// <summary>A file on a server, seen as a stream that can seek: what is read is asked for in pieces.</summary>
    private sealed class RangeStream : Stream
    {
        private const int Piece = 1 << 20;
        private readonly HttpClient _http;
        private readonly string _url;
        private readonly CancellationToken _cancel;
        private byte[] _buffer = [];
        private long _bufferAt = -1;
        private long _position;

        public RangeStream(HttpClient http, string url, CancellationToken cancel)
        {
            (_http, _url, _cancel) = (http, url, cancel);
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = _http.Send(request, cancel);
            response.EnsureSuccessStatusCode();
            Length = response.Content.Headers.ContentLength ?? throw new InvalidDataException("O servidor da ANEEL não disse o tamanho do arquivo.");
        }

        /// <summary>Bytes downloaded so far.</summary>
        public long Fetched { get; private set; }

        public override long Length { get; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= Length || buffer.Length == 0)
                return 0;
            if (_bufferAt < 0 || _position < _bufferAt || _position >= _bufferAt + _buffer.Length)
                Fill(_position, (int)Math.Min(Math.Max(buffer.Length, Piece), Length - _position));
            var available = (int)Math.Min(buffer.Length, _bufferAt + _buffer.Length - _position);
            _buffer.AsSpan((int)(_position - _bufferAt), available).CopyTo(buffer);
            _position += available;
            return available;
        }

        private void Fill(long from, int count)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, _url);
                    request.Headers.Range = new RangeHeaderValue(from, from + count - 1);
                    using var response = _http.Send(request, HttpCompletionOption.ResponseHeadersRead, _cancel);
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != System.Net.HttpStatusCode.PartialContent && from > 0)
                        throw new InvalidDataException("O servidor da ANEEL não manda o arquivo em pedaços.");
                    using var body = response.Content.ReadAsStream(_cancel);
                    var data = new byte[count];
                    body.ReadExactly(data);
                    (_buffer, _bufferAt) = (data, from);
                    Fetched += count;
                    return;
                }
                catch (Exception e) when (e is HttpRequestException or IOException && attempt < 3 && !_cancel.IsCancellationRequested)
                {
                    Trace.TraceWarning("Pedaço da base da ANEEL falhou ({0}), tentando de novo: {1}", attempt, e.Message);
                    Thread.Sleep(1000 * attempt);
                }
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Plane geometry on small areas, in meters around a point.</summary>
internal static class Geometry
{
    private const double MetersPerDegree = 111_320;

    /// <summary>Even-odd rule: a point in a hole is outside.</summary>
    public static bool Inside(IReadOnlyList<GeoPoint[]> rings, GeoPoint point)
    {
        var inside = false;
        foreach (var ring in rings)
        {
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var (a, b) = (ring[i], ring[j]);
                if ((a.Latitude > point.Latitude) != (b.Latitude > point.Latitude)
                    && point.Longitude < (b.Longitude - a.Longitude) * (point.Latitude - a.Latitude) / (b.Latitude - a.Latitude) + a.Longitude)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>Turns longitude and latitude into meters east and north of a reference, and back.</summary>
    internal readonly struct Plane(double latitude)
    {
        private readonly double _cos = Math.Cos(latitude * Math.PI / 180);

        public (double X, double Y) Meters(GeoPoint point) => (point.Longitude * MetersPerDegree * _cos, point.Latitude * MetersPerDegree);

        /// <summary>The place at <paramref name="x"/>, <paramref name="y"/> meters: the inverse of <see cref="Meters"/>.</summary>
        public GeoPoint Point(double x, double y) => new(y / MetersPerDegree, x / (MetersPerDegree * _cos));
    }
}
