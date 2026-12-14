using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>What a pole does for the cable: where it ends, branches, turns, or just passes by.</summary>
internal enum PoleRole { Passagem, Angulo, Derivacao, Fim }

/// <summary>
/// A pole of the cable: how far along the cable it is (and on which of its pieces), how far from it, how sure the
/// model is that the cable passes there, and what the pole does for it. <paramref name="InBase"/> is false for a
/// corner of the cable with no pole of the ANEEL base near it: likely a pole the distributor did not register.
/// <paramref name="Followed"/> is true for a pole found following a row of poles along a stretch drawn without
/// precision (points hundreds of meters apart), where the model, learned from cables drawn pole to pole, does not reach.
/// </summary>
internal sealed record PolePlace(Pole Pole, double Station, double Distance, double Certainty = 1, PoleRole Role = PoleRole.Passagem,
    double Angle = 0, bool InBase = true, int Piece = 0, bool Followed = false);

/// <summary>One way of picking poles along the cable, for the user to compare with the others.</summary>
internal sealed record PoleChoice(string Name, string Description, IReadOnlyList<PolePlace> Poles)
{
    /// <summary>The longest stretch of cable, in meters, between two poles picked one after the other on the same piece of it.</summary>
    public double LongestGap => Poles.GroupBy(p => p.Piece)
        .SelectMany(g =>
        {
            var stations = g.Select(p => p.Station).Order().ToList();
            return stations.Zip(stations.Skip(1), (a, b) => b - a);
        })
        .DefaultIfEmpty(0).Max();

    public double MeanCertainty => Poles.Count == 0 ? 0 : Poles.Average(p => p.Certainty);
}

/// <summary>
/// Finds the poles a cable passes over, with a certainty for each. Learned from 16 real projects whose designer
/// drew every pole (some 4,800), checked leaving each project out of the learning:
/// <list type="number">
/// <item>The drawing is aligned to the base first: a KMZ is often some meters off the poles of the ANEEL (up to 9 m
/// in those projects). Every corner of the cable votes for the shift that puts it on a pole, and the most voted wins.</item>
/// <item>Corners of the cable closer than 4 m are one node: a cable drawn pole to pole ends each piece at the edge
/// of the pole, so two ends meet around each one. Each node takes one pole of the base, the nearest, within 6 m.</item>
/// <item>A logistic model gives each node and each pole right under the lines its certainty, from how near the base
/// pole is, how many pieces meet there, how close the next node is (a cable drawn twice side by side), etc.</item>
/// <item>A cable drawn freehand (a point every few meters, not at the poles) is told apart and handled with a model of
/// its own: then its corners are not poles, only the poles along it count.</item>
/// </list>
/// </summary>
internal sealed class PolePicker
{
    // Weights of the logistic models, fitted on the 16 projects as drawn, simplified and freehand, shifted at random.
    private static readonly double[] NodeWeights = [2.1194, -1.4137, 2.5597, 1.0462, 4.696, -6.449, -1.6361, -0.7405, -0.947];
    private static readonly double[] LineWeights = [-1.1304, 3.1852, 0.6447, 0.9012, -4.4339, -2.8293, -0.214, -0.0026];
    private static readonly double[] FreehandWeights = [-1.6495, 3.393, 0.2035, -2.4558, 0.4633, -2.631, 0.0248, 0.1931];

    private const double ClusterRadius = 4, AssignRadius = 6, LineReach = 6, Cell = 50;

    // The range of the drawing style (median piece, in meters) and of the pieces each model learned from: outside it a
    // learned weight would be stretched past what it saw (a long straight freehand line would get no poles at all).
    private static readonly (double Low, double High) DrawnStyle = (24, 78), FreehandStyle = (12.5, 16);
    private const double DrawnPiece = 800, FreehandPiece = 230;

    // How often a score was right (a designer's pole within 3 m), leaving each project out of the learning: for the
    // nodes, the poles under a line drawn pole to pole, and those under a freehand line.
    private static readonly Calibration NodeCalibration = new(
        [0.037, 0.113, 0.248, 0.351, 0.451, 0.554, 0.65, 0.755, 0.826, 0.876, 0.925, 0.97, 0.995],
        [0.152, 0.237, 0.267, 0.275, 0.313, 0.46, 0.613, 0.701, 0.732, 0.902, 0.952, 0.963, 0.997]);
    private static readonly Calibration LineCalibration = new(
        [0.082, 0.253, 0.353, 0.454, 0.554, 0.654, 0.753, 0.825, 0.876, 0.945, 0.987],
        [0.095, 0.14, 0.25, 0.441, 0.587, 0.662, 0.78, 0.826, 0.896, 0.903, 0.962]);
    private static readonly Calibration FreehandCalibration = new(
        [0.175, 0.303, 0.454, 0.561, 0.651, 0.753, 0.826, 0.875, 0.927, 0.963, 0.983],
        [0.083, 0.25, 0.315, 0.498, 0.644, 0.813, 0.86, 0.905, 0.907, 0.914, 0.963]);

