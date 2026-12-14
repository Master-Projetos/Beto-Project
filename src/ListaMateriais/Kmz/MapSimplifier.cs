namespace ListaMateriais.Kmz;

/// <summary>How much of the detail goes away.</summary>
internal enum SimplifyLevel { Little, Medium, Lots }

/// <summary>
/// Drawings of the original map the user decides on together: the cables of one folder and one thickness,
/// or the points or areas of one folder name and color.
/// </summary>
/// <param name="Width">Thickness of the cables on the original map; 0 for points and areas.</param>
/// <param name="ColorName">Plain name of the original color of points and areas ("vermelho"); empty for cables.</param>
/// <param name="Features">Positions in <see cref="MapContent.Features"/>.</param>
internal sealed record MapGroup(FeatureKind Kind, string Folder, double Width, string ColorName, IReadOnlyList<int> Features, string SuggestedName)
{
    /// <summary>The groups of a map, the cables first.</summary>
    public static List<MapGroup> Of(MapContent content)
    {
        var groups = content.Features.Select((feature, index) => (Feature: feature, Index: index))
            .GroupBy(x => x.Feature.Kind == FeatureKind.Line
                    ? (x.Feature.Kind, x.Feature.Folder, x.Feature.Width, Color: string.Empty)
                    : (x.Feature.Kind, Folder: x.Feature.Folder.Split(" / ")[^1], Width: 0, Color: MapColors.NameOf(x.Feature.Color)),
                x => x.Index)
            .Select(g => new MapGroup(g.Key.Kind, g.Key.Folder, g.Key.Width, g.Key.Color, [.. g], string.Empty))
            .OrderBy(g => g.Kind == FeatureKind.Line ? 0 : 1)
            .ToList();
        // A name used by more than one thickness (or color) needs it to tell them apart.
        string Plain(MapGroup g) => Suggest(g.Kind, g.Folder, g.ColorName, withColor: false);
        var widths = groups.Where(g => g.Kind == FeatureKind.Line).ToLookup(Plain, g => g.Width);
        return [.. groups.Select(g => g with
        {
            SuggestedName = g.Kind != FeatureKind.Line
                ? Suggest(g.Kind, g.Folder, g.ColorName, groups.Count(o => o.Kind == g.Kind && o.Folder == g.Folder) > 1)
                : widths[Plain(g)].Distinct().Count() > 1 ? $"{Plain(g)} (espessura {g.Width:0.##})" : Plain(g),
        })];
    }

    /// <summary>A name a child can read: the folder, tidied up, or "Linhas vermelhas" when there is no folder.</summary>
    internal static string Suggest(FeatureKind kind, string folder, string colorName, bool withColor)
    {
        var last = folder.Split(" / ").LastOrDefault(part => part.Length > 0);
        if (last is not null && Tidy(last) is { Length: > 0 } name)
            return withColor && colorName.Length > 0 ? $"{name} ({colorName})" : name;
        var noun = kind switch { FeatureKind.Point => "Pontos", FeatureKind.Line => "Cabos", _ => "Áreas" };
        return colorName.Length == 0 ? noun : $"{noun} {MapColors.Plural(colorName, feminine: kind != FeatureKind.Point)}";
    }

