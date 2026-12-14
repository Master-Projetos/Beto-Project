using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>
/// Poles found, the distributors they came from, and those that may serve a corner of the place too: the
/// areas ANEEL publishes are rough at the borders, and the bases of the big distributors are huge, so these
/// are only searched when the user asks.
/// </summary>
/// <param name="Keep">Which poles of a distributor belong to the place.</param>
internal sealed record FoundPoles(List<Pole> Poles, List<Distributor> From, List<Distributor> Others, Func<Pole, bool> Keep)
{
    /// <summary>Adds the poles of one of <see cref="Others"/>.</summary>
    public async Task AddAsync(Distributor distributor, IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        Poles.AddRange(await Aneel.PolesAsync(distributor, Keep, progress, cancel).ConfigureAwait(false));
        From.Add(distributor);
        Others.Remove(distributor);
    }
}

/// <summary>Finds which distributors serve a place and brings their poles there.</summary>
internal static class PoleFinder
{
    /// <summary>Every pole of a municipality, from every distributor that serves part of it.</summary>
    public static async Task<FoundPoles> InCityAsync(City city, IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        progress?.Report(new PoleProgress($"Procurando quem distribui energia em {city}..."));
        var distributors = await Aneel.DistributorsAsync(cancel).ConfigureAwait(false);
        var border = await Ibge.BorderAsync(city, cancel).ConfigureAwait(false);
        if (border.Count == 0)
            throw new AppException($"O IBGE não mandou o contorno de {city}. Tente de novo mais tarde.");
        var areas = await Aneel.AreasAsync(distributors, progress, cancel).ConfigureAwait(false);

        // Points spread over the municipality: a distributor serving a part of it has some of them.
        var samples = Inside(border);
        var (serving, others) = Serving(distributors, areas, samples, sure: 0.3, maybe: 0.03);
        if (serving.Count == 0)
            throw new AppException($"Nenhuma distribuidora da ANEEL tem {city} na sua área. Confira o nome da cidade.");
        return await FetchAsync(serving, others, p => p.City == city.Code, progress, cancel).ConfigureAwait(false);
    }

    /// <summary>The poles within <paramref name="margin"/> meters of the cable (up to twice that, counted by cells).</summary>
    public static async Task<FoundPoles> AroundAsync(IReadOnlyList<IReadOnlyList<GeoPoint>> cable, double margin,
        IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        progress?.Report(new PoleProgress("Procurando quem distribui energia onde o cabo passa..."));
        var distributors = await Aneel.DistributorsAsync(cancel).ConfigureAwait(false);
        var areas = await Aneel.AreasAsync(distributors, progress, cancel).ConfigureAwait(false);
        var corners = cable.SelectMany(l => l).ToList();
        var samples = corners.Where((_, i) => i % Math.Max(1, corners.Count / 300) == 0).ToList();
        var (serving, others) = Serving(distributors, areas, samples, sure: 0.2, maybe: 0);
        if (serving.Count == 0)
            throw new AppException("Nenhuma distribuidora da ANEEL atende o lugar por onde o cabo passa. Confira se o KMZ está no lugar certo do mapa.");

        var near = Corridor(cable, margin);
        return await FetchAsync(serving, others, near, progress, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a pole is near the cable: the cells of <paramref name="margin"/> meters the cable crosses, and those
    /// around them. A box around a long cable would take a whole region (a road of 300 km, half a million poles).
    /// </summary>
    internal static Func<Pole, bool> Corridor(IReadOnlyList<IReadOnlyList<GeoPoint>> cable, double margin)
    {
        var plane = new Geometry.Plane(cable.SelectMany(l => l).Average(p => p.Latitude));
        (long, long) Cell(GeoPoint p)
        {
            var (x, y) = plane.Meters(p);
            return ((long)Math.Floor(x / margin), (long)Math.Floor(y / margin));
        }
        var cells = new HashSet<(long, long)>();
        foreach (var line in cable)
        {
            for (var i = 0; i < line.Count; i++)
            {
                cells.Add(Cell(line[i]));
                if (i == 0)
                    continue;
                // Along the segment, every half cell.
                var (ax, ay) = plane.Meters(line[i - 1]);
                var (bx, by) = plane.Meters(line[i]);
                var steps = (int)Math.Ceiling(Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)) / (margin / 2));
                for (var k = 1; k < steps; k++)
                    cells.Add(((long)Math.Floor((ax + (bx - ax) * k / steps) / margin), (long)Math.Floor((ay + (by - ay) * k / steps) / margin)));
            }
        }
        return pole =>
        {
            var (cx, cy) = Cell(pole.Point);
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (cells.Contains((cx + dx, cy + dy)))
                    return true;
            }
            return false;
        };
    }

    private static async Task<FoundPoles> FetchAsync(List<Distributor> serving, List<Distributor> others, Func<Pole, bool> keep,
        IProgress<PoleProgress>? progress, CancellationToken cancel)
    {
        var found = new FoundPoles([], [], others, keep);
        foreach (var distributor in serving)
            await found.AddAsync(distributor, progress, cancel).ConfigureAwait(false);
        return found;
    }

    /// <summary>
    /// The distributors whose area has the place: the one with most of it, and those with at least
    /// <paramref name="sure"/> of it; then, apart, those with more than <paramref name="maybe"/>.
    /// </summary>
    internal static (List<Distributor> Serving, List<Distributor> Others) Serving(IReadOnlyList<Distributor> distributors,
        IReadOnlyList<Aneel.Area> areas, IReadOnlyList<GeoPoint> samples, double sure, double maybe)
    {
        var byCode = distributors.ToDictionary(d => d.Code);
        var shares = areas.Where(a => byCode.ContainsKey(a.Code))
            .Select(a => (Distributor: byCode[a.Code], Share: (double)samples.Count(a.Contains) / Math.Max(1, samples.Count)))
            .Where(x => x.Share > 0)
            .OrderByDescending(x => x.Share)
            .ToList();
        var serving = shares.Where((x, i) => i == 0 || x.Share >= sure).Select(x => x.Distributor).ToList();
        return (serving, [.. shares.Where(x => !serving.Contains(x.Distributor) && x.Share > maybe).Select(x => x.Distributor)]);
    }

    /// <summary>Points on a grid over the area, those inside it; its middle when it is too small for the grid.</summary>
    internal static List<GeoPoint> Inside(IReadOnlyList<GeoPoint[]> rings)
    {
        var all = rings.SelectMany(r => r).ToList();
        var (south, north) = (all.Min(p => p.Latitude), all.Max(p => p.Latitude));
        var (west, east) = (all.Min(p => p.Longitude), all.Max(p => p.Longitude));
        const int steps = 24;
        var inside = new List<GeoPoint>();
        for (var i = 0; i < steps; i++)
        for (var k = 0; k < steps; k++)
        {
            var point = new GeoPoint(south + (north - south) * (i + 0.5) / steps, west + (east - west) * (k + 0.5) / steps);
            if (Geometry.Inside(rings, point))
                inside.Add(point);
        }
        if (inside.Count == 0)
            inside.Add(new GeoPoint(all.Average(p => p.Latitude), all.Average(p => p.Longitude)));
        return inside;
    }
}