    /// <summary>Turns a score of the model into how often such a score was right: straight lines between measured points.</summary>
    private sealed class Calibration(double[] scores, double[] rates)
    {
        public double Of(double score)
        {
            if (score <= scores[0])
                return rates[0] * score / scores[0];
            for (var i = 1; i < scores.Length; i++)
            {
                if (score <= scores[i])
                    return rates[i - 1] + (rates[i] - rates[i - 1]) * (score - scores[i - 1]) / (scores[i] - scores[i - 1]);
            }
            return rates[^1];
        }
    }

    /// <summary>Below this a pole is not offered even to fill a number asked for.</summary>
    private const double Unlikely = 0.05;

    private readonly Geometry.Plane _plane;
    private readonly List<(double Ax, double Ay, double Bx, double By, double Start, int Piece)> _path = [];

    /// <summary>Length of the whole cable, in meters.</summary>
    public double Length { get; }

    /// <summary>The cable, joined and moved onto the poles of the base.</summary>
    public IReadOnlyList<IReadOnlyList<GeoPoint>> Cable { get; }

    /// <summary>Meters the drawing was moved to sit on the poles of the base (0 when it already did).</summary>
    public double ShiftEast { get; }

    public double ShiftNorth { get; }

    public double Shift => Math.Sqrt(ShiftEast * ShiftEast + ShiftNorth * ShiftNorth);

    /// <summary>Share of the nodes of the cable with a pole of the base: low when the cable is not over poles.</summary>
    public double Tied { get; }

    /// <summary>Drawn freehand, with corners that are not poles.</summary>
    public bool Freehand { get; }

    /// <summary>How many of <see cref="Chosen"/> were found following a row of poles along a stretch drawn without precision.</summary>
    public int Followed { get; }

    /// <summary>The poles the cable passes over, along it.</summary>
    public IReadOnlyList<PolePlace> Chosen { get; }

    /// <summary>The next most likely ones, most likely first: to fill a number of poles larger than <see cref="Chosen"/>.</summary>
    public IReadOnlyList<PolePlace> Extra { get; }

    public PolePicker(IReadOnlyList<IReadOnlyList<GeoPoint>> cable, IReadOnlyList<Pole> poles)
    {
        var middle = cable.SelectMany(l => l).Select(p => p.Latitude).DefaultIfEmpty(0).Average();
        var plane = _plane = new Geometry.Plane(middle);
        var grid = new Grid([.. poles.Select(p => plane.Meters(p.Point))]);

        // The pieces as drawn, in meters; drawn freehand, only their bends matter.
        var pieces = cable.Where(l => l.Count >= 2).Select(l => l.Select(p => plane.Meters(p)).ToArray()).ToList();
        if (pieces.Count > 0 && Median(Segments(pieces).Select(s => s.Length)) < 15)
            pieces = [.. pieces.Select(p => Simplify(p, 2))];

        (ShiftEast, ShiftNorth) = Register(pieces, grid);
        var (dx, dy) = (ShiftEast, ShiftNorth);
        pieces = [.. pieces.Select(p => p.Select(q => (q.X + dx, q.Y + dy)).ToArray())];

        // The cable as it is shown and measured: joined, on the poles.
        GeoPoint Move(GeoPoint p)
        {
            var (x, y) = plane.Meters(p);
            return plane.Point(x + dx, y + dy);
        }
        var moved = cable.Where(l => l.Count >= 2).Select(l => (IReadOnlyList<GeoPoint>)[.. l.Select(Move)]).ToList();
        Cable = [.. MapSimplifier.JoinLines(moved).Where(line => line.Count >= 2)];
        var start = 0.0;
        for (var piece = 0; piece < Cable.Count; piece++)
        {
            var line = Cable[piece];
            for (var i = 1; i < line.Count; i++)
            {
                var (ax, ay) = plane.Meters(line[i - 1]);
                var (bx, by) = plane.Meters(line[i]);
                _path.Add((ax, ay, bx, by, start, piece));
                start += Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
            }
        }
        Length = start;

        if (pieces.Count == 0)
        {
            (Chosen, Extra) = ([], []);
            return;
        }
        var (items, tied, freehand) = Analyze(pieces, grid);
        (Tied, Freehand) = (tied, freehand);
        // The model's own score picks; the certainty shown is how often a score like it was right.
        var chosen = items.Where(i => i.Score >= 0.5).Select(i => Place(i, poles)).ToList();
        var followed = Follow(chosen, grid, poles);
        Followed = followed.Count;
        Chosen = [.. chosen.Concat(followed).OrderBy(p => p.Station)];
        var taken = followed.Select(p => p.Pole).ToHashSet();
        Extra = [.. items.Where(i => i.Score is < 0.5 and >= Unlikely && (i.Pole < 0 || !taken.Contains(poles[i.Pole])))
            .OrderByDescending(i => i.Score).Select(i => Place(i, poles))];
    }

