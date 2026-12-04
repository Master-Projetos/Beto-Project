using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ListaMateriais.Kmz;

namespace ListaMateriais.Cad;

/// <summary>Where a drawing without coordinates was found on the map.</summary>
/// <param name="EastMeters">Shift of the drawing's (0, 0) from the place, in meters.</param>
/// <param name="OnStreets">Share of the drawing's lines that ended up within a few meters of a street of the map.</param>
/// <param name="Street">The street it was found by.</param>
internal sealed record LocalFit(LocalPlace Place, double EastMeters, double NorthMeters, double OnStreets, string Street);

/// <summary>
/// Finds where a drawing with no real coordinates belongs (one drawn to scale, but near the origin): the street and city
/// written in it (in the stamp, usually) are looked up on OpenStreetMap, and the drawing is turned and moved until its
/// lines sit on the streets of the map there.
/// </summary>
internal static partial class LocalPlacer
{
    private const double MetersPerDegree = 111_320;

    [GeneratedRegex(@"^([A-Z][A-Z ]{2,40}?)\s*[-/]\s*([A-Z][A-Z ]{1,25})$")]
    private static partial Regex CityState();

    /// <summary>True when nothing of the drawing can be a real UTM coordinate: it was drawn near the origin.</summary>
    public static bool HasNoCoordinates(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers) =>
        !settings.Degrees && settings.Place is null && drawing.Model.Any(e => layers.Contains(e.Layer) && e.Points.Count > 0)
        && CadMapBuilder.OnTheMap(drawing, settings, layers).Kept.Count == 0;