    /// <summary>Underscores to spaces, file extensions off, and SHOUTING turned into a normal sentence.</summary>
    internal static string Tidy(string text)
    {
        var name = text.Trim();
        if (name.EndsWith(".kml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".kmz", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        name = string.Join(' ', name.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Any(char.IsLetter) && !name.Any(char.IsLower))
            name = char.ToUpperInvariant(name[0]) + name[1..].ToLowerInvariant();
        return name;
    }
}

/// <summary>What the user decided for one drawing: the name it has in the legend, empty to stay out of it, and its color.</summary>
internal sealed record FeatureChoice(string Name, Color Color);

/// <summary>A point of the simple map; <paramref name="Count"/> original points were joined into it.</summary>
internal sealed record SimplePlace(GeoPoint Point, int Count);

/// <summary>One entry of the legend: everything drawn in one color under one name.</summary>
internal sealed record SimpleLayer(string Name, Color Color, IReadOnlyList<SimplePlace> Points,
    IReadOnlyList<IReadOnlyList<GeoPoint>> Lines, IReadOnlyList<IReadOnlyList<GeoPoint>> Areas)
{
    /// <summary>What the legend shows next to the name: the kind the layer has most of.</summary>
    public FeatureKind Main =>
        Lines.Count >= Points.Count && Lines.Count >= Areas.Count ? FeatureKind.Line
        : Areas.Count > Points.Count ? FeatureKind.Area : FeatureKind.Point;
}

/// <param name="LineWidth">Thickness of the lines on the map, in pixels.</param>
/// <param name="Outline">Draws a dark edge around each line, so a light color stands out on light ground too.</param>
internal sealed record SimpleMap(string Title, IReadOnlyList<SimpleLayer> Layers, double LineWidth = 6, bool Outline = false)
{
    /// <summary>What is written above the entries of the legend; empty for nothing.</summary>
    public string LegendTitle { get; init; } = "Legenda";

    /// <summary>Anything the user wants written below the entries of the legend.</summary>
    public string LegendText { get; init; } = string.Empty;

    public int Points => Layers.Sum(layer => layer.Points.Count);
    public int Lines => Layers.Sum(layer => layer.Lines.Count);
    public int Areas => Layers.Sum(layer => layer.Areas.Count);
}

/// <summary>Turns a busy technical map into a few big, plainly named drawings in a few strong colors.</summary>
internal static class MapSimplifier
{
    /// <param name="Tolerance">How far, in meters, a simplified line may stray from the original.</param>
    /// <param name="Cluster">Points closer than this, in meters, become one; 0 joins only points on the same spot.</param>
    /// <param name="MinLength">Lines shorter than this, in meters, are dropped after the pieces are joined.</param>
    private sealed record Settings(double Tolerance, double Cluster, double MinLength);

    private static Settings For(SimplifyLevel level) => level switch
    {
        SimplifyLevel.Little => new Settings(2, 0, 0),
        SimplifyLevel.Medium => new Settings(8, 40, 5),
        _ => new Settings(25, 150, 20),
    };

    /// <summary>Two line ends closer than this, in meters, are the same spot.</summary>
    private const double Snap = 1.5;

    /// <summary>
    /// Draws what the user left on the map. Drawings given the same name and color become one layer, one
    /// entry of the legend; the cables come first.
    /// </summary>
    /// <param name="choices">One per feature of the map; null leaves it out.</param>
    public static SimpleMap Draw(MapContent content, IReadOnlyList<FeatureChoice?> choices, SimplifyLevel level, double lineWidth)
    {
        var settings = For(level);
        var layers = content.Features.Select((feature, i) => (Feature: feature, Choice: choices[i]))
            .Where(x => x.Choice is not null)
            .OrderBy(x => x.Feature.Kind == FeatureKind.Line ? 0 : 1)
            .GroupBy(x => (Name: x.Choice!.Name.Trim().ToUpperInvariant(), Color: x.Choice.Color.ToArgb()))
            .Select(same =>
            {
                var features = same.Select(x => x.Feature).ToLookup(f => f.Kind);
                return new SimpleLayer(same.First().Choice!.Name.Trim(), same.First().Choice!.Color,
                    Cluster([.. features[FeatureKind.Point].Select(f => f.Points[0])], Math.Max(settings.Cluster, Snap)),
                    Lines(features[FeatureKind.Line], settings),
                    [.. features[FeatureKind.Area].Select(f => Reduce(f.Points, settings.Tolerance)).Where(ring => ring.Count >= 3)]);
            })
            .Where(layer => layer.Points.Count + layer.Lines.Count + layer.Areas.Count > 0)
            .ToList();
        return new SimpleMap(content.Title, layers, lineWidth, Outline: true);
    }

    /// <summary>The lines with their pieces joined, straightened, and without the very short ones.</summary>
    private static List<IReadOnlyList<GeoPoint>> Lines(IEnumerable<MapFeature> features, Settings settings) =>
        JoinLines([.. features.Select(f => f.Points)])
            .Select(line => Reduce(line, settings.Tolerance))
            .Where(line => line.Count >= 2 && Length(line) >= settings.MinLength)
            .ToList<IReadOnlyList<GeoPoint>>();

    // ---- Points --------------------------------------------------------------------------------

    /// <summary>
    /// Points within <paramref name="distance"/> meters of a group's middle join that group; the group is
    /// drawn once, at its middle. Works on a grid, so it stays fast with many thousands of points.
    /// </summary>
    internal static List<SimplePlace> Cluster(IReadOnlyList<GeoPoint> points, double distance)
    {
        var cells = new Dictionary<(long, long), List<int>>();
        var sums = new List<(double Latitude, double Longitude, int Count)>();
        foreach (var point in points)
        {
            var (x, y) = Meters(point);
            var cell = ((long)Math.Floor(x / distance), (long)Math.Floor(y / distance));
            var best = -1;
            var bestDistance = distance;
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dy), out var nearby))
                    continue;
                foreach (var index in nearby)
                {
                    var sum = sums[index];
                    var middle = new GeoPoint(sum.Latitude / sum.Count, sum.Longitude / sum.Count);
                    var d = Distance(point, middle);
                    if (d <= bestDistance)
                        (best, bestDistance) = (index, d);
                }
            }
            if (best >= 0)
            {
                var sum = sums[best];
                sums[best] = (sum.Latitude + point.Latitude, sum.Longitude + point.Longitude, sum.Count + 1);
                continue;
            }
            if (!cells.TryGetValue(cell, out var list))
                cells[cell] = list = [];
            list.Add(sums.Count);
            sums.Add((point.Latitude, point.Longitude, 1));
        }
        return [.. sums.Select(s => new SimplePlace(new GeoPoint(s.Latitude / s.Count, s.Longitude / s.Count), s.Count))];
    }

    // ---- Lines ---------------------------------------------------------------------------------

    /// <summary>
    /// Puts back together lines drawn in many short pieces: two pieces whose ends meet, where no third
    /// piece meets them, become one line. Crossings and branches stay as they are.
    /// </summary>
    internal static List<List<GeoPoint>> JoinLines(IReadOnlyList<IReadOnlyList<GeoPoint>> lines)
    {
        var ends = new Dictionary<(long, long), List<int>>();
        foreach (var (line, index) in lines.Select((line, index) => (line, index)))
        {
            foreach (var end in new[] { line[0], line[^1] })
            {
                if (!ends.TryGetValue(Key(end), out var list))
                    ends[Key(end)] = list = [];
                list.Add(index);
            }
        }

        var used = new bool[lines.Count];
        var joined = new List<List<GeoPoint>>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (used[i])
                continue;
            used[i] = true;
            var chain = new List<GeoPoint>(lines[i]);
            Extend(chain);
            chain.Reverse();
            Extend(chain);
            joined.Add(chain);
        }
        return joined;

        void Extend(List<GeoPoint> chain)
        {
            while (true)
            {
                var key = Key(chain[^1]);
                if (!ends.TryGetValue(key, out var touching) || touching.Count != 2)
                    return;
                var next = touching.FirstOrDefault(j => !used[j], -1);
                if (next < 0)
                    return;
                used[next] = true;
                var piece = lines[next];
                if (Key(piece[0]) == key)
                    chain.AddRange(piece.Skip(1));
                else
                    chain.AddRange(piece.Reverse().Skip(1));
            }
        }
    }

    /// <summary>The cell of the snapping grid a line end falls in.</summary>
    private static (long, long) Key(GeoPoint point)
    {
        // About 1.1 m per step of latitude; good enough for telling whether two ends were meant to touch.
        const double step = Snap / 111_320;
        return ((long)Math.Round(point.Latitude / step), (long)Math.Round(point.Longitude / step));
    }

    /// <summary>
    /// Douglas–Peucker: keeps only the corners that move the line more than <paramref name="tolerance"/>
    /// meters, so a cable drawn with a point every few meters becomes a handful of straight stretches.
    /// </summary>
    internal static List<GeoPoint> Reduce(IReadOnlyList<GeoPoint> line, double tolerance)
    {
        // Consecutive repeats first: they make no corner.
        var points = new List<GeoPoint>(line.Count);
        foreach (var point in line)
        {
            if (points.Count == 0 || Distance(points[^1], point) > 0.05)
                points.Add(point);
        }
        if (points.Count <= 2 || tolerance <= 0)
            return points;

        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var pending = new Stack<(int First, int Last)>();
        pending.Push((0, points.Count - 1));
        while (pending.Count > 0)
        {
            var (first, last) = pending.Pop();
            var farthest = -1;
            var farthestDistance = tolerance;
            for (var i = first + 1; i < last; i++)
            {
                var d = DistanceToSegment(points[i], points[first], points[last]);
                if (d > farthestDistance)
                    (farthest, farthestDistance) = (i, d);
            }
            if (farthest < 0)
                continue;
            keep[farthest] = true;
            pending.Push((first, farthest));
            pending.Push((farthest, last));
        }
        return [.. points.Where((_, i) => keep[i])];
    }

    internal static double Length(IReadOnlyList<GeoPoint> line)
    {
        var length = 0.0;
        for (var i = 1; i < line.Count; i++)
            length += Distance(line[i - 1], line[i]);
        return length;
    }

    // ---- Distances -----------------------------------------------------------------------------

    private const double MetersPerDegree = 111_320;

    /// <summary>Flat x/y in meters; fine for distances of a few kilometers.</summary>
    private static (double X, double Y) Meters(GeoPoint point) =>
        (point.Longitude * MetersPerDegree * Math.Cos(point.Latitude * Math.PI / 180), point.Latitude * MetersPerDegree);

    internal static double Distance(GeoPoint a, GeoPoint b)
    {
        var cos = Math.Cos((a.Latitude + b.Latitude) / 2 * Math.PI / 180);
        var dx = (b.Longitude - a.Longitude) * MetersPerDegree * cos;
        var dy = (b.Latitude - a.Latitude) * MetersPerDegree;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    internal static double DistanceToSegment(GeoPoint point, GeoPoint start, GeoPoint end)
    {
        var cos = Math.Cos(start.Latitude * Math.PI / 180);
        double X(GeoPoint p) => (p.Longitude - start.Longitude) * MetersPerDegree * cos;
        double Y(GeoPoint p) => (p.Latitude - start.Latitude) * MetersPerDegree;
        var (px, py, ex, ey) = (X(point), Y(point), X(end), Y(end));
        var lengthSquared = ex * ex + ey * ey;
        var t = lengthSquared == 0 ? 0 : Math.Clamp((px * ex + py * ey) / lengthSquared, 0, 1);
        var (dx, dy) = (px - t * ex, py - t * ey);
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>The few strong colors of the simple map, and the plain names of any color.</summary>
internal static class MapColors
{
    /// <summary>In the order they are handed out; each is easy to tell from the others and from a satellite picture.</summary>
    private static readonly (string Name, Color Color)[] Palette =
    [
        ("vermelho", Color.FromArgb(0xE5, 0x39, 0x35)),
        ("azul", Color.FromArgb(0x1E, 0x88, 0xE5)),
        ("verde", Color.FromArgb(0x43, 0xA0, 0x47)),
        ("laranja", Color.FromArgb(0xFB, 0x8C, 0x00)),
        ("roxo", Color.FromArgb(0x8E, 0x24, 0xAA)),
        ("amarelo", Color.FromArgb(0xFD, 0xD8, 0x35)),
        ("rosa", Color.FromArgb(0xEC, 0x40, 0x7A)),
        ("marrom", Color.FromArgb(0x6D, 0x4C, 0x41)),
        ("preto", Color.FromArgb(0x21, 0x21, 0x21)),
        ("cinza", Color.FromArgb(0x9E, 0x9E, 0x9E)),
    ];

    /// <summary>
    /// One color per layer: the strong version of the color it had when that one is still free, so red
    /// stays red; otherwise the next free color. With more layers than colors, the colors repeat.
    /// </summary>
    /// <param name="reserved">Colors to leave alone while there are others.</param>
    public static List<Color> Assign(IReadOnlyList<string> preferred, IReadOnlyCollection<Color>? reserved = null)
    {
        var taken = Palette.Select(p => reserved?.Contains(p.Color) == true).ToArray();
        var colors = new Color?[preferred.Count];
        for (var i = 0; i < preferred.Count; i++)
        {
            var index = Array.FindIndex(Palette, p => p.Name == preferred[i]);
            if (index >= 0 && !taken[index])
            {
                taken[index] = true;
                colors[i] = Palette[index].Color;
            }
        }
        var next = 0;
        for (var i = 0; i < preferred.Count; i++)
        {
            if (colors[i] is not null)
                continue;
            var free = Array.FindIndex(taken, t => !t);
            if (free < 0)
                free = next++ % Palette.Length;
            else
                taken[free] = true;
            colors[i] = Palette[free].Color;
        }
        return [.. colors.Select(c => c!.Value)];
    }

    /// <summary>
    /// Neon green: the brightest there is, and no satellite picture has it (grass and trees are dull
    /// greens), so the cables stand out on any background. It is only for the one-color map; among the
    /// layer colors it would be too close to the plain green.
    /// </summary>
    public static readonly Color Neon = Color.FromArgb(0x39, 0xFF, 0x14);

    public const string NeonName = "verde neon";

    /// <summary>
    /// The colors, with their names, for the user to pick from: first the light, bright ones made for
    /// one color on top of the satellite picture, then the layer colors.
    /// </summary>
    public static IReadOnlyList<(string Name, Color Color)> Choices { get; } =
    [
        (NeonName, Neon),
        ("amarelo neon", Color.FromArgb(0xFF, 0xF2, 0x00)),
        ("ciano neon", Color.FromArgb(0x00, 0xF0, 0xFF)),
        ("rosa neon", Color.FromArgb(0xFF, 0x2E, 0xD1)),
        ("laranja neon", Color.FromArgb(0xFF, 0x8C, 0x1A)),
        ("branco", Color.White),
        .. Palette,
    ];

    /// <summary>The name a color of <see cref="Choices"/> has there.</summary>
    public static string ChoiceName(Color color) => Choices.FirstOrDefault(c => c.Color == color).Name ?? NameOf(color);

    /// <summary>
    /// The color name each cable thickness starts with: the one saved for it, else red for 2 and blue
    /// for 4 (the Beta standard), else the next layer color no other thickness has.
    /// </summary>
    public static List<string> ForWidths(IReadOnlyList<double> widths, IReadOnlyDictionary<double, string> saved)
    {
        var names = widths.Select(w =>
            saved.TryGetValue(w, out var name) && Choices.Any(c => c.Name == name) ? name
            : w == 2 ? "vermelho" : w == 4 ? "azul" : null).ToList();
        for (var i = 0; i < names.Count; i++)
        {
            // Red and blue stay out of the others even when the map has no 2 or 4: they mean those.
            names[i] ??= Palette.Skip(2).Select(p => p.Name).FirstOrDefault(n => !names.Contains(n)) ?? Palette[2 + i % (Palette.Length - 2)].Name;
        }
        return [.. names.Select(n => n!)];
    }

    /// <summary>The plain name of a color: "vermelho", "azul"...; empty for none.</summary>
    public static string NameOf(Color? color)
    {
        if (color is not { } c)
            return string.Empty;
        var brightness = c.GetBrightness();
        var saturation = c.GetSaturation();
        if (saturation < 0.18 || brightness > 0.94)
            return brightness > 0.8 ? "branco" : brightness < 0.2 ? "preto" : "cinza";
        if (brightness < 0.1)
            return "preto";
        var hue = c.GetHue();
        return hue switch
        {
            < 12 or >= 340 => "vermelho",
            < 45 => brightness < 0.35 ? "marrom" : "laranja",
            < 68 => "amarelo",
            < 165 => "verde",
            < 255 => "azul",
            < 295 => "roxo",
            _ => "rosa",
        };
    }

    /// <summary>"vermelhas", "azuis", "laranja"...: the color agreeing with a plural noun.</summary>
    public static string Plural(string name, bool feminine) => name switch
    {
        "azul" => "azuis",
        "verde" => "verdes",
        "marrom" => "marrons",
        "laranja" or "rosa" or "cinza" => name,
        _ when feminine && name.EndsWith('o') => name[..^1] + "as",
        _ => name + "s",
    };
}