    private sealed record Item(double X, double Y, int Pole, double Score, Calibration Calibration, PoleRole Role, double Angle);

    private PolePlace Place(Item item, IReadOnlyList<Pole> poles)
    {
        var (station, distance, piece, _) = Station(item.X, item.Y);
        var pole = item.Pole >= 0 ? poles[item.Pole] : NewPole(item.X, item.Y);
        return new PolePlace(pole, station, distance, item.Calibration.Of(item.Score), item.Role, item.Angle, item.Pole >= 0, piece);
    }

    private Pole NewPole(double x, double y)
    {
        var point = _plane.Point(x, y);
        return new Pole(string.Empty, point.Latitude, point.Longitude, 0, string.Empty, string.Empty, string.Empty, string.Empty);
    }

    // ---- Alignment -----------------------------------------------------------------------------

    /// <summary>
    /// The shift that puts the corners of the cable on poles: each corner votes for the offset of every pole up to
    /// 30 m away, the most voted meter wins and is refined with the corners that then have a pole close by. Dropped
    /// when it puts fewer corners within 3 m of a pole than the drawing as it is.
    /// </summary>
    private static (double X, double Y) Register(List<(double X, double Y)[]> pieces, Grid grid)
    {
        const double reach = 30;
        var at = grid.Points;
        var corners = pieces.SelectMany(p => p).DistinctBy(p => ((long)Math.Round(p.X * 10), (long)Math.Round(p.Y * 10))).ToList();
        var votes = new Dictionary<(int, int), int>();
        foreach (var (x, y) in corners)
        {
            foreach (var i in grid.Near(x, y, reach * Math.Sqrt(2)))
            {
                var (ox, oy) = (at[i].X - x, at[i].Y - y);
                if (Math.Abs(ox) > reach || Math.Abs(oy) > reach)
                    continue;
                var key = ((int)Math.Floor(ox), (int)Math.Floor(oy));
                votes[key] = votes.GetValueOrDefault(key) + 1;
            }
        }
        if (votes.Count == 0)
            return (0, 0);
        var best = votes.Keys
            .Select(k => (Key: k, Score: Neighbors(k).Sum(n => votes.GetValueOrDefault(n))))
            .OrderByDescending(v => v.Score).ThenBy(v => v.Key.Item1).ThenBy(v => v.Key.Item2).First().Key;
        var (sx, sy) = (best.Item1 + 0.5, best.Item2 + 0.5);
        foreach (var radius in new[] { 4.0, 3.0, 2.5 })
        {
            var offsets = new List<(double X, double Y)>();
            foreach (var (x, y) in corners)
            {
                if (grid.Nearest(x + sx, y + sy, radius) is { } i)
                    offsets.Add((at[i].X - x - sx, at[i].Y - y - sy));
            }
            // A shift that only a few corners agree on is chance: two ends of a straight line fit some pair of poles.
            if (offsets.Count < 5 && radius == 4)
                return (0, 0);
            if (offsets.Count < 5)
                break;
            sx += Median(offsets.Select(o => o.X));
            sy += Median(offsets.Select(o => o.Y));
        }
        double OnPoles(double ox, double oy) => (double)corners.Count(c => grid.Nearest(c.X + ox, c.Y + oy, 3) is not null) / corners.Count;
        var (before, after) = (OnPoles(0, 0), OnPoles(sx, sy));
        return after >= before ? (sx, sy) : (0, 0);

        static IEnumerable<(int, int)> Neighbors((int X, int Y) k)
        {
            for (var x = -1; x <= 1; x++)
            for (var y = -1; y <= 1; y++)
                yield return (k.X + x, k.Y + y);
        }
    }

    // ---- Nodes, poles under the lines, certainties ---------------------------------------------

