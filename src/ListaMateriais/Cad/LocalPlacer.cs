using System.Globalization;
using System.Runtime.InteropServices;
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

    // Share of the lines on the streets in a right fit: 32 to 45% in real drawings, and up to 26% in false ones.
    private const double Sure = 0.28;
    private const double SureTurned = 0.35;

    [GeneratedRegex(@"^([A-Z][A-Z ]{2,40}?)\s*[-/]\s*([A-Z][A-Z ]{1,25})$")]
    private static partial Regex CityState();

    private static readonly HashSet<string> States =
    [
        "AC", "AL", "AP", "AM", "BA", "CE", "DF", "ES", "GO", "MA", "MT", "MS", "MG", "PA", "PB", "PR", "PE", "PI", "RJ", "RN", "RS", "RO", "RR", "SC", "SP", "SE", "TO",
        "ACRE", "ALAGOAS", "AMAPA", "AMAZONAS", "BAHIA", "CEARA", "DISTRITO FEDERAL", "ESPIRITO SANTO", "GOIAS", "MARANHAO", "MATO GROSSO", "MATO GROSSO DO SUL",
        "MINAS GERAIS", "PARA", "PARAIBA", "PARANA", "PERNAMBUCO", "PIAUI", "RIO DE JANEIRO", "RIO GRANDE DO NORTE", "RIO GRANDE DO SUL", "RONDONIA", "RORAIMA",
        "SANTA CATARINA", "SAO PAULO", "SERGIPE", "TOCANTINS",
    ];

    /// <summary>Where the cities written in the drawing are.</summary>
    public static async Task<List<(double Lat, double Lon)>> CityCentersAsync(CadDrawing drawing, NominatimGeocoder geocoder, CancellationToken cancel)
    {
        var centers = new List<(double Lat, double Lon)>();
        foreach (var (city, state) in WrittenCities(drawing))
        {
            if (await PlaceAsync(geocoder, [("city", city), ("state", state)], cancel).ConfigureAwait(false) is { } center)
                centers.Add(center);
        }
        return centers;
    }

    /// <summary>The first place of Brazil the map gives for a question; null when it has none.</summary>
    public static async Task<(double Lat, double Lon)?> PlaceAsync(NominatimGeocoder geocoder, IEnumerable<(string, string)> question, CancellationToken cancel)
    {
        var json = await geocoder.AskRawAsync("search", [.. question, ("countrycodes", "br"), ("format", "jsonv2"), ("limit", "1")], cancel).ConfigureAwait(false);
        try
        {
            return (JsonNode.Parse(json) as JsonArray)?.FirstOrDefault() is JsonObject first
                   && double.TryParse(first["lat"]?.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                   && double.TryParse(first["lon"]?.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                ? (lat, lon)
                : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>True when the drawing is in degrees: nearly all of it inside Brazil read that way, and no larger than a region.</summary>
    public static bool InDegrees(CadDrawing drawing)
    {
        var points = drawing.Model.SelectMany(e => e.Points).ToList();
        var inside = points.Where(p => p.X is >= -74 and <= -34 && p.Y is >= -34 and <= 6).ToList();
        return inside.Count > 0 && inside.Count * 10 >= points.Count * 9
               && inside.Max(p => p.X) - inside.Min(p => p.X) < 3 && inside.Max(p => p.Y) - inside.Min(p => p.Y) < 3;
    }

    /// <summary>The UTM zone that puts the drawing by its city, when the one chosen puts it far away; else the one chosen.</summary>
    public static int GuessZone(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers, IReadOnlyList<(double Lat, double Lon)> cities)
    {
        var kept = CadMapBuilder.OnTheMap(drawing, settings, layers).Kept;
        if (settings.Degrees || cities.Count == 0 || kept.Count == 0)
            return settings.Zone;
        var x = StreetAligner.Median(kept.Select(e => e.Points[0].X));
        var y = StreetAligner.Median(kept.Select(e => e.Points[0].Y));
        double Away(int zone) => cities.Min(c => StreetAligner.Kilometers(c, CadMapBuilder.ToLatLon(settings with { Zone = zone }, x, y)));
        if (Away(settings.Zone) < 150)
            return settings.Zone;
        var best = Enumerable.Range(17, 9).MinBy(Away);
        return Away(best) < 80 ? best : settings.Zone;
    }

    /// <summary>The "CITY - STATE" written in the drawing (the stamp, the title).</summary>
    public static List<(string City, string State)> WrittenCities(CadDrawing drawing) =>
        drawing.Model.Where(e => e.Kind == CadKind.Text).Select(e => e.Text)
            .Concat(drawing.Model.SelectMany(e => e.Attributes.Select(a => a.Value)))
            .Select(t => CityState().Match(string.Join(' ', AddressText.Plain(t).Split(' ', StringSplitOptions.RemoveEmptyEntries))))
            .Where(m => m.Success).Select(m => (City: m.Groups[1].Value.Trim(), State: m.Groups[2].Value.Trim()))
            .Where(c => States.Contains(c.State)) // "ALCA PRE-FORMADA" is no city
            .GroupBy(c => c).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(3).ToList();

    /// <summary>
    /// The unit (meters per drawing unit) the drawing is in: the one that makes its coordinates real UTM ones or, for a
    /// drawing without them, the one that gives it the size of a network project. The current one is kept when it fits.
    /// </summary>
    public static double GuessUnit(CadDrawing drawing, CadGeoSettings settings, ISet<string> layers, IReadOnlyList<double> units)
    {
        var points = drawing.Model.Where(e => layers.Contains(e.Layer) && e.Kind == CadKind.Path).SelectMany(e => e.Points)
            .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).ToList();
        if (settings.Degrees || points.Count == 0)
            return settings.UnitScale;
        double[] order = [settings.UnitScale, .. units.Where(u => u != settings.UnitScale)];

        // Northings under 6,000 km are no place in Brazil south of the equator, but are common in local drawings. A part of
        // the drawing is enough: the legend and the details, drawn elsewhere, often have more lines than the map.
        foreach (var unit in order)
        {
            var real = points.Count(p => p.X * unit is >= 100_000 and <= 900_000 && p.Y * unit is > 6_000_000 and < 10_000_000);
            if (real >= 2 && real * 20 >= points.Count)
                return unit;
        }
        // UTM north of the equator, or a drawing partly in UTM: what already lands on the map is left as it is.
        if (CadMapBuilder.OnTheMap(drawing, settings with { Place = null }, layers).Kept.Count * 2 > drawing.Model.Count(e => layers.Contains(e.Layer)))
            return settings.UnitScale;

        var reach = Reach([.. points.Select(p => (p.X, p.Y))]);
        if (reach <= 0 || reach * settings.UnitScale is >= 50 and <= 15_000)
            return settings.UnitScale;
        // The size nearest to a usual project's, some 1.5 km from the middle to the ends.
        return order.MinBy(unit => Math.Abs(Math.Log(reach * unit / 1500)));
    }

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
        // All its street names at once, in the whole city written in it or around the place given: where they agree needs
        // no coordinates at all.
        var middle = (X: StreetAligner.Median(points.Select(p => p.X)), Y: StreetAligner.Median(points.Select(p => p.Y)));
        if (StreetAligner.Labels(drawing, local, layers).Select(l => l.Name).Distinct().Count() >= 3)
        {
            foreach (var center in near is { } given ? [given] : await CityCentersAsync(drawing, geocoder, cancel).ConfigureAwait(false))
            {
                var there = local with { Place = new LocalPlace(center.Lat, center.Lon, 0), EastMeters = -middle.X, NorthMeters = -middle.Y };
                if (await StreetAligner.PlaceAsync(drawing, there, layers, geocoder, progress, cancel, null, center).ConfigureAwait(false) is not { } placed)
                    continue;
                var (lat, lon) = CadMapBuilder.ToLatLon(placed.Settings, middle.X / local.UnitScale, middle.Y / local.UnitScale);
                return await NearAsync(points, lat, lon, 4, cancel, 60).ConfigureAwait(false);
            }
        }
        if (near is { } point)
        {
            progress?.Report("Baixando as ruas da região...");
            return await NearAsync(points, point.Lat, point.Lon, HasNoCoordinates(drawing, settings with { Place = null }, layers) ? 180 : 4, cancel).ConfigureAwait(false);
        }

        var texts = drawing.Model.Where(e => e.Kind == CadKind.Text).Select(e => e.Text)
            .Concat(drawing.Model.SelectMany(e => e.Attributes.Select(a => a.Value)))
            .Select(t => string.Join(' ', AddressText.Plain(t).Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(t => t.Length > 0).Distinct().ToList();
        // The names written along the streets of the drawing, most often first; else any written in it.
        var names = StreetAligner.Labels(drawing, local, layers).GroupBy(l => l.Name).OrderByDescending(n => n.Count())
            .Select(n => n.Key).Take(6).ToList();
        if (names.Count == 0)
            names = [.. texts.Select(StreetAligner.StreetName).OfType<string>().Distinct().Take(6)];
        if (names.Count == 0)
            return null;
        var cities = WrittenCities(drawing);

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
        return best is { Place.Rotation: <= 5 or >= 355, OnStreets: >= Sure } or { OnStreets: >= SureTurned } ? best : null;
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
    private static async Task<LocalFit?> NearAsync(List<(double X, double Y)> drawn, double lat, double lon, int mostTurn, CancellationToken cancel,
        double? farthest = null)
    {
        var cos = Math.Cos(lat * Math.PI / 180);
        (double X, double Y) Local((double Lat, double Lon) p) => ((p.Lon - lon) * MetersPerDegree * cos, (p.Lat - lat) * MetersPerDegree);
        var reach = Reach(drawn);
        var cx = StreetAligner.Median(drawn.Select(p => p.X));
        var cy = StreetAligner.Median(drawn.Select(p => p.Y));
        // Close to the point first; then as far as the map gives at once, as the point may be at the other end of the work.
        double[] distances = farthest is { } only ? [only] : [.. new[] { reach + 500, 7500 - reach }.Where((d, i) => i == 0 || d > reach + 500)];
        foreach (var distance in distances)
        {
            var margin = (reach + distance) / MetersPerDegree;
            var roads = await StreetAligner.RoadsAsync(lat - margin, lon - margin / cos, lat + margin, lon + margin / cos, cancel).ConfigureAwait(false);
            if (roads.Count == 0)
                continue;
            var local = roads.Select(l => l.Select(Local).ToList()).ToList();
            // North up, as nearly all are, before any turn: among all turns, a dense town always has some false fit.
            foreach (var turn in mostTurn > 4 ? new[] { 4, mostTurn } : [mostTurn])
            {
                var fit = await Task.Run(() => Fit(drawn, lat, lon, local, local, distance, string.Empty, cancel, turn), cancel).ConfigureAwait(false);
                if (fit.OnStreets >= (turn > 4 ? SureTurned : Sure))
                    return fit;
            }
        }
        return new LocalFit(new LocalPlace(lat, lon, 0), -cx, -cy, double.NaN, string.Empty);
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
    /// <param name="mostTurn">The most it may be turned, in degrees: a drawing in UTM, even misplaced, has north up.</param>
    /// <param name="farthest">How far the middle of the drawing may land from the anchor.</param>
    internal static LocalFit Fit(List<(double X, double Y)> drawn, double anchorLat, double anchorLon, List<List<(double X, double Y)>> targetLines,
        List<List<(double X, double Y)>> all, double farthest, string name, CancellationToken cancel, int mostTurn = 180)
    {
        var cx = StreetAligner.Median(drawn.Select(p => p.X));
        var cy = StreetAligner.Median(drawn.Select(p => p.Y));
        var centered = drawn.Select(p => (X: p.X - cx, Y: p.Y - cy)).ToList();
        var index = new RoadIndex(all);
        {
            // Coarse: for each turn, the shifts many points of the drawing agree on. In a dense town many wrong ones get as
            // many votes as the right one, so each is then measured against the streets, loosely: a degree off is already
            // tens of meters at the ends of the drawing.
            var sample = Every(centered, 200);
            var rough = Every(centered, 250);
            var targets = Every(Densify(targetLines, 20), mostTurn <= 4 ? 40_000 : 8000);
            const double cell = 30;
            double Score(List<(double X, double Y)> points, double cap, double angle, double x, double y)
            {
                var (c, s) = (Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
                var sum = 0.0;
                foreach (var (px, py) in points)
                    sum += Math.Min(index.Nearest(px * c - py * s + x, px * s + py * c + y), cap);
                return sum / points.Count;
            }
            // Every 2 degrees, and closer around north up, as most drawings are.
            var angles = Enumerable.Range(0, 180).Select(a => a * 2.0).Concat(Enumerable.Range(-8, 17).Select(a => (a * 0.5 + 360) % 360)).Distinct()
                .Where(a => Math.Min(a, 360 - a) <= mostTurn).ToList();
            var options = new ParallelOptions { CancellationToken = cancel };
            var found = new List<(double Score, double Angle, double X, double Y)>[angles.Count];
            Parallel.For(0, angles.Count, options, n =>
            {
                var angle = angles[n];
                var (c, s) = (Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
                var votes = new Dictionary<long, int>();
                foreach (var (px, py) in sample)
                {
                    var (rx, ry) = (px * c - py * s, px * s + py * c);
                    foreach (var (tx, ty) in targets)
                    {
                        var (x, y) = (tx - rx, ty - ry);
                        if (x * x + y * y > farthest * farthest)
                            continue;
                        var key = ((long)Math.Floor(x / cell) << 32) ^ (uint)(int)Math.Floor(y / cell);
                        CollectionsMarshal.GetValueRefOrAddDefault(votes, key, out _)++;
                    }
                }
                found[n] = [.. votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).Take(60)
                    .Select(v => (X: ((v.Key >> 32) + 0.5) * cell, Y: ((int)(uint)v.Key + 0.5) * cell))
                    .Select(v => (Score(rough, 40, angle, v.X, v.Y), angle, v.X, v.Y)).OrderBy(v => v.Item1).Take(3)];
            });

            // Fine: the best few, turned and moved bit by bit onto all the streets of the map.
            var scored = Every(centered, 1500);
            var some = Every(centered, 400);
            (double Score, double Angle, double X, double Y) Refine((double Score, double Angle, double X, double Y) from, List<(double X, double Y)> points,
                double cap, (double Angle, double Step, int Span)[] steps)
            {
                var (_, a, x, y) = from;
                var score = Score(points, cap, a, x, y);
                foreach (var (angleStep, step, span) in steps)
                {
                    for (var round = 0; round < 4; round++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var (ca, cx0, cy0, moved) = (a, x, y, false);
                        for (var k = -2; k <= 2; k++)
                        {
                            for (var i = -span; i <= span; i++)
                            {
                                for (var j = -span; j <= span; j++)
                                {
                                    var (na, nx, ny) = (ca + k * angleStep, cx0 + i * step, cy0 + j * step);
                                    var ns = Score(points, cap, na, nx, ny);
                                    if (ns < score)
                                        (a, x, y, score, moved) = (na, nx, ny, ns, true);
                                }
                            }
                        }
                        if (!moved)
                            break;
                    }
                }
                return (score, a, x, y);
            }
            var bestFit = found.SelectMany(f => f).OrderBy(f => f.Score).Take(48).AsParallel().WithCancellation(cancel)
                .Select(f => Refine(f, some, 25, [(0.5, 10, 3), (0.2, 4, 3)])).OrderBy(f => f.Score).Take(8).ToList().AsParallel().WithCancellation(cancel)
                .Select(f => Refine(f, scored, 15, [(0.2, 3, 4), (0.1, 1, 3), (0.05, 0.25, 3)])).MinBy(f => f.Score);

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
