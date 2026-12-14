using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ListaMateriais.Kmz;

namespace ListaMateriais.Cad;

/// <summary>A street name written in the drawing, where it lands on the map with the current settings.</summary>
internal sealed record StreetLabel(string Name, double Latitude, double Longitude);

/// <summary>How far the drawing must move to sit on the streets it names.</summary>
/// <param name="Streets">How many different streets agreed.</param>
/// <param name="Labels">How many street names ended up on their street.</param>
/// <param name="MedianMeters">Typical distance left between a name and its street.</param>
/// <param name="Snapped">True when the lines of the drawing were fitted onto the streets of the map, to the meter.</param>
internal sealed record StreetFit(double EastMeters, double NorthMeters, int Streets, int Labels, double MedianMeters, bool Snapped = false);

/// <summary>
/// Puts a drawing on its streets: the names of the streets written in it are looked up on OpenStreetMap, and the
/// whole drawing is moved by the shift that brings most names onto the street they name. Works for any drawing whose
/// coordinates are near the right place (a few kilometers), whatever datum or survey error put it off.
/// </summary>
internal static partial class StreetAligner
{
    private const double MetersPerDegree = 111_320;

    /// <summary>The farthest a drawing is looked for from where its coordinates put it.</summary>
    public const double SearchMeters = 4000;

    private static readonly Dictionary<string, List<List<(double Lat, double Lon)>>> Fetched = [];
    private static readonly Lock Sync = new();

    [GeneratedRegex(@"^(RUA|R|AV|AVENIDA|TRAVESSA|TV|TRAV|ESTRADA|ESTR|EST|ALAMEDA|AL|PRACA|PCA|RODOVIA|ROD|VIELA|LARGO)\.?\s+(.+)$")]
    private static partial Regex StreetPattern();

    [GeneratedRegex(@"\\[A-Za-z][^;\\]*;|[{}]|\\P")]
    private static partial Regex MTextCodes();