    private static (List<Item> Items, double Tied, bool Freehand) Analyze(List<(double X, double Y)[]> pieces, Grid grid)
    {
        var at = grid.Points;
        var segments = Segments(pieces).ToList();
        var style = Math.Max(1, Median(segments.Select(s => s.Length)));

        // Corners closer than 4 m are one node; how many pieces end there tells an end (1) from a branch (3 or more).
        var corners = new List<(double X, double Y, int Degree, int Piece, int Index)>();
        for (var p = 0; p < pieces.Count; p++)
        {
            for (var i = 0; i < pieces[p].Length; i++)
                corners.Add((pieces[p][i].X, pieces[p][i].Y, i == 0 || i == pieces[p].Length - 1 ? 1 : 2, p, i));
        }
        var groups = Cluster([.. corners.Select(c => (c.X, c.Y))], ClusterRadius);
        var nodes = groups.Select(g => (X: g.Average(i => corners[i].X), Y: g.Average(i => corners[i].Y), Degree: g.Sum(i => corners[i].Degree))).ToArray();

        // One pole of the base per node and one node per pole, the nearest pairs first.
        var pairs = new List<(double Distance, int Node, int Pole)>();
        for (var n = 0; n < nodes.Length; n++)
        {
            foreach (var i in grid.Near(nodes[n].X, nodes[n].Y, AssignRadius))
                pairs.Add((Distance(nodes[n].X, nodes[n].Y, at[i]), n, i));
        }
        var tied = new int[nodes.Length];
        Array.Fill(tied, -1);
        var taken = new HashSet<int>();
        foreach (var (_, n, i) in pairs.OrderBy(p => p.Distance))
        {
            if (tied[n] < 0 && !taken.Contains(i))
            {
                tied[n] = i;
                taken.Add(i);
            }
        }
        var share = (double)taken.Count / nodes.Length;
        var freehand = share < 0.45 || style < 20 && share < 0.6;
        if (freehand)
            taken.Clear();

        var nodeGrid = new Grid([.. nodes.Select(n => (n.X, n.Y))]);
        var spotGrid = new Grid([.. nodes.Select((n, k) => tied[k] >= 0 ? at[tied[k]] : (n.X, n.Y))]);
        var spots = spotGrid.Points;
        var items = new List<Item>();
        var (low, high) = freehand ? FreehandStyle : DrawnStyle;
        var logStyle = Math.Log(Math.Clamp(style, low, high) / 30);
        var longest = freehand ? FreehandPiece : DrawnPiece;
        for (var n = 0; n < nodes.Length; n++)
        {
            var (x, y, degree) = nodes[n];
            var toPole = grid.Nearest(x, y, 60) is { } p ? Distance(x, y, at[p]) : 60;
            var other = nodeGrid.Nearest(x, y, 60, except: n);
            var toNode = other is { } o ? Distance(x, y, nodeGrid.Points[o]) : 60;
            var near = Math.Exp(-toNode / 8);
            var assigned = tied[n] >= 0;
            double[] features =
            [
                1, degree == 1 ? 1 : 0, degree >= 3 ? 1 : 0, assigned ? 1 : 0, Math.Exp(-toPole / 3), near,
                assigned ? 0 : near, other is { } q && tied[q] >= 0 ? near : 0, logStyle,
            ];
            var certainty = freehand ? 0 : Logistic(NodeWeights, features);
            var (role, angle) = Role(groups[n], corners, pieces, (x, y));
            items.Add(new Item(spots[n].X, spots[n].Y, tied[n], certainty, NodeCalibration, role, angle));
        }

        // The poles right under the lines that no node took.
        var reached = new Dictionary<int, (double Distance, int Segment, double Along)>();
        for (var s = 0; s < segments.Count; s++)
        {
            var (ax, ay, bx, by, length) = segments[s];
            var steps = Math.Max(1, (int)Math.Ceiling(length / Cell));
            for (var k = 0; k <= steps; k++)
            {
                foreach (var i in grid.Near(ax + (bx - ax) * k / steps, ay + (by - ay) * k / steps, LineReach + Cell))
                {
                    if (taken.Contains(i))
                        continue;
                    var (distance, along) = ToSegment(at[i], ax, ay, bx, by);
                    if (distance <= LineReach && (!reached.TryGetValue(i, out var known) || distance < known.Distance))
                        reached[i] = (distance, s, along);
                }
            }
        }
        var candidates = reached.Keys.ToArray();
        var candidateGrid = new Grid([.. candidates.Select(i => at[i])]);
        var perSegment = reached.Values.GroupBy(v => v.Segment).ToDictionary(g => g.Key, g => g.Count());
        var weights = freehand ? FreehandWeights : LineWeights;
        for (var c = 0; c < candidates.Length; c++)
        {
            var i = candidates[c];
            var (distance, s, along) = reached[i];
            var length = segments[s].Length;
            var toSpot = spotGrid.Nearest(at[i].X, at[i].Y, 200) is { } k ? Distance(at[i].X, at[i].Y, spots[k]) : 200;
            var toOther = candidateGrid.Nearest(at[i].X, at[i].Y, 200, except: c) is { } o
                ? Distance(at[i].X, at[i].Y, candidateGrid.Points[o]) : 200;
            var crowd = perSegment[s] / Math.Max(length / 30, 1);
            var edge = Math.Min(along, length - along);
            double[] features =
            [
                1, Math.Exp(-distance / 1.5), Math.Log(Math.Clamp(length, 1, longest) / 30), logStyle, Math.Exp(-toSpot / 10), Math.Exp(-toOther / 10),
                Math.Log(Math.Max(crowd, 0.05)), Math.Exp(-Math.Min(edge, 200) / 8),
            ];
            // A pole at a bend of the line still turns the cable there; drawn freehand, the line wobbles, so only a sharp bend counts.
            var (role, angle) = (PoleRole.Passagem, 0.0);
            if (nodeGrid.Nearest(at[i].X, at[i].Y, AssignRadius) is { } node)
                (role, angle) = (items[node].Role, items[node].Angle);
            if (freehand && role == PoleRole.Angulo && angle < 45)
                role = PoleRole.Passagem;
            items.Add(new Item(at[i].X, at[i].Y, i, Logistic(weights, features), freehand ? FreehandCalibration : LineCalibration, role, angle));
        }
        return (items, share, freehand);
    }

