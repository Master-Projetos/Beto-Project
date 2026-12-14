using System.ComponentModel;
using System.Drawing.Drawing2D;
using ListaMateriais.Cad;
using ListaMateriais.Kmz;

namespace ListaMateriais.Pages;

/// <summary>
/// A map of the poles found, with the streets, rivers and towns of OpenStreetMap behind (vector tiles of
/// OpenFreeMap, drawn here). The wheel zooms where the mouse is, dragging moves, a double click zooms in; resting
/// the mouse on a pole tells what it is. Yellow: poles of the ANEEL base; hollow: to be checked; red: outside the base.
/// </summary>
internal sealed class PoleMap : Control
{
    public enum DotKind { Sure, Doubt, Outside }

    /// <summary>A pole on the map, and what the tip says about it.</summary>
    public readonly record struct Dot(GeoPoint Point, DotKind Kind, string? Info = null);

    private static readonly Color Land = Color.FromArgb(0xF2, 0xEF, 0xE9);
    private static readonly Color WaterColor = Color.FromArgb(0xAA, 0xD3, 0xDF);
    private static readonly Color RoadEdge = Color.FromArgb(0xC9, 0xC4, 0xBA);
    private static readonly Color MajorRoad = Color.FromArgb(0xF9, 0xD9, 0x8C);
    private static readonly Color CableColor = Color.FromArgb(0x1E, 0x6F, 0xC8);
    private static readonly Color PoleColor = Color.FromArgb(0xFF, 0xC1, 0x07);
    private static readonly Color PoleEdge = Color.FromArgb(0x8A, 0x5A, 0x00);
    private static readonly Color OutsideColor = Color.FromArgb(0xE5, 0x39, 0x35);
    private static readonly Color OutsideEdge = Color.FromArgb(0x8E, 0x1B, 0x18);
    private const string Credit = "© OpenStreetMap · OpenFreeMap · postes: ANEEL";

    /// <summary>Most tiles fetched for one view; past this a coarser zoom is used.</summary>
    private const int MaxTiles = 36;

    // Places in Web Mercator, 0 to 1 across the world (x east, y south).
    private (double X, double Y)[][] _cable = [];
    private (double X, double Y)[] _at = [];
    private Dot[] _dots = [];
    private string? _empty;

    // The view: the place at the middle and how many pixels the whole world is wide.
    private double _cx = 0.5, _cy = 0.5, _scale = 256;
    private bool _fitted;
    private Point? _drag;
    private int _hover = -1;

    private readonly Dictionary<(int Z, int X, int Y), Tile?> _tiles = [];
    private readonly HashSet<(int Z, int X, int Y)> _loading = [];
    private readonly ToolTip _tip = new() { InitialDelay = 150, ReshowDelay = 50 };
    private readonly Button _fit = new() { Text = "Ver tudo", AutoSize = true, FlatStyle = FlatStyle.System, Cursor = Cursors.Default };
    private readonly Button _in = new() { Text = "+", Width = 30, FlatStyle = FlatStyle.System, Cursor = Cursors.Default };
    private readonly Button _out = new() { Text = "−", Width = 30, FlatStyle = FlatStyle.System, Cursor = Cursors.Default };

    /// <summary>A tile in Web Mercator, ready to draw.</summary>
    private sealed record Tile(List<(int Rank, (double X, double Y)[] Line)> Roads, List<(double X, double Y)[]> Rivers,
        List<(double X, double Y)[]> Water, List<(int Rank, string Name, (double X, double Y) At)> Places);