    /// <summary>The text of a label as a street name ("Rua José da Silva"), or null when it does not name a street.</summary>
    public static string? StreetName(string text)
    {
        var plain = MTextCodes().Replace(text, " ");
        plain = string.Join(' ', AddressText.Plain(plain).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var match = StreetPattern().Match(plain);
        if (!match.Success)
            return null;
        var rest = match.Groups[2].Value.Trim();
        // "Rua 8" or "Rua A" are names too common to place a drawing by; a real name has letters.
        if (rest.Count(char.IsLetter) < 4 || rest.StartsWith("PROJ", StringComparison.Ordinal) || rest.StartsWith("SEM ", StringComparison.Ordinal))
            return null;
        var kind = match.Groups[1].Value switch
        {
            "R" or "RUA" => "Rua",
            "AV" or "AVENIDA" => "Avenida",
            "TV" or "TRAV" or "TRAVESSA" => "Travessa",
            "ESTRADA" or "ESTR" or "EST" => "Estrada",
            "AL" or "ALAMEDA" => "Alameda",
            "PRACA" or "PCA" => "Praça",
            "RODOVIA" or "ROD" => "Rodovia",
            "VIELA" => "Viela",
            _ => "Largo",
        };
        return $"{kind} {rest}";
    }

    /// <summary>Points along the lines of the drawing (curbs, lots, network), where they land with these settings.</summary>
    public static List<(double Lat, double Lon)> LinePoints(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers)
    {
        var points = new List<(double, double)>();
        var step = 2.0 / settings.UnitScale;
        foreach (var entity in CadMapBuilder.OnTheMap(drawing, settings, layers).Kept)
        {
            if (entity.Kind != CadKind.Path || entity.Points.Count < 2)
                continue;
            for (var i = 1; i < entity.Points.Count; i++)
            {
                var (a, b) = (entity.Points[i - 1], entity.Points[i]);
                var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                var steps = Math.Min(500, Math.Max(1, (int)(length / step)));
                for (var s = 0; s < steps; s++)
                {
                    var (lat, lon) = CadMapBuilder.ToLatLon(settings, a.X + (b.X - a.X) * s / steps, a.Y + (b.Y - a.Y) * s / steps);
                    if (double.IsFinite(lat) && double.IsFinite(lon))
                        points.Add((lat, lon));
                }
            }
        }
        // Enough for a fit; more only slows it down.
        if (points.Count > 60_000)
        {
            var keep = points.Count / 60_000 + 1;
            points = [.. points.Where((_, i) => i % keep == 0)];
        }
        return points;
    }

    /// <summary>
    /// Fine tuning after the names: the lines of the drawing (curbs, lots, the network itself) run along the streets,
    /// on both sides, so the shift that puts the most of them close to the street lines, within some 40 m, is the exact
    /// one. Names are written beside the street, which leaves them a few meters off; the lines are not.
    /// </summary>
    public static StreetFit Snap(StreetFit fit, IReadOnlyList<(double Lat, double Lon)> lines, IReadOnlyList<List<(double Lat, double Lon)>> roads)
    {
        if (lines.Count == 0 || roads.Count == 0)
            return fit;
        var lat0 = Median(lines.Select(p => p.Lat));
        var lon0 = Median(lines.Select(p => p.Lon));
        var cos = Math.Cos(lat0 * Math.PI / 180);
        (double X, double Y) Local(double lat, double lon) => ((lon - lon0) * MetersPerDegree * cos, (lat - lat0) * MetersPerDegree);
        var segments = roads
            .SelectMany(line => line.Zip(line.Skip(1), (a, b) => (Local(a.Lat, a.Lon), Local(b.Lat, b.Lon)))).ToList();

        // Only the points near a street once moved by the names: lines across the blocks say nothing.
        const double near = 40;
        var grid = new Dictionary<(int, int), List<((double X, double Y) A, (double X, double Y) B)>>();
        const double cell = 25;
        foreach (var (a, b) in segments)
        {
            var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            var steps = Math.Max(1, (int)Math.Ceiling(length / cell));
            var cells = new HashSet<(int, int)>();
            for (var s = 0; s <= steps; s++)
            {
                var (x, y) = (a.X + (b.X - a.X) * s / steps, a.Y + (b.Y - a.Y) * s / steps);
                for (var i = -3; i <= 3; i++)
                    for (var j = -3; j <= 3; j++)
                        cells.Add(((int)Math.Floor(x / cell) + i, (int)Math.Floor(y / cell) + j));
            }
            foreach (var key in cells)
            {
                if (!grid.TryGetValue(key, out var list))
                    grid[key] = list = [];
                list.Add((a, b));
            }
        }
        var points = lines.Select(p => Local(p.Lat, p.Lon)).Select(p => (X: p.X + fit.EastMeters, Y: p.Y + fit.NorthMeters))
            .Where(p => Nearest(p.X, p.Y) <= near).ToList();
        if (points.Count < 200)
            return fit;
        if (points.Count > 15_000)
        {
            var keep = points.Count / 15_000 + 1;
            points = [.. points.Where((_, i) => i % keep == 0)];
        }

        // A point counts fully on the street line and less as it goes away, up to 12 m: curbs on both sides pull
        // equally, so the street lands between them.
        double Score(double dx, double dy) => points.Sum(p => Math.Min(Nearest(p.X + dx, p.Y + dy), 12));
        var (bx, by, bs) = (0.0, 0.0, Score(0, 0));
        foreach (var step in new[] { 4.0, 1.0, 0.25 })
        {
            var (cx, cy) = (bx, by);
            for (var i = -8; i <= 8; i++)
            {
                for (var j = -8; j <= 8; j++)
                {
                    var s = Score(cx + i * step, cy + j * step);
                    if (s < bs)
                        (bx, by, bs) = (cx + i * step, cy + j * step, s);
                }
            }
        }
        return fit with { EastMeters = fit.EastMeters + bx, NorthMeters = fit.NorthMeters + by, Snapped = true };

        double Nearest(double x, double y)
        {
            if (!grid.TryGetValue(((int)Math.Floor(x / cell), (int)Math.Floor(y / cell)), out var list))
                return double.MaxValue;
            var best = double.MaxValue;
            foreach (var (a, b) in list)
                best = Math.Min(best, ToSegment(x, y, a, b));
            return best;
        }
    }

    /// <summary>The street names written in the drawing, where they land with these settings.</summary>
    public static List<StreetLabel> Labels(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers)
    {
        var labels = new List<StreetLabel>();
        foreach (var entity in CadMapBuilder.OnTheMap(drawing, settings, layers).Kept)
        {
            if (entity.Kind != CadKind.Text || entity.Points.Count != 1 || StreetName(entity.Text) is not { } name)
                continue;
            var (lat, lon) = CadMapBuilder.ToLatLon(settings, entity.Points[0].X, entity.Points[0].Y);
            if (double.IsFinite(lat) && double.IsFinite(lon))
                labels.Add(new StreetLabel(name, lat, lon));
        }
        return labels;
    }

    /// <summary>
    /// Looks the streets up and finds the shift; null when the drawing names too few streets, they are not on the map,
    /// or they do not agree on one shift.
    /// </summary>
    /// <exception cref="HttpRequestException">No internet.</exception>
    /// <exception cref="GeocoderRefusedException">The map service refuses to answer.</exception>
    /// <param name="cities">Centers of the cities written in the drawing: where its streets are looked for when they are not where it is drawn.</param>
    /// <param name="near">A place given by the user, which is then the only one looked at.</param>
    public static async Task<StreetFit?> FindAsync(IReadOnlyList<StreetLabel> labels, IReadOnlyList<(double Lat, double Lon)> lines,
        NominatimGeocoder geocoder, IProgress<string>? progress, CancellationToken cancel,
        IReadOnlyList<(double Lat, double Lon)>? cities = null, (double Lat, double Lon)? near = null)
    {
        StreetFit? fit = null;
        var streets = new Dictionary<string, List<List<(double Lat, double Lon)>>>();
        if (labels.Count > 0 && near is null)
            fit = await ByNamesAsync(labels, streets, geocoder, progress, cancel).ConfigureAwait(false);
        // Drawn kilometers away from its streets, in another town even.
        if (fit is null && labels.Count > 0)
        {
            foreach (var center in near is { } given ? [given] : cities ?? [])
            {
                progress?.Report("Procurando as ruas na cidade do desenho...");
                fit = await AroundAsync(labels, center, geocoder, progress, cancel).ConfigureAwait(false);
                if (fit is not null)
                    break;
            }
        }
        // Not where it should be: fitting it onto the streets that happen to be there would only hide that.
        if (fit is null && (near is not null
                            || lines.Count > 0 && cities is { Count: > 0 } && cities.All(c => Kilometers(c, lines[lines.Count / 2]) > 10)))
            return null;

        // Then every street of the map around the drawing, to fit its lines onto them; this also checks a drawing
        // without street names, within some 40 m of where it is.
        var start = fit ?? new StreetFit(0, 0, 0, 0, double.NaN);
        if (lines.Count > 0)
        {
            progress?.Report("Baixando as ruas da região...");
            var roads = await RoadsAsync(lines, start, cancel).ConfigureAwait(false);
            if (roads.Count == 0)
                roads = [.. streets.Values.SelectMany(s => s)];
            var snapped = Snap(start, lines, roads);
            if (snapped.Snapped)
                return snapped;
        }
        return fit;
    }

    /// <summary>
    /// Finds the shift of a drawing and gives the settings that apply it. The shift is found in meters to the true north
    /// and the settings move along the UTM grid, which leans a little: over 40 km the two are some 200 m apart.
    /// </summary>
    public static async Task<(CadGeoSettings Settings, StreetFit Fit)?> PlaceAsync(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers,
        NominatimGeocoder geocoder, IProgress<string>? progress, CancellationToken cancel,
        IReadOnlyList<(double Lat, double Lon)>? cities = null, (double Lat, double Lon)? near = null)
    {
        var (labels, lines) = await Task.Run(() => (Labels(drawing, settings, layers), LinePoints(drawing, settings, layers)), cancel).ConfigureAwait(false);
        var fit = await FindAsync(labels, lines, geocoder, progress, cancel, cities, near).ConfigureAwait(false);
        if (fit is null)
            return null;
        var moved = Moved(settings, drawing, layers, fit);
        if (Math.Abs(fit.EastMeters) + Math.Abs(fit.NorthMeters) < 500)
            return (moved, fit);
        // Moved far, the grid leans differently there too: fitted once more where it landed.
        var there = await Task.Run(() => LinePoints(drawing, moved, layers), cancel).ConfigureAwait(false);
        var still = new StreetFit(0, 0, 0, 0, double.NaN);
        var again = there.Count == 0 ? still : Snap(still, there, await RoadsAsync(there, still, cancel).ConfigureAwait(false));
        return (Moved(moved, drawing, layers, again), fit with { Snapped = again.Snapped });
    }

    /// <summary>The settings that put the middle of the drawing where the shift, in meters to the true east and north, takes it.</summary>
    internal static CadGeoSettings Moved(CadGeoSettings settings, CadDrawing drawing, ISet<string> layers, StreetFit fit)
    {
        var kept = CadMapBuilder.OnTheMap(drawing, settings, layers).Kept;
        if (kept.Count == 0)
            return settings;
        var x = Median(kept.Select(e => e.Points[0].X));
        var y = Median(kept.Select(e => e.Points[0].Y));
        var (lat, lon) = CadMapBuilder.ToLatLon(settings, x, y);
        var cos = Math.Cos(lat * Math.PI / 180);
        var (toLat, toLon) = (lat + fit.NorthMeters / MetersPerDegree, lon + fit.EastMeters / (MetersPerDegree * cos));
        for (var i = 0; i < 8; i++)
        {
            var (atLat, atLon) = CadMapBuilder.ToLatLon(settings, x, y);
            settings = settings with
            {
                EastMeters = settings.EastMeters + (toLon - atLon) * MetersPerDegree * cos,
                NorthMeters = settings.NorthMeters + (toLat - atLat) * MetersPerDegree,
            };
        }
        return settings;
    }

    internal static double Kilometers((double Lat, double Lon) a, (double Lat, double Lon) b)
    {
        var (dy, dx) = (a.Lat - b.Lat, (a.Lon - b.Lon) * Math.Cos(a.Lat * Math.PI / 180));
        return Math.Sqrt(dx * dx + dy * dy) * MetersPerDegree / 1000;
    }

    /// <summary>The shift that puts the drawing on its streets around a place, however far it is drawn from there.</summary>
    private static async Task<StreetFit?> AroundAsync(IReadOnlyList<StreetLabel> labels, (double Lat, double Lon) center,
        NominatimGeocoder geocoder, IProgress<string>? progress, CancellationToken cancel)
    {
        // Only the streets with a word of the names, in the whole town and around it: a large one has too many to get all.
        const double half = 0.2;
        var names = labels.GroupBy(l => l.Name).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(60).ToList();
        var words = names.Select(KeyWord).OfType<string>().Distinct().ToList();
        if (words.Count == 0)
            return null;
        var roads = await AskRoadsAsync(string.Create(CultureInfo.InvariantCulture,
            $"[out:json][timeout:60];way[\"highway\"][\"name\"~\"{string.Join('|', words)}\",i]({center.Lat - half:0.####},{center.Lon - half:0.####},{center.Lat + half:0.####},{center.Lon + half:0.####});out geom;"),
            cancel).ConfigureAwait(false);
        var streets = new Dictionary<string, List<List<(double Lat, double Lon)>>>();
        if (roads.Count == 0)
        {
            // No Overpass server answered: each street by its name in that town, as the map search finds it.
            await NamedStreetsAsync(labels, streets, geocoder, center.Lat, center.Lon, progress, cancel).ConfigureAwait(false);
            return Solve(labels, streets, double.MaxValue);
        }
        foreach (var name in names)
        {
            var found = roads.Where(r => SameStreet(name, r.Name)).Select(r => r.Line).ToList();
            if (found.Count > 0)
                streets[name] = found;
        }
        return Solve(labels, streets, double.MaxValue);
    }

    /// <summary>The longest word of a street name as a pattern for the map, where it may have accents.</summary>
    private static string? KeyWord(string name)
    {
        var word = name.Split([' ', '.', ',', '-'], StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(AddressText.Plain)
            .Where(w => w.Length >= 4 && w.All(char.IsAsciiLetter) && !Titles.ContainsValue(w)).MaxBy(w => w.Length);
        return word is null ? null : string.Concat(word.Select(c => "AEIOUC".Contains(c, StringComparison.Ordinal) ? ".{1,2}" : c.ToString()));
    }

    private static readonly Dictionary<string, string> Titles = new()
    {
        ["DR"] = "DOUTOR", ["DRA"] = "DOUTORA", ["GEN"] = "GENERAL", ["GAL"] = "GENERAL", ["CEL"] = "CORONEL", ["CAP"] = "CAPITAO", ["PROF"] = "PROFESSOR",
        ["PROFA"] = "PROFESSORA", ["PE"] = "PADRE", ["STA"] = "SANTA", ["STO"] = "SANTO", ["ENG"] = "ENGENHEIRO", ["PRES"] = "PRESIDENTE", ["VER"] = "VEREADOR",
    };

    /// <summary>
    /// True when both names are the same street as drawings and the map write it: "Rua Miguel A. Cardoso" and "Rua Miguel
    /// Alves Cardoso", one word more or less, or one letter off in a word.
    /// </summary>
    internal static bool SameStreet(string a, string b)
    {
        var (x, y) = (Words(a), Words(b));
        if (x.Count > y.Count)
            (x, y) = (y, x);
        if (x.Count == 0 || y.Count - x.Count > 1 || x.Count == 1 && y.Count > 1)
            return false;
        var at = 0;
        foreach (var word in y)
        {
            if (at < x.Count && SameWord(x[at], word))
                at++;
        }
        return at == x.Count;

        static List<string> Words(string name) =>
            [.. AddressText.Plain(name).Split([' ', '.', ',', '-'], StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Where(w => w is not ("DE" or "DA" or "DO" or "DAS" or "DOS" or "E")).Select(w => Titles.GetValueOrDefault(w, w))];

        static bool SameWord(string a, string b)
        {
            if (a == b)
                return true;
            if (a.Length == 1 || b.Length == 1)
                return a[0] == b[0];
            if (Math.Min(a.Length, b.Length) < 5 || Math.Abs(a.Length - b.Length) > 1)
                return false;
            var start = 0;
            while (start < Math.Min(a.Length, b.Length) && a[start] == b[start])
                start++;
            var (ra, rb) = (a[start..], b[start..]);
            return a.Length == b.Length ? ra[1..] == rb[1..] : a.Length > b.Length ? ra[1..] == rb : ra == rb[1..];
        }
    }

    private static async Task<StreetFit?> ByNamesAsync(IReadOnlyList<StreetLabel> labels, Dictionary<string, List<List<(double Lat, double Lon)>>> streets,
        NominatimGeocoder geocoder, IProgress<string>? progress, CancellationToken cancel)
    {
        await NamedStreetsAsync(labels, streets, geocoder, Median(labels.Select(l => l.Latitude)), Median(labels.Select(l => l.Longitude)),
            progress, cancel).ConfigureAwait(false);
        return Solve(labels, streets, SearchMeters);
    }

    /// <summary>The streets written most often in the drawing, each by its name in the town around a point.</summary>
    private static async Task NamedStreetsAsync(IReadOnlyList<StreetLabel> labels, Dictionary<string, List<List<(double Lat, double Lon)>>> streets,
        NominatimGeocoder geocoder, double centerLat, double centerLon, IProgress<string>? progress, CancellationToken cancel)
    {
        var (city, state) = await PlaceAsync(geocoder, centerLat, centerLon, cancel).ConfigureAwait(false);

        // The names written most often first: they are the streets the drawing is about.
        var names = labels.GroupBy(l => l.Name).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(25).ToList();
        for (var i = 0; i < names.Count; i++)
        {
            progress?.Report($"Procurando as ruas no mapa... {i + 1} de {names.Count}");
            var found = await StreetAsync(geocoder, names[i], city, state, centerLat, centerLon, cancel).ConfigureAwait(false);
            if (found.Count > 0)
                streets[names[i]] = found;
        }
    }

    private static readonly string[] Overpass =
    [
        "https://overpass-api.de/api/interpreter", "https://overpass.private.coffee/api/interpreter",
        "https://overpass.kumi.systems/api/interpreter",
    ];

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            // A busy server takes some 50 s to answer for a whole neighborhood.
            Timeout = TimeSpan.FromSeconds(75),
        };
        http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("ListaMateriais-Geocoder", Updater.Current.ToString()));
        return http;
    }