    /// <summary>What a node does: the end of the cable, a branch, a turn of 20 degrees or more, or a pass.</summary>
    private static (PoleRole Role, double Angle) Role(List<int> group, List<(double X, double Y, int Degree, int Piece, int Index)> corners,
        List<(double X, double Y)[]> pieces, (double X, double Y) node)
    {
        // The directions the cable leaves the node in: from each corner to the next one outside the node, along its piece.
        var directions = new List<double>();
        foreach (var k in group)
        {
            var (cx, cy, _, p, i) = corners[k];
            foreach (var step in new[] { -1, 1 })
            {
                for (var j = i + step; j >= 0 && j < pieces[p].Length; j += step)
                {
                    var (x, y) = pieces[p][j];
                    if (Distance(x, y, node) > ClusterRadius)
                    {
                        directions.Add(Math.Atan2(y - cy, x - cx));
                        break;
                    }
                }
            }
        }
        // Pieces drawn twice give the same direction twice.
        var distinct = new List<double>();
        foreach (var d in directions)
        {
            if (!distinct.Any(e => Turn(d, e) < 15))
                distinct.Add(d);
        }
        if (distinct.Count <= 1)
            return (PoleRole.Fim, 0);
        if (distinct.Count >= 3)
            return (PoleRole.Derivacao, 0);
        var deflection = 180 - Turn(distinct[0], distinct[1]);
        return deflection >= 20 ? (PoleRole.Angulo, deflection) : (PoleRole.Passagem, deflection);

        static double Turn(double a, double b)
        {
            var d = Math.Abs(a - b) * 180 / Math.PI % 360;
            return d > 180 ? 360 - d : d;
        }
    }

    // ---- Choosing a number of poles ------------------------------------------------------------

    /// <summary>
    /// Three ways of putting <paramref name="count"/> poles along the cable, from those it passes over (and, when
    /// those are not enough, the next most likely ones).
    /// </summary>
    public List<PoleChoice> Choose(int count)
    {
        var pool = Chosen.ToList();
        if (count > pool.Count)
            pool.AddRange(Extra.Take(count - pool.Count));
        return Choose(pool, count);
    }

    internal static List<PoleChoice> Choose(IReadOnlyList<PolePlace> pool, int count)
    {
        count = Math.Clamp(count, 0, pool.Count);
        var ordered = pool.OrderBy(p => p.Station).ToList();
        return
        [
            new PoleChoice("Espalhados por igual", "Os postes ficam a distâncias parecidas ao longo de todo o cabo.", Even(ordered, count)),
            new PoleChoice("Os de maior certeza", "Em cada trecho igual do cabo, o poste em que há mais certeza de que o cabo passa.", Surest(ordered, count)),
            new PoleChoice("Amarração primeiro", "Primeiro as pontas, derivações e ângulos do cabo, onde ele é ancorado; o resto espalhado por igual.",
                Anchors(ordered, count)),
        ];
    }

    /// <summary>The surest pole of each of <paramref name="count"/> equal stretches of the cable; the next surest where a stretch has none.</summary>
    private static List<PolePlace> Surest(List<PolePlace> ordered, int count)
    {
        if (count <= 0)
            return [];
        if (count >= ordered.Count)
            return ordered;
        var (first, last) = (ordered[0].Station, ordered[^1].Station);
        var stretch = Math.Max(last - first, 1e-9) / count;
        var picked = ordered.GroupBy(p => Math.Min((int)((p.Station - first) / stretch), count - 1))
            .Select(g => g.OrderByDescending(p => p.Certainty).ThenBy(p => p.Station).First()).ToHashSet();
        picked.UnionWith(ordered.Where(p => !picked.Contains(p)).OrderByDescending(p => p.Certainty).ThenBy(p => p.Station).Take(count - picked.Count));
        return [.. picked.OrderBy(p => p.Station)];
    }

    /// <summary>The poles where the cable ends, branches or turns (ends and branches first, the surest first), then the others evenly.</summary>
    private static List<PolePlace> Anchors(List<PolePlace> ordered, int count)
    {
        var anchors = ordered.Where(p => p.Role != PoleRole.Passagem)
            .OrderByDescending(p => p.Role is PoleRole.Fim or PoleRole.Derivacao).ThenByDescending(p => p.Certainty)
            .Take(count).ToHashSet();
        var rest = ordered.Where(p => !anchors.Contains(p)).ToList();
        return [.. anchors.Concat(Even(rest, count - anchors.Count)).OrderBy(p => p.Station)];
    }