    public PoleMap()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Land;
        MinimumSize = new Size(200, 260);
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = "Mapa dos postes";
        Cursor = Cursors.Hand;
        _fit.Click += (_, _) => Fit();
        _in.Click += (_, _) => ZoomAt(new Point(Width / 2, Height / 2), 2);
        _out.Click += (_, _) => ZoomAt(new Point(Width / 2, Height / 2), 0.5);
        Controls.AddRange([_fit, _in, _out]);
        PlaceButtons();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _tip.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Shows a cable and its poles; with <paramref name="keepView"/>, where the user was looking stays.</summary>
    public void Set(IReadOnlyList<IReadOnlyList<GeoPoint>> cable, Dot[] dots, bool keepView = false, string? empty = null)
    {
        _cable = [.. cable.Select(l => l.Select(Mercator).ToArray())];
        _dots = dots;
        _at = [.. dots.Select(d => Mercator(d.Point))];
        _empty = empty;
        _hover = -1;
        _tip.SetToolTip(this, null);
        if (!keepView || !_fitted)
            Fit();
        Invalidate();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool HasContent => _cable.Length > 0 || _dots.Length > 0;

    /// <summary>Everything in view.</summary>
    public void Fit()
    {
        var all = _cable.SelectMany(l => l).Concat(_at).ToList();
        if (all.Count == 0 || Width < 20 || Height < 20)
        {
            _fitted = false;
            Invalidate();
            return;
        }
        var (left, right) = (all.Min(p => p.X), all.Max(p => p.X));
        var (top, bottom) = (all.Min(p => p.Y), all.Max(p => p.Y));
        (_cx, _cy) = ((left + right) / 2, (top + bottom) / 2);
        var margin = LogicalToDeviceUnits(30);
        _scale = Math.Clamp(Math.Min((Width - 2 * margin) / Math.Max(right - left, 1e-9), (Height - 2 * margin) / Math.Max(bottom - top, 1e-9)),
            256, MaxScale);
        _fitted = true;
        Invalidate();
    }

    /// <summary>About 2 cm of screen for a meter at the most.</summary>
    private const double MaxScale = 256.0 * (1 << 22);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        PlaceButtons();
        if (!_fitted && HasContent)
            Fit();
    }

    private void PlaceButtons()
    {
        var pad = LogicalToDeviceUnits(8);
        _out.Location = new Point(Width - pad - _out.Width, pad);
        _in.Location = new Point(_out.Left - _in.Width - 2, pad);
        _fit.Location = new Point(_in.Left - _fit.PreferredSize.Width - 6, pad);
        _in.Height = _out.Height = _fit.Height = _fit.PreferredSize.Height;
    }

    // ---- Projection ----------------------------------------------------------------------------

    private static (double X, double Y) Mercator(GeoPoint p) => Mercator(p.Latitude, p.Longitude);

    private static (double X, double Y) Mercator(double lat, double lon)
    {
        var sin = Math.Sin(Math.Clamp(lat, -85, 85) * Math.PI / 180);
        return ((lon + 180) / 360, 0.5 - Math.Log((1 + sin) / (1 - sin)) / (4 * Math.PI));
    }

    private PointF Screen((double X, double Y) m) => new((float)((m.X - _cx) * _scale + Width / 2.0), (float)((m.Y - _cy) * _scale + Height / 2.0));

    private (double X, double Y) World(Point p) => (_cx + (p.X - Width / 2.0) / _scale, _cy + (p.Y - Height / 2.0) / _scale);