    /// <summary>The place, or null when the drawing names no street the map has, or its lines fit none.</summary>
    /// <exception cref="HttpRequestException">No internet.</exception>
    /// <exception cref="GeocoderRefusedException">The map service refuses to answer.</exception>
    /// <param name="near">A point near the work given by the user (from Google Maps), for a drawing whose streets the map lacks.</param>
    public static async Task<LocalFit?> FindAsync(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers, NominatimGeocoder geocoder,
        IProgress<string>? progress, CancellationToken cancel, (double Lat, double Lon)? near = null)
    {
        var local = settings with { Place = new LocalPlace(0, 0, 0), EastMeters = 0, NorthMeters = 0 };
        var points = DrawingPoints(drawing, local, layers);
        if (points.Count < 50)
            return null;
        if (near is { } point)
        {
            progress?.Report("Baixando as ruas da região...");
            return await NearAsync(points, point.Lat, point.Lon, cancel).ConfigureAwait(false);
        }

        var texts = drawing.Model.Where(e => e.Kind == CadKind.Text).Select(e => e.Text)
            .Concat(drawing.Model.SelectMany(e => e.Attributes.Select(a => a.Value)))
            .Select(t => string.Join(' ', AddressText.Plain(t).Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(t => t.Length > 0).Distinct().ToList();
        var names = texts.Select(StreetAligner.StreetName).OfType<string>().Distinct().Take(6).ToList();
        if (names.Count == 0)
            return null;
        var cities = texts.Select(t => CityState().Match(t)).Where(m => m.Success)
            .Select(m => (City: m.Groups[1].Value.Trim(), State: m.Groups[2].Value.Trim())).Distinct().Take(3).ToList();

        LocalFit? best = null;
        foreach (var name in names)
        {
            progress?.Report($"Procurando \"{name}\" no mapa...");
            var street = await StreetAsync(geocoder, name, cities, texts, cancel).ConfigureAwait(false);
            if (street.Count == 0)
                continue;
            progress?.Report("Baixando as ruas da região...");
            var fit = await FitAsync(points, street, name, cancel).ConfigureAwait(false);
            if (fit is not null && (best is null || fit.OnStreets > best.OnStreets))
                best = fit;
            if (best is { OnStreets: >= 0.35 })
                break;
        }
        return best is { OnStreets: >= 0.15 } ? best : null;
    }

    /// <summary>Points every 2 m along the lines of the drawing, in meters of the drawing.</summary>
    private static List<(double X, double Y)> DrawingPoints(CadDrawing drawing, CadGeoSettings local, ISet<string> layers)
    {
        var points = new List<(double X, double Y)>();
        var step = 2.0 / local.UnitScale;
        foreach (var entity in CadMapBuilder.OnTheMap(drawing, local, layers).Kept)
        {
            if (entity.Kind != CadKind.Path || entity.Points.Count < 2)
                continue;
            for (var i = 1; i < entity.Points.Count; i++)
            {
                var (a, b) = (entity.Points[i - 1], entity.Points[i]);
                var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                var steps = Math.Min(2000, Math.Max(1, (int)(length / step)));
                for (var s = 0; s < steps; s++)
                    points.Add(((a.X + (b.X - a.X) * s / steps) * local.UnitScale, (a.Y + (b.Y - a.Y) * s / steps) * local.UnitScale));
            }
        }
        return points;
    }

    private static async Task<List<List<(double Lat, double Lon)>>> StreetAsync(NominatimGeocoder geocoder, string name,
        List<(string City, string State)> cities, List<string> texts, CancellationToken cancel)
    {
        var lines = new List<List<(double Lat, double Lon)>>();
        foreach (var (city, state) in cities)
        {
            var json = await geocoder.AskRawAsync("search", [("street", name), ("city", city), ("state", state), ("countrycodes", "br"),
                ("format", "jsonv2"), ("polygon_geojson", "1"), ("limit", "10")], cancel).ConfigureAwait(false);
            lines.AddRange(Highways(json, _ => true));
            if (lines.Count > 0)
                return lines;
        }
        // No "City - State" in the drawing: any street of that name whose city is written somewhere in it.
        var written = texts.ToHashSet();
        var words = texts.SelectMany(t => t.Split(' ', '-', '/')).Where(w => w.Length >= 4).ToHashSet();
        var any = await geocoder.AskRawAsync("search", [("q", name), ("countrycodes", "br"), ("format", "jsonv2"), ("polygon_geojson", "1"),
            ("addressdetails", "1"), ("limit", "40")], cancel).ConfigureAwait(false);
        return Highways(any, result =>
        {
            var address = result["address"] as JsonObject;
            var city = (address?["city"] ?? address?["town"] ?? address?["municipality"] ?? address?["village"])?.GetValue<string>();
            if (city is null)
                return false;
            var plain = AddressText.Plain(city);
            return written.Contains(plain) || written.Any(t => t.Contains(plain, StringComparison.Ordinal)) || words.Contains(plain);
        });
    }

    private static List<List<(double Lat, double Lon)>> Highways(string json, Func<JsonObject, bool> keep)
    {
        var lines = new List<List<(double Lat, double Lon)>>();
        try
        {
            foreach (var result in (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>())
            {
                if (result["category"]?.GetValue<string>() == "highway" && result["geojson"] is JsonObject shape && keep(result))
                    lines.AddRange(StreetAligner.Lines(shape).Where(l => l.Count >= 2));
            }
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            System.Diagnostics.Trace.TraceWarning("Resposta inesperada do mapa: {0}", e.Message);
        }
        // Results of the same name far apart (another town): only those near the first.
        if (lines.Count == 0)
            return lines;
        var (lat0, lon0) = lines[0][0];
        return [.. lines.Where(l => Math.Abs(l[0].Lat - lat0) < 0.1 && Math.Abs(l[0].Lon - lon0) < 0.1)];
    }

    private static async Task<LocalFit?> FitAsync(List<(double X, double Y)> drawn, List<List<(double Lat, double Lon)>> street, string name,
        CancellationToken cancel)
    {
        var anchorLat = street.SelectMany(l => l).Average(p => p.Lat);
        var anchorLon = street.SelectMany(l => l).Average(p => p.Lon);
        var cos = Math.Cos(anchorLat * Math.PI / 180);
        (double X, double Y) Local((double Lat, double Lon) p) => ((p.Lon - anchorLon) * MetersPerDegree * cos, (p.Lat - anchorLat) * MetersPerDegree);
        var reach = Reach(drawn);
        var streetLocal = street.Select(l => l.Select(Local).ToList()).ToList();
        var streetReach = streetLocal.SelectMany(l => l).Max(p => Math.Sqrt(p.X * p.X + p.Y * p.Y));
        var margin = (reach + streetReach + 300) / MetersPerDegree;
        var roads = await StreetAligner.RoadsAsync(anchorLat - margin, anchorLon - margin / cos, anchorLat + margin, anchorLon + margin / cos, cancel)
            .ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        List<List<(double X, double Y)>> all = [.. streetLocal, .. roads.Select(l => l.Select(Local).ToList())];
        return await Task.Run(() => Fit(drawn, anchorLat, anchorLon, streetLocal, all, double.MaxValue, name, cancel), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Around a point the user gave: the drawing is turned and moved onto the streets of the map there. When the map has
    /// no streets there (or cannot be reached), the middle of the drawing goes on the point, unturned.
    /// </summary>
    private static async Task<LocalFit?> NearAsync(List<(double X, double Y)> drawn, double lat, double lon, CancellationToken cancel)
    {
        var cos = Math.Cos(lat * Math.PI / 180);
        (double X, double Y) Local((double Lat, double Lon) p) => ((p.Lon - lon) * MetersPerDegree * cos, (p.Lat - lat) * MetersPerDegree);
        var reach = Reach(drawn);
        var margin = (reach + 500) / MetersPerDegree;
        var roads = await StreetAligner.RoadsAsync(lat - margin, lon - margin / cos, lat + margin, lon + margin / cos, cancel).ConfigureAwait(false);
        var cx = StreetAligner.Median(drawn.Select(p => p.X));
        var cy = StreetAligner.Median(drawn.Select(p => p.Y));
        var plain = new LocalFit(new LocalPlace(lat, lon, 0), -cx, -cy, double.NaN, string.Empty);
        if (roads.Count == 0)
            return plain;
        var local = roads.Select(l => l.Select(Local).ToList()).ToList();
        var fit = await Task.Run(() => Fit(drawn, lat, lon, local, local, reach + 500, string.Empty, cancel), cancel).ConfigureAwait(false);
        return fit is { OnStreets: >= 0.15 } ? fit : plain;
    }

    /// <summary>How far the drawing reaches from its middle, in meters.</summary>
    private static double Reach(List<(double X, double Y)> drawn)
    {
        var cx = StreetAligner.Median(drawn.Select(p => p.X));
        var cy = StreetAligner.Median(drawn.Select(p => p.Y));
        return drawn.Select(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy))).Order().ElementAt(drawn.Count * 98 / 100);
    }

    /// <param name="targets">Street lines the drawing should land on (the named street, or every street near the point).</param>
    /// <param name="all">Every street line, to score the fit.</param>
    /// <param name="farthest">How far the middle of the drawing may land from the anchor.</param>
    internal static LocalFit Fit(List<(double X, double Y)> drawn, double anchorLat, double anchorLon, List<List<(double X, double Y)>> targetLines,
        List<List<(double X, double Y)>> all, double farthest, string name, CancellationToken cancel)
    {
        var cx = StreetAligner.Median(drawn.Select(p => p.X));
        var cy = StreetAligner.Median(drawn.Select(p => p.Y));
        var centered = drawn.Select(p => (X: p.X - cx, Y: p.Y - cy)).ToList();
        var index = new RoadIndex(all);
        {
            // Coarse: for each turn, the shift most points of the drawing agree on to land on the named street.
            var sample = Every(centered, 200);
            var targets = Every(Densify(targetLines, 20), 2500);
            var candidates = new List<(int Votes, double Angle, double X, double Y)>();
            const double cell = 30;
            for (var angle = 0; angle < 360; angle += 2)
            {
                var (c, s) = (Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
                var votes = new Dictionary<long, int>();
                foreach (var (px, py) in sample)
                {
                    var (rx, ry) = (px * c - py * s, px * s + py * c);
                    foreach (var (tx, ty) in targets)
                    {
                        var key = ((long)Math.Floor((tx - rx) / cell) << 32) ^ (uint)(int)Math.Floor((ty - ry) / cell);
                        votes[key] = votes.GetValueOrDefault(key) + 1;
                    }
                }
                foreach (var (key, count) in votes.OrderByDescending(v => v.Value).Take(2))
                {
                    var (x, y) = (((key >> 32) + 0.5) * cell, ((int)(uint)key + 0.5) * cell);
                    if (Math.Sqrt(x * x + y * y) <= farthest)
                        candidates.Add((count, angle, x, y));
                }
            }
            cancel.ThrowIfCancellationRequested();

            // Fine: the best few, turned and moved bit by bit onto all the streets of the map.
            var scored = Every(centered, 1500);
            double Score(double angle, double x, double y)
            {
                var (c, s) = (Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
                var sum = 0.0;
                foreach (var (px, py) in scored)
                    sum += Math.Min(index.Nearest(px * c - py * s + x, px * s + py * c + y), 15);
                return sum;
            }
            (double Angle, double X, double Y, double Score) bestFit = (0, 0, 0, double.MaxValue);
            foreach (var (_, angle0, x0, y0) in candidates.OrderByDescending(c => c.Votes).Take(8))
            {
                cancel.ThrowIfCancellationRequested();
                var (a, x, y, score) = (angle0, x0, y0, Score(angle0, x0, y0));
                foreach (var (angleStep, step, span) in new[] { (1.0, 10.0, 5), (0.5, 3.0, 4), (0.1, 1.0, 3), (0.05, 0.25, 3) })
                {
                    for (var round = 0; round < 3; round++)
                    {
                        var moved = false;
                        for (var k = -2; k <= 2; k++)
                        {
                            for (var i = -span; i <= span; i++)
                            {
                                for (var j = -span; j <= span; j++)
                                {
                                    var (na, nx, ny) = (a + k * angleStep, x + i * step, y + j * step);
                                    var ns = Score(na, nx, ny);
                                    if (ns < score)
                                        (a, x, y, score, moved) = (na, nx, ny, ns, true);
                                }
                            }
                        }
                        if (!moved)
                            break;
                    }
                }
                if (score < bestFit.Score)
                    bestFit = (a, x, y, score);
            }

            var (bc, bs) = (Math.Cos(bestFit.Angle * Math.PI / 180), Math.Sin(bestFit.Angle * Math.PI / 180));
            var close = scored.Count(p => index.Nearest(p.X * bc - p.Y * bs + bestFit.X, p.X * bs + p.Y * bc + bestFit.Y) <= 4);
            // The drawing's (0, 0) goes where its middle, turned, lands less the middle turned.
            var east = bestFit.X - (cx * bc - cy * bs);
            var north = bestFit.Y - (cx * bs + cy * bc);
            var angleNorm = ((bestFit.Angle % 360) + 360) % 360;
            return new LocalFit(new LocalPlace(anchorLat, anchorLon, angleNorm), east, north, (double)close / scored.Count, name);
        }
    }

    internal static List<(double X, double Y)> Densify(List<List<(double X, double Y)>> lines, double step)
    {
        var points = new List<(double, double)>();
        foreach (var line in lines)
        {
            for (var i = 1; i < line.Count; i++)
            {
                var (a, b) = (line[i - 1], line[i]);
                var n = Math.Max(1, (int)(Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)) / step));
                for (var s = 0; s < n; s++)
                    points.Add((a.X + (b.X - a.X) * s / n, a.Y + (b.Y - a.Y) * s / n));
            }
        }
        return points;
    }

    private static List<T> Every<T>(List<T> items, int most) =>
        items.Count <= most ? items : [.. Enumerable.Range(0, most).Select(i => items[(int)((long)i * items.Count / most)])];
}

/// <summary>Street lines in meters, indexed by 25 m cells for the distance from a point to the nearest one (up to some 75 m).</summary>
internal sealed class RoadIndex
{
    private const double Cell = 25;
    private readonly Dictionary<(int, int), List<((double X, double Y) A, (double X, double Y) B)>> _grid = [];

    public RoadIndex(IEnumerable<List<(double X, double Y)>> lines)
    {
        foreach (var line in lines)
        {
            for (var k = 1; k < line.Count; k++)
            {
                var (a, b) = (line[k - 1], line[k]);
                var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                var steps = Math.Max(1, (int)Math.Ceiling(length / Cell));
                var cells = new HashSet<(int, int)>();
                for (var s = 0; s <= steps; s++)
                {
                    var (x, y) = (a.X + (b.X - a.X) * s / steps, a.Y + (b.Y - a.Y) * s / steps);
                    for (var i = -1; i <= 1; i++)
                        for (var j = -1; j <= 1; j++)
                            cells.Add(((int)Math.Floor(x / Cell) + i, (int)Math.Floor(y / Cell) + j));
                }
                foreach (var key in cells)
                {
                    if (!_grid.TryGetValue(key, out var list))
                        _grid[key] = list = [];
                    list.Add((a, b));
                }
            }
        }
    }

    /// <summary>Distance to the nearest street line; <see cref="double.MaxValue"/> when none is within about 25 m.</summary>
    public double Nearest(double x, double y)
    {
        if (!_grid.TryGetValue(((int)Math.Floor(x / Cell), (int)Math.Floor(y / Cell)), out var list))
            return double.MaxValue;
        var best = double.MaxValue;
        foreach (var (a, b) in list)
            best = Math.Min(best, StreetAligner.ToSegment(x, y, a, b));
        return best;
    }
}