    /// <summary>For evenly spaced marks along the cable, the free pole nearest to each.</summary>
    private static List<PolePlace> Even(List<PolePlace> ordered, int count)
    {
        if (count <= 0)
            return [];
        if (count >= ordered.Count)
            return ordered;
        var (first, last) = (ordered[0].Station, ordered[^1].Station);
        var used = new bool[ordered.Count];
        var picked = new List<PolePlace>(count);
        var stations = ordered.Select(p => p.Station).ToArray();
        for (var k = 0; k < count; k++)
        {
            var mark = count == 1 ? (first + last) / 2 : first + (last - first) * k / (count - 1);
            var at = Array.BinarySearch(stations, mark);
            if (at < 0)
                at = ~at;
            // The nearest free pole, looking both ways.
            int left = at - 1, right = at, best = -1;
            while (best < 0 && (left >= 0 || right < ordered.Count))
            {
                var goLeft = left >= 0 && (right >= ordered.Count || mark - stations[left] <= stations[right] - mark);
                var index = goLeft ? left-- : right++;
                if (!used[index])
                    best = index;
            }
            used[best] = true;
            picked.Add(ordered[best]);
        }
        picked.Sort((a, b) => a.Station.CompareTo(b.Station));
        return picked;
    }

    // ---- Geometry ------------------------------------------------------------------------------

    /// <summary>How far along the cable a point is, how far from it, on which piece, and on which side (+1 left, -1 right).</summary>
    private (double Station, double Distance, int Piece, int Side) Station(double x, double y)
    {
        var best = (Distance: double.MaxValue, Station: 0.0, Piece: 0, Side: 1);
        foreach (var (ax, ay, bx, by, start, piece) in _path)
        {
            // Cheap test first: a segment whose box is farther than the best so far cannot win.
            if (x < Math.Min(ax, bx) - best.Distance || x > Math.Max(ax, bx) + best.Distance
                || y < Math.Min(ay, by) - best.Distance || y > Math.Max(ay, by) + best.Distance)
                continue;
            var (distance, along) = ToSegment((x, y), ax, ay, bx, by);
            if (distance < best.Distance)
                best = (distance, start + along, piece, (bx - ax) * (y - ay) - (by - ay) * (x - ax) >= 0 ? 1 : -1);
        }
        return (best.Station, best.Distance == double.MaxValue ? 0 : best.Distance, best.Piece, best.Side);
    }

    // ---- Following a row of poles where the cable was drawn without precision -----------------

    /// <summary>Stretches drawn with points farther apart than this are not drawn pole to pole.</summary>
    private const double Coarse = 80;

    /// <summary>How far from such a stretch the row of poles may run, and how long a stretch without poles must be to look there.</summary>
    private const double Corridor = 50, LongGap = 250;

    /// <summary>A span between two poles of a row: shorter would be two poles of a corner, longer is not a span.</summary>
    private const double ShortSpan = 15, LongSpan = 220;

    /// <summary>Fewer poles in a row than this may be chance.</summary>
    private const int MinRow = 4;

    /// <summary>
    /// Along the stretches drawn without precision (a route of a highway with a point every few hundred meters) and
    /// left without poles, the row of poles that runs along the cable: the poles up to 50 m from it that, one after
    /// the other, go the way the cable goes with spans of 15 to 220 m. Of all such rows, the ones that cover the most
    /// cable (dynamic programming over the poles in the order of the cable); only rows of four poles or more count.
    /// Their certainty is not learned (no project to learn from drew such a route), so all of them are to be checked.
    /// </summary>
    private List<PolePlace> Follow(List<PolePlace> chosen, Grid grid, IReadOnlyList<Pole> poles)
    {
        var found = new List<PolePlace>();
        var at = grid.Points;
        var used = chosen.Where(p => p.InBase).Select(p => p.Pole).ToHashSet();
        var byPiece = chosen.GroupBy(p => p.Piece).ToDictionary(g => g.Key, g => g.Select(p => p.Station).Order().ToList());
        foreach (var piece in _path.GroupBy(p => p.Piece))
        {
            var segments = piece.ToList();
            var (first, last) = (segments[0].Start, segments[^1].Start + SegmentLength(segments[^1]));
            var stations = byPiece.GetValueOrDefault(piece.Key, []);
            var marks = stations.Prepend(first).Append(last).ToList();
            for (var k = 1; k < marks.Count; k++)
            {
                var (from, to) = (marks[k - 1], marks[k]);
                if (to - from < LongGap || CoarseShare(segments, from, to) < 0.5)
                    continue;
                // The poles near the stretch, with where they are along it and how far to each side.
                var candidates = new Dictionary<int, (double Station, double Offset)>();
                foreach (var segment in segments.Where(g => g.Start < to && g.Start + SegmentLength(g) > from))
                {
                    var length = SegmentLength(segment);
                    var steps = Math.Max(1, (int)Math.Ceiling(length / 25));
                    for (var i = 0; i <= steps; i++)
                    {
                        var (x, y) = (segment.Ax + (segment.Bx - segment.Ax) * i / steps, segment.Ay + (segment.By - segment.Ay) * i / steps);
                        foreach (var p in grid.Near(x, y, Corridor + 25))
                        {
                            if (candidates.ContainsKey(p) || used.Contains(poles[p]))
                                continue;
                            var (station, distance, onPiece, side) = Station(at[p].X, at[p].Y);
                            if (onPiece == piece.Key && distance <= Corridor && station > from + 5 && station < to - 5)
                                candidates[p] = (station, side * distance);
                        }
                    }
                }
                foreach (var p in Row(candidates, at))
                {
                    var (station, offset) = candidates[p];
                    var certainty = 0.55 + 0.25 * Math.Exp(-Math.Abs(offset) / 15);
                    found.Add(new PolePlace(poles[p], station, Math.Abs(offset), certainty, PoleRole.Passagem, 0, true, piece.Key, Followed: true));
                    used.Add(poles[p]);
                }
            }
        }
        return found;
    }