    /// <summary>Meters per pixel at the middle of the view.</summary>
    private double MetersPerPixel()
    {
        var lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * _cy))) * 180 / Math.PI;
        return 40_075_016 * Math.Cos(lat * Math.PI / 180) / _scale;
    }

    // ---- Mouse ---------------------------------------------------------------------------------

    private void ZoomAt(Point at, double factor)
    {
        var before = World(at);
        _scale = Math.Clamp(_scale * factor, 256, MaxScale);
        var after = World(at);
        _cx += before.X - after.X;
        _cy += before.Y - after.Y;
        _fitted = true;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(e.Location, Math.Pow(1.25, e.Delta / 120.0));
        if (e is HandledMouseEventArgs handled)
            handled.Handled = true;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left)
            _drag = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag is { } from)
        {
            _cx -= (e.X - from.X) / _scale;
            _cy -= (e.Y - from.Y) / _scale;
            _drag = e.Location;
            Cursor = Cursors.SizeAll;
            Invalidate();
            return;
        }
        // The pole under the mouse, if any.
        var reach = LogicalToDeviceUnits(7);
        var (best, bestDistance) = (-1, (double)reach * reach);
        for (var i = 0; i < _at.Length; i++)
        {
            var p = Screen(_at[i]);
            var d = (p.X - e.X) * (p.X - e.X) + (p.Y - e.Y) * (p.Y - e.Y);
            if (d < bestDistance)
                (best, bestDistance) = (i, d);
        }
        if (best != _hover)
        {
            _hover = best;
            _tip.SetToolTip(this, best >= 0 ? _dots[best].Info : null);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _drag = null;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        ZoomAt(e.Location, e.Button == MouseButtons.Right ? 0.5 : 2);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Add or Keys.Subtract or Keys.Oemplus or Keys.OemMinus || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = 80 / _scale;
        switch (e.KeyCode)
        {
            case Keys.Left: _cx -= step; break;
            case Keys.Right: _cx += step; break;
            case Keys.Up: _cy -= step; break;
            case Keys.Down: _cy += step; break;
            case Keys.Add or Keys.Oemplus: ZoomAt(new Point(Width / 2, Height / 2), 1.5); return;
            case Keys.Subtract or Keys.OemMinus: ZoomAt(new Point(Width / 2, Height / 2), 1 / 1.5); return;
            case Keys.Home: Fit(); return;
            default: return;
        }
        e.Handled = true;
        Invalidate();
    }

    // ---- Tiles ---------------------------------------------------------------------------------

    /// <summary>The tiles in view at the zoom that suits the scale (tiles of 512 pixels), coarser when too many.</summary>
    private (int Z, List<(int X, int Y)> Tiles) InView()
    {
        var z = Math.Clamp((int)Math.Round(Math.Log2(_scale / 512)), 0, 14);
        while (true)
        {
            var n = 1 << z;
            var (left, top) = World(Point.Empty);
            var (right, bottom) = World(new Point(Width, Height));
            int X(double v) => Math.Clamp((int)Math.Floor(v * n), 0, n - 1);
            var tiles = new List<(int, int)>();
            for (var x = X(left); x <= X(right); x++)
            for (var y = X(top); y <= X(bottom); y++)
                tiles.Add((x, y));
            if (tiles.Count <= MaxTiles || z == 0)
                return (z, tiles);
            z--;
        }
    }

    private async void Load(int z, int x, int y)
    {
        if (!_loading.Add((z, x, y)))
            return;
        var tile = await Task.Run(async () =>
        {
            var map = await StreetTiles.MapTileAsync(z, x, y, CancellationToken.None).ConfigureAwait(false);
            return map is null ? null : Project(map);
        });
        _loading.Remove((z, x, y));
        // Only the last few hundred tiles are kept in memory.
        if (_tiles.Count > 400)
            _tiles.Clear();
        _tiles[(z, x, y)] = tile;
        if (!IsDisposed)
            Invalidate();
    }

    private static Tile Project(StreetTiles.MapTile map)
    {
        static (double X, double Y)[] Line(List<(double Lat, double Lon)> line) => [.. line.Select(p => Mercator(p.Lat, p.Lon))];
        return new Tile(
            [.. map.Roads.Select(r => (Rank(r.Class), Line(r.Line)))],
            [.. map.Rivers.Select(Line)],
            [.. map.Water.Select(Line)],
            [.. map.Places.Select(p => (PlaceRank(p.Class), p.Name, Mercator(p.Point.Lat, p.Point.Lon)))]);
    }

    /// <summary>0 for highways, 1 for main roads, 2 for streets, 3 for tracks and paths.</summary>
    private static int Rank(string kind) => kind switch
    {
        "motorway" or "trunk" => 0,
        "primary" or "secondary" => 1,
        "tertiary" or "minor" or "service" or "residential" or "unclassified" or "living_street" => 2,
        _ => 3,
    };

    private static int PlaceRank(string kind) => kind switch
    {
        "city" => 0,
        "town" => 1,
        "village" or "suburb" => 2,
        _ => 3,
    };

    // ---- Drawing -------------------------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Land);
        if (!HasContent)
        {
            if (_empty is not null)
                TextRenderer.DrawText(g, _empty, Font, ClientRectangle, Ui.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            DrawBorder(g);
            return;
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        DrawBackground(g);
        DrawCable(g);
        DrawDots(g);
        DrawScale(g);
        TextRenderer.DrawText(g, Credit, Font, new Point(Width - TextRenderer.MeasureText(Credit, Font).Width - 4, Height - Font.Height - 4), Ui.Muted);
        DrawBorder(g);
    }

    private void DrawBorder(Graphics g)
    {
        using var pen = new Pen(Focused ? Ui.Accent : Ui.Border);
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    private void DrawBackground(Graphics g)
    {
        var (z, visible) = InView();
        var shown = new List<Tile>();
        foreach (var (x, y) in visible)
        {
            if (_tiles.TryGetValue((z, x, y), out var tile))
            {
                if (tile is not null)
                    shown.Add(tile);
            }
            else
                Load(z, x, y);
        }
        using (var water = new SolidBrush(WaterColor))
        {
            foreach (var ring in shown.SelectMany(t => t.Water).Where(r => r.Length >= 3))
                g.FillPolygon(water, [.. ring.Select(Screen)]);
        }
        using (var river = new Pen(WaterColor, 1.5f))
        {
            foreach (var line in shown.SelectMany(t => t.Rivers))
                g.DrawLines(river, [.. line.Select(Screen)]);
        }
        // Small streets thin; main roads wider, in yellow over a darker edge.
        var meters = MetersPerPixel();
        for (var rank = 3; rank >= 0; rank--)
        {
            var width = (float)Math.Clamp((rank switch { 0 => 22, 1 => 16, 2 => 10, _ => 5 }) / meters, rank <= 1 ? 1.6 : 0.8, rank <= 1 ? 9 : 6);
            using var edge = new Pen(RoadEdge, width + 1.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var fill = new Pen(rank <= 1 ? MajorRoad : Color.White, width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            var lines = shown.SelectMany(t => t.Roads).Where(r => r.Rank == rank).Select(r => r.Line.Select(Screen).ToArray()).ToList();
            foreach (var line in lines)
                g.DrawLines(edge, line);
            foreach (var line in lines)
                g.DrawLines(fill, line);
        }
        // Names of the towns, the bigger first, without covering each other.
        var taken = new List<RectangleF>();
        using var halo = new SolidBrush(Color.FromArgb(200, Land));
        foreach (var (rank, name, at) in shown.SelectMany(t => t.Places).OrderBy(p => p.Rank).DistinctBy(p => p.Name))
        {
            var font = rank == 0 ? Ui.BoldFont : Font;
            var p = Screen(at);
            var size = TextRenderer.MeasureText(name, font);
            var box = new RectangleF(p.X - size.Width / 2f, p.Y - size.Height / 2f, size.Width, size.Height);
            if (!ClientRectangle.IntersectsWith(Rectangle.Round(box)) || taken.Any(t => t.IntersectsWith(box)))
                continue;
            taken.Add(box);
            g.FillRectangle(halo, box);
            TextRenderer.DrawText(g, name, font, Point.Round(box.Location), Color.FromArgb(0x55, 0x55, 0x55));
        }
    }

    private void DrawCable(Graphics g)
    {
        using var pen = new Pen(CableColor, LogicalToDeviceUnits(3)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        foreach (var line in _cable.Where(l => l.Length >= 2))
            g.DrawLines(pen, [.. line.Select(Screen)]);
    }

    private void DrawDots(Graphics g)
    {
        // Small when crowded: a dot no bigger than the space between poles on screen.
        var inView = _at.Count(p => ClientRectangle.Contains(Point.Round(Screen(p))));
        var size = LogicalToDeviceUnits(inView > 4000 ? 3 : inView > 800 ? 5 : MetersPerPixel() < 1.5 ? 11 : 8);
        using var dot = new SolidBrush(PoleColor);
        using var hollow = new SolidBrush(Color.White);
        using var red = new SolidBrush(OutsideColor);
        using var edge = new Pen(PoleEdge, 1);
        using var redEdge = new Pen(OutsideEdge, 1);
        var bounds = ClientRectangle;
        bounds.Inflate(size, size);
        // The red ones last, on top: they are the ones to look at.
        foreach (var i in Enumerable.Range(0, _dots.Length).OrderBy(i => _dots[i].Kind == DotKind.Outside))
        {
            var p = Screen(_at[i]);
            if (!bounds.Contains(Point.Round(p)))
                continue;
            var rect = new RectangleF(p.X - size / 2f, p.Y - size / 2f, size, size);
            var kind = _dots[i].Kind;
            g.FillEllipse(kind switch { DotKind.Outside => red, DotKind.Doubt => hollow, _ => dot }, rect);
            g.DrawEllipse(kind == DotKind.Outside ? redEdge : edge, rect);
        }
    }

    /// <summary>A bar of a round length at the bottom left.</summary>
    private void DrawScale(Graphics g)
    {
        var meters = MetersPerPixel() * LogicalToDeviceUnits(100);
        var round = new[] { 1, 2, 5 }.SelectMany(m => Enumerable.Range(0, 8).Select(e => m * Math.Pow(10, e))).Where(v => v <= meters).DefaultIfEmpty(1).Max();
        var pixels = (float)(round / MetersPerPixel());
        var (x, y) = (LogicalToDeviceUnits(10), Height - LogicalToDeviceUnits(14));
        using var pen = new Pen(Color.FromArgb(0x44, 0x44, 0x44), 2);
        g.DrawLines(pen, [new PointF(x, y - 5), new PointF(x, y), new PointF(x + pixels, y), new PointF(x + pixels, y - 5)]);
        var text = round >= 1000 ? $"{round / 1000:0} km" : $"{round:0} m";
        TextRenderer.DrawText(g, text, Font, new Point(x + 4, y - Font.Height - 2), Color.FromArgb(0x44, 0x44, 0x44));
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}