    /// <summary>Every street, road and path of OpenStreetMap around the drawing; empty when no server answers.</summary>
    private static async Task<List<List<(double Lat, double Lon)>>> RoadsAsync(IReadOnlyList<(double Lat, double Lon)> lines, StreetFit shift,
        CancellationToken cancel)
    {
        var cos = Math.Cos(lines[0].Lat * Math.PI / 180);
        var dLat = shift.NorthMeters / MetersPerDegree;
        var dLon = shift.EastMeters / (MetersPerDegree * cos);
        var lats = lines.Select(p => p.Lat + dLat).Order().ToList();
        var lons = lines.Select(p => p.Lon + dLon).Order().ToList();
        // The bulk of the drawing, a little wider; stray far lines would ask for half a state.
        var margin = 150 / MetersPerDegree;
        var (south, north) = (lats[lats.Count / 200] - margin, lats[lats.Count - 1 - lats.Count / 200] + margin);
        var (west, east) = (lons[lons.Count / 200] - margin / cos, lons[lons.Count - 1 - lons.Count / 200] + margin / cos);
        return await RoadsAsync(south, west, north, east, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Every street, road and path of OpenStreetMap in the box; empty when no server answers. From the map tiles of
    /// OpenFreeMap, which are quick; from Overpass when they cannot be had.
    /// </summary>
    internal static async Task<List<List<(double Lat, double Lon)>>> RoadsAsync(double south, double west, double north, double east,
        CancellationToken cancel)
    {
        if (north - south > 0.15 || east - west > 0.15)
            return [];
        lock (Sync)
        {
            var known = Boxes.FirstOrDefault(b => b.South <= south && b.West <= west && b.North >= north && b.East >= east).Roads;
            if (known is not null)
                return [.. known.Where(r => r.Any(p => p.Lat >= south && p.Lat <= north && p.Lon >= west && p.Lon <= east))];
        }
        var roads = await StreetTiles.RoadsAsync(south, west, north, east, cancel).ConfigureAwait(false);
        if (roads is not { Count: > 0 })
        {
            var query = string.Create(CultureInfo.InvariantCulture,
                $"[out:json][timeout:60];way[\"highway\"]({south:0.######},{west:0.######},{north:0.######},{east:0.######});out geom;");
            roads = [.. (await AskRoadsAsync(query, cancel).ConfigureAwait(false)).Select(r => r.Line)];
        }
        if (roads.Count > 0)
        {
            lock (Sync)
            {
                if (Boxes.Count >= 8)
                    Boxes.RemoveAt(0);
                Boxes.Add((south, west, north, east, roads));
            }
        }
        return roads;
    }

    // The boxes already downloaded: trying again, or fitting after finding, asks for the same streets.
    private static readonly List<(double South, double West, double North, double East, List<List<(double Lat, double Lon)>> Roads)> Boxes = [];

    private static async Task<List<(string Name, List<(double Lat, double Lon)> Line)>> AskRoadsAsync(string query, CancellationToken cancel)
    {
        // Streets change little: an answer is kept for a month, as the servers are slow and often full.
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ListaMateriais", "ruas",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query)))[..32] + ".json");
        try
        {
            if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(30)
                && Roads(await File.ReadAllTextAsync(file, cancel).ConfigureAwait(false)) is { Count: > 0 } kept)
                return kept;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException
                                      or FormatException or NullReferenceException)
        {
            Trace.TraceWarning("Ruas guardadas ilegíveis: {0}", e.Message);
        }
        var clock = Stopwatch.StartNew();
        // The public servers are often full for a moment and ask to be tried again after a pause.
        for (var attempt = 0; attempt < Overpass.Length * 4 && clock.Elapsed < TimeSpan.FromSeconds(90); attempt++)
        {
            if (attempt > 0 && attempt % Overpass.Length == 0)
                await Task.Delay(TimeSpan.FromSeconds(attempt / Overpass.Length * 4), cancel).ConfigureAwait(false);
            var server = Overpass[attempt % Overpass.Length];
            try
            {
                using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("data", query)]);
                using var response = await Http.PostAsync(new Uri(server), content, cancel).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;
                var answer = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
                var roads = Roads(answer);
                if (roads.Count > 0)
                {
                    Keep(file, answer);
                    return roads;
                }
            }
            catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException
                                          or FormatException or NullReferenceException
                                          || e is TaskCanceledException && !cancel.IsCancellationRequested)
            {
                Trace.TraceWarning("Servidor de ruas {0} falhou: {1}", server, e.Message);
            }
        }
        return [];

        static List<(string Name, List<(double Lat, double Lon)> Line)> Roads(string answer)
        {
            var json = JsonNode.Parse(answer);
            var roads = new List<(string Name, List<(double Lat, double Lon)> Line)>();
            // A server that gave up halfway says so in a remark, with part of the streets.
            if (json?["remark"] is not null)
                return roads;
            foreach (var way in (json?["elements"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var road = (way["geometry"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(p => (p["lat"]!.GetValue<double>(), p["lon"]!.GetValue<double>())).ToList();
                if (road.Count >= 2)
                    roads.Add((way["tags"]?["name"]?.GetValue<string>() ?? string.Empty, road));
            }
            return roads;
        }

        static void Keep(string file, string answer)
        {
            try
            {
                var folder = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                foreach (var old in folder.GetFiles("*.json").Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(30)))
                    old.Delete();
                File.WriteAllText(file, answer);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Ruas não guardadas: {0}", e.Message);
            }
        }
    }

    /// <summary>
    /// The shift, in meters, that puts the most labels on the street they name. Every point of a street, less every
    /// label of that street, is a possible shift; the one most streets agree on is then refined meter by meter.
    /// </summary>
    public static StreetFit? Solve(IReadOnlyList<StreetLabel> labels, IReadOnlyDictionary<string, List<List<(double Lat, double Lon)>>> streets,
        double searchMeters)
    {
        var used = labels.Where(l => streets.ContainsKey(l.Name)).ToList();
        if (used.Count < 3 || used.Select(l => l.Name).Distinct().Count() < 2)
            return null;
        var lat0 = Median(used.Select(l => l.Latitude));
        var lon0 = Median(used.Select(l => l.Longitude));
        var cos = Math.Cos(lat0 * Math.PI / 180);
        (double X, double Y) Local(double lat, double lon) => ((lon - lon0) * MetersPerDegree * cos, (lat - lat0) * MetersPerDegree);

        var points = used.Select(l => Local(l.Latitude, l.Longitude)).ToList();
        var segments = streets.ToDictionary(s => s.Key, s => s.Value
            .SelectMany(line => line.Zip(line.Skip(1), (a, b) => (Local(a.Lat, a.Lon), Local(b.Lat, b.Lon))))
            .ToList());

        // Coarse: vote in 50 m cells, one vote per street name and cell, so a long street cannot outvote the rest.
        const double cell = 50;
        var votes = new Dictionary<(int, int), List<string>>();
        var far = searchMeters > SearchMeters;
        for (var i = 0; i < used.Count; i++)
        {
            var seen = new HashSet<(int, int)>();
            foreach (var (a, b) in segments[used[i].Name])
            {
                var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                var steps = Math.Max(1, (int)Math.Ceiling(length / 10));
                for (var s = 0; s <= steps; s++)
                {
                    var dx = a.X + (b.X - a.X) * s / steps - points[i].X;
                    var dy = a.Y + (b.Y - a.Y) * s / steps - points[i].Y;
                    if (dx * dx + dy * dy > searchMeters * searchMeters)
                        continue;
                    var key = ((int)Math.Floor(dx / cell), (int)Math.Floor(dy / cell));
                    if (seen.Add(key))
                    {
                        if (!votes.TryGetValue(key, out var names))
                            votes[key] = names = [];
                        names.Add(used[i].Name);
                    }
                }
            }
        }
        if (votes.Count == 0)
            return null;

        // Several cells may tie; each is refined and the best fit kept.
        var ranked = votes.Select(v => (v.Key, Names: v.Value.Distinct().Count(), Labels: v.Value.Count)).ToList();
        var top = ranked.Max(v => v.Names);
        StreetFit? best = null;
        var bestScore = double.MaxValue;
        var seeds = ranked.Where(v => v.Names >= Math.Max(2, top - 1)).OrderByDescending(v => v.Names).ThenByDescending(v => v.Labels).Take(far ? 60 : 12)
            .Select(v => ((v.Key.Item1 + 0.5) * cell, (v.Key.Item2 + 0.5) * cell)).ToList();
        // Where the drawing already is: it stays unless a shift is clearly better.
        var stayScore = Score(0, 0);
        foreach (var (sx, sy) in seeds)
        {
            var (x, y) = Refine(sx, sy);
            var score = Score(x, y);
            if (score < bestScore)
            {
                bestScore = score;
                best = Fit(x, y);
            }
        }
        if (best is null || stayScore <= bestScore * 1.25 && Fit(0, 0).Labels >= 3)
            best = Fit(0, 0);
        // Anywhere in a town, two streets can be made to fit by chance: three must agree, with most of the names.
        if (far)
            return best.Streets >= 3 && best.Labels * 2 > used.Count ? best : null;
        return best is { Streets: >= 2, Labels: >= 3, MedianMeters: <= 30 } ? best : null;

        (double X, double Y) Refine(double x, double y)
        {
            foreach (var step in new[] { 10.0, 2.0, 0.5 })
            {
                var (bx, by, bs) = (x, y, Score(x, y));
                for (var i = -8; i <= 8; i++)
                {
                    for (var j = -8; j <= 8; j++)
                    {
                        var s = Score(x + i * step, y + j * step);
                        if (s < bs)
                            (bx, by, bs) = (x + i * step, y + j * step, s);
                    }
                }
                (x, y) = (bx, by);
            }
            return (x, y);
        }

        double[] Distances(double x, double y)
        {
            var result = new double[used.Count];
            for (var i = 0; i < used.Count; i++)
            {
                var (px, py) = (points[i].X + x, points[i].Y + y);
                var nearest = double.MaxValue;
                foreach (var (a, b) in segments[used[i].Name])
                    nearest = Math.Min(nearest, ToSegment(px, py, a, b));
                result[i] = nearest;
            }
            return result;
        }

        // Each label counts up to 60 m away: a name written far off its street, or a street of the same name
        // elsewhere, cannot pull the drawing.
        double Score(double x, double y) => Distances(x, y).Sum(d => Math.Min(d, 60));

        StreetFit Fit(double x, double y)
        {
            var distances = Distances(x, y);
            var close = Enumerable.Range(0, used.Count).Where(i => distances[i] <= (far ? 55 : 40)).ToList();
            return new StreetFit(x, y, close.Select(i => used[i].Name).Distinct().Count(), close.Count, Median(distances));
        }
    }

    internal static double ToSegment(double px, double py, (double X, double Y) a, (double X, double Y) b)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / length, 0, 1);
        var (ex, ey) = (a.X + t * dx - px, a.Y + t * dy - py);
        return Math.Sqrt(ex * ex + ey * ey);
    }

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    /// <summary>The city and state at a point, to look the streets up in the right place.</summary>
    private static async Task<(string? City, string? State)> PlaceAsync(NominatimGeocoder geocoder, double lat, double lon, CancellationToken cancel)
    {
        var json = await geocoder.AskRawAsync("reverse", [
            ("lat", lat.ToString("0.000000", CultureInfo.InvariantCulture)), ("lon", lon.ToString("0.000000", CultureInfo.InvariantCulture)),
            ("zoom", "10"), ("format", "jsonv2"), ("addressdetails", "1"),
        ], cancel).ConfigureAwait(false);
        var address = (JsonNode.Parse(json) as JsonObject)?["address"] as JsonObject;
        var city = address?["city"] ?? address?["town"] ?? address?["municipality"] ?? address?["village"];
        return (city?.GetValue<string>(), address?["state"]?.GetValue<string>());
    }

    /// <summary>The lines of the streets of that name near the drawing; empty when the map does not have it.</summary>
    private static async Task<List<List<(double Lat, double Lon)>>> StreetAsync(NominatimGeocoder geocoder, string name, string? city, string? state,
        double lat, double lon, CancellationToken cancel)
    {
        var key = string.Join('|', name, city, state);
        lock (Sync)
        {
            if (Fetched.TryGetValue(key, out var known))
                return known;
        }
        IEnumerable<(string, string)> where = city is null
            ? [("q", name)]
            : [("street", name), ("city", city), .. state is null ? Array.Empty<(string, string)>() : [("state", state)]];
        var json = await geocoder.AskRawAsync("search", [.. where, ("countrycodes", "br"), ("format", "jsonv2"),
            ("polygon_geojson", "1"), ("limit", "10")], cancel).ConfigureAwait(false);
        var lines = new List<List<(double Lat, double Lon)>>();
        try
        {
            foreach (var result in (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>())
            {
                if (result["category"]?.GetValue<string>() != "highway" || result["geojson"] is not JsonObject shape)
                    continue;
                foreach (var line in Lines(shape))
                {
                    // A street of the same name in a town nearby is not the one.
                    if (line.Any(p => Math.Abs(p.Lat - lat) * MetersPerDegree < 15_000 && Math.Abs(p.Lon - lon) * MetersPerDegree < 15_000))
                        lines.Add(line);
                }
            }
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            Trace.TraceWarning("Resposta inesperada do mapa para {0}: {1}", name, e.Message);
        }
        lock (Sync)
            Fetched[key] = lines;
        return lines;
    }

    internal static IEnumerable<List<(double Lat, double Lon)>> Lines(JsonObject shape)
    {
        var coordinates = shape["coordinates"];
        return shape["type"]?.GetValue<string>() switch
        {
            "LineString" => [Line(coordinates)],
            "MultiLineString" or "Polygon" => (coordinates as JsonArray ?? []).Select(Line),
            "MultiPolygon" => (coordinates as JsonArray ?? []).OfType<JsonArray>().SelectMany(p => p.Select(Line)),
            _ => [],
        };
    }

    private static List<(double Lat, double Lon)> Line(JsonNode? node) =>
        [.. (node as JsonArray ?? []).OfType<JsonArray>().Where(p => p.Count >= 2)
            .Select(p => (p[1]!.GetValue<double>(), p[0]!.GetValue<double>()))];
}