    private static double SegmentLength((double Ax, double Ay, double Bx, double By, double Start, int Piece) g) =>
        Math.Sqrt((g.Bx - g.Ax) * (g.Bx - g.Ax) + (g.By - g.Ay) * (g.By - g.Ay));

    /// <summary>How much of the cable between two stations is drawn with points farther apart than <see cref="Coarse"/>.</summary>
    private static double CoarseShare(List<(double Ax, double Ay, double Bx, double By, double Start, int Piece)> segments, double from, double to)
    {
        var coarse = 0.0;
        foreach (var g in segments)
        {
            var length = SegmentLength(g);
            var overlap = Math.Min(to, g.Start + length) - Math.Max(from, g.Start);
            if (overlap > 0 && length >= Coarse)
                coarse += overlap;
        }
        return coarse / Math.Max(to - from, 1);
    }

    /// <summary>The rows of poles that cover the most of the stretch, best first by dynamic programming in the order of the cable.</summary>
    private static List<int> Row(Dictionary<int, (double Station, double Offset)> candidates, (double X, double Y)[] at)
    {
        var order = candidates.OrderBy(c => c.Value.Station).Select(c => c.Key).ToArray();
        var n = order.Length;
        var best = new double[n];
        var parent = new int[n];
        var spanned = new bool[n];
        var (prefix, prefixAt) = (0.0, -1);
        var start = 0;
        for (var j = 0; j < n; j++)
        {
            var (sj, oj) = candidates[order[j]];
            // Coming from anything before, without a span: what is best so far, or a fresh start.
            while (start < j && candidates[order[start]].Station < sj)
            {
                if (best[start] > prefix)
                    (prefix, prefixAt) = (best[start], start);
                start++;
            }
            (best[j], parent[j], spanned[j]) = (prefix, prefixAt, false);
            for (var i = j - 1; i >= 0; i--)
            {
                var (si, oi) = candidates[order[i]];
                var along = sj - si;
                if (along > LongSpan + 30)
                    break;
                if (along <= 0)
                    continue;
                var span = Distance(at[order[i]].X, at[order[i]].Y, at[order[j]]);
                // A row runs along the cable: as far along it as the span, drifting little to the side.
                if (span is < ShortSpan or > LongSpan || Math.Abs(span - along) > 0.2 * span + 15 || Math.Abs(oj - oi) > 0.15 * span + 5)
                    continue;
                var gain = along * (1 - (Math.Abs(oi) + Math.Abs(oj)) / (4 * Corridor)) - 2 * Math.Abs(oj - oi) - 0.5 * Math.Abs(span - along);
                if (gain > 0 && best[i] + gain > best[j])
                    (best[j], parent[j], spanned[j]) = (best[i] + gain, i, true);
            }
        }
        if (n == 0)
            return [];
        // Back from the best end: the runs joined by spans.
        var end = Enumerable.Range(0, n).MaxBy(j => best[j]);
        var rows = new List<List<int>>();
        var run = new List<int>();
        for (var j = end; j >= 0; j = parent[j])
        {
            run.Add(order[j]);
            if (!spanned[j])
            {
                rows.Add(run);
                run = [];
            }
        }
        if (run.Count > 0)
            rows.Add(run);
        return [.. rows.Where(r => r.Count >= MinRow).SelectMany(r => r)];
    }

    private static IEnumerable<(double Ax, double Ay, double Bx, double By, double Length)> Segments(List<(double X, double Y)[]> pieces)
    {
        foreach (var piece in pieces)
        {
            for (var i = 1; i < piece.Length; i++)
                yield return (piece[i - 1].X, piece[i - 1].Y, piece[i].X, piece[i].Y, Distance(piece[i - 1].X, piece[i - 1].Y, piece[i]));
        }
    }

    private static (double Distance, double Along) ToSegment((double X, double Y) p, double ax, double ay, double bx, double by)
    {
        var (vx, vy) = (bx - ax, by - ay);
        var squared = vx * vx + vy * vy;
        var t = squared == 0 ? 0 : Math.Clamp(((p.X - ax) * vx + (p.Y - ay) * vy) / squared, 0, 1);
        var (dx, dy) = (p.X - ax - t * vx, p.Y - ay - t * vy);
        return (Math.Sqrt(dx * dx + dy * dy), t * Math.Sqrt(squared));
    }

    /// <summary>Douglas-Peucker: the corners that keep the line within <paramref name="tolerance"/> meters of itself.</summary>
    internal static (double X, double Y)[] Simplify((double X, double Y)[] line, double tolerance)
    {
        if (line.Length < 3)
            return line;
        var keep = new bool[line.Length];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, line.Length - 1));
        while (stack.Count > 0)
        {
            var (first, last) = stack.Pop();
            var (a, b) = (line[first], line[last]);
            var (vx, vy) = (b.X - a.X, b.Y - a.Y);
            var length = Math.Sqrt(vx * vx + vy * vy);
            var (worst, at) = (0.0, -1);
            for (var i = first + 1; i < last; i++)
            {
                var d = length > 0 ? Math.Abs(vx * (line[i].Y - a.Y) - vy * (line[i].X - a.X)) / length : Distance(line[i].X, line[i].Y, a);
                if (d > worst)
                    (worst, at) = (d, i);
            }
            if (at >= 0 && worst > tolerance)
            {
                keep[at] = true;
                stack.Push((first, at));
                stack.Push((at, last));
            }
        }
        return [.. line.Where((_, i) => keep[i])];
    }

    /// <summary>Groups of points chained closer than <paramref name="radius"/>.</summary>
    private static List<List<int>> Cluster((double X, double Y)[] points, double radius)
    {
        var parent = Enumerable.Range(0, points.Length).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
                i = parent[i] = parent[parent[i]];
            return i;
        }
        var cells = new Dictionary<(long, long), List<int>>();
        for (var i = 0; i < points.Length; i++)
        {
            var (kx, ky) = ((long)Math.Floor(points[i].X / radius), (long)Math.Floor(points[i].Y / radius));
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (!cells.TryGetValue((kx + dx, ky + dy), out var list))
                    continue;
                foreach (var j in list)
                {
                    if (Distance(points[i].X, points[i].Y, points[j]) <= radius && Find(i) != Find(j))
                        parent[Find(i)] = Find(j);
                }
            }
            if (!cells.TryGetValue((kx, ky), out var own))
                cells[(kx, ky)] = own = [];
            own.Add(i);
        }
        return [.. Enumerable.Range(0, points.Length).GroupBy(Find).Select(g => g.ToList())];
    }

    private static double Distance(double x, double y, (double X, double Y) p) => Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
            return 0;
        var half = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[half] : (sorted[half - 1] + sorted[half]) / 2;
    }

    private static double Logistic(double[] weights, double[] features)
    {
        var sum = 0.0;
        for (var i = 0; i < weights.Length; i++)
            sum += weights[i] * features[i];
        return 1 / (1 + Math.Exp(-sum));
    }

    /// <summary>Points in 50 m cells, to find the ones near a place.</summary>
    private sealed class Grid
    {
        private readonly Dictionary<(long, long), List<int>> _cells = [];

        public (double X, double Y)[] Points { get; }

        public Grid((double X, double Y)[] points)
        {
            Points = points;
            for (var i = 0; i < points.Length; i++)
            {
                var key = Key(points[i].X, points[i].Y);
                if (!_cells.TryGetValue(key, out var list))
                    _cells[key] = list = [];
                list.Add(i);
            }
        }

        private static (long, long) Key(double x, double y) => ((long)Math.Floor(x / Cell), (long)Math.Floor(y / Cell));

        /// <summary>The points within <paramref name="distance"/> meters.</summary>
        public IEnumerable<int> Near(double x, double y, double distance)
        {
            var reach = (int)Math.Ceiling(distance / Cell);
            var (cx, cy) = Key(x, y);
            for (var dx = -reach; dx <= reach; dx++)
            for (var dy = -reach; dy <= reach; dy++)
            {
                if (!_cells.TryGetValue((cx + dx, cy + dy), out var list))
                    continue;
                foreach (var i in list)
                {
                    if (Distance(x, y, Points[i]) <= distance)
                        yield return i;
                }
            }
        }

        /// <summary>The nearest point within <paramref name="distance"/> meters, other than <paramref name="except"/>.</summary>
        public int? Nearest(double x, double y, double distance, int except = -1)
        {
            int? best = null;
            var bestDistance = double.MaxValue;
            foreach (var i in Near(x, y, distance))
            {
                var d = Distance(x, y, Points[i]);
                if (i != except && d < bestDistance)
                    (best, bestDistance) = (i, d);
            }
            return best;
        }
    }
}
