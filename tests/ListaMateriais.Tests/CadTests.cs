using System.IO.Compression;
using System.Text;
using ListaMateriais.Cad;

namespace ListaMateriais.Tests;

public class UtmTests
{
    // Reference values computed with PROJ (EPSG:31983, 31982 and 32633).
    [Theory]
    [InlineData(23, true, 333000, 7394000, -23.55578235075691, -46.63618561977696)]
    [InlineData(23, true, 500000, 7400000, -23.51019471580234, -45.0)]
    [InlineData(22, true, 400000, 6700000, -29.8264127672116, -52.03500625483298)]
    [InlineData(33, false, 500000, 4649776.224819178, 42.0, 15.0)]
    [InlineData(23, true, 720000, 9000000, -9.041099311003114, -42.9985980805708)]
    public void MatchesProj(int zone, bool south, double e, double n, double lat, double lon)
    {
        var (la, lo) = Utm.ToLatLon(zone, south, e, n);
        Assert.InRange(la, lat - 1e-7, lat + 1e-7);   // about a centimeter
        Assert.InRange(lo, lon - 1e-7, lon + 1e-7);
    }
}

public class Sad69Tests
{
    // Reference values computed with PROJ: SAD69 / UTM 23S to SIRGAS 2000 with the IBGE shift.
    [Theory]
    [InlineData(453000, 7520000, -22.425941485623834, -45.45714393993941)]
    [InlineData(333000, 7394000, -23.556190544350322, -46.636632179931425)]
    [InlineData(700000, 8000000, -18.079862863355057, -43.11060487492925)]
    public void MatchesProj(double e, double n, double lat, double lon)
    {
        var (la, lo) = Utm.ToLatLon(23, true, e, n, sad69: true);
        Assert.InRange(la, lat - 1e-6, lat + 1e-6);   // about ten centimeters
        Assert.InRange(lo, lon - 1e-6, lon + 1e-6);
    }

    [Theory]
    [InlineData("Datum Horizontal: Chuá (M.G.)", true)]
    [InlineData("PROJEÇÃO UTM - SAD-69", true)]
    [InlineData("Datum: SIRGAS 2000", false)]
    [InlineData("Rua do Chuá", false)]
    public void IsRecognizedFromTheTextsOfTheDrawing(string text, bool expected)
    {
        var drawing = new CadDrawing();
        drawing.Blocks["MOLDURA"] = [new CadEntity { Kind = CadKind.Text, Text = text }];
        Assert.Equal(expected, drawing.MentionsSad69());
    }
}

public class OutsideTheMapTests
{
    private static CadEntity Line(string layer, double x1, double y1, double x2, double y2)
    {
        var line = new CadEntity { Kind = CadKind.Path, Layer = layer };
        line.Points.Add(new CadPoint(x1, y1));
        line.Points.Add(new CadPoint(x2, y2));
        return line;
    }

    [Fact]
    public void LeavesOutTheLegendNearTheOriginAndStrayElements()
    {
        var drawing = new CadDrawing();
        for (var i = 0; i < 10; i++)
            drawing.Model.Add(Line("REDE", 445600 + i * 50, 7459400, 445650 + i * 50, 7459450));
        drawing.Model.Add(Line("CARIMBO", -900, -190, -820, -90));            // the stamp, at small coordinates
        drawing.Model.Add(Line("REDE", 445600, 7459400, 445650, 7259400));    // a line 200 km long
        var settings = new CadGeoSettings(false, 23, true, 1.0, false);

        var map = CadMapBuilder.Build(drawing, settings, new HashSet<string> { "REDE", "CARIMBO" });

        Assert.Equal(10, map.Features.Count);
        Assert.Equal(2, map.OutsideMap);
        Assert.InRange(map.ExtentKm, 0.3, 1.0);
    }
}

public class OffsetTests
{
    [Fact]
    public void MovesAUtmDrawingByTheMetersGiven()
    {
        var settings = new CadGeoSettings(false, 23, true, 1.0, false, EastMeters: -12, NorthMeters: -32);

        Assert.Equal(Utm.ToLatLon(23, true, 332988, 7393968), CadMapBuilder.ToLatLon(settings, 333000, 7394000));
    }

    [Fact]
    public void MovesADrawingInDegreesByTheMetersGiven()
    {
        var settings = new CadGeoSettings(true, 23, true, 1.0, false, EastMeters: 100, NorthMeters: -100);

        var (latitude, longitude) = CadMapBuilder.ToLatLon(settings, -45.0, -22.0);

        Assert.Equal(-22.0 - 0.000898, latitude, 5);
        Assert.Equal(-45.0 + 0.000969, longitude, 5);
    }
}

public class BlockDataTests
{
    private static readonly CadGeoSettings Utm23S = new(false, 23, true, 1.0, false);

    [Fact]
    public void AttributesOfADxfBlockReferenceGoToItsMarker()
    {
        var text = string.Join('\n', "0", "SECTION", "2", "ENTITIES",
            "0", "INSERT", "8", "CAIXAS", "2", "CTO", "66", "1", "10", "333000", "20", "7394000",
            "0", "ATTRIB", "2", "NUMERO", "1", "30",
            "0", "ATTRIB", "2", "PAR", "1", "",
            "0", "ATTRIB", "2", "CAP", "1", "10",
            "0", "SEQEND", "0", "ENDSEC", "0", "EOF");

        var drawing = DxfReader.Read(Encoding.UTF8.GetBytes(text));
        var map = CadMapBuilder.Build(drawing, Utm23S, new HashSet<string> { "CAIXAS" });

        Assert.Equal([("NUMERO", "30"), ("CAP", "10")], drawing.Model.Single().Attributes);
        var marker = map.Features.Single();
        Assert.Equal("CTO · NUMERO 30", marker.Name);
        Assert.Equal([("BLOCO", "CTO"), ("NUMERO", "30"), ("CAP", "10")], marker.Data);
        using var kml = new MemoryStream();
        CadKmzWriter.WriteKml(kml, "t", map, null);
        Assert.Contains("<Data name=\"CAP\"><value>10</value></Data>", Encoding.UTF8.GetString(kml.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockDrawnAwayFromItsInsertionPointIsMarkedWhereItShows()
    {
        // The block was made from a drawing at its own coordinates, and is inserted so that it lands at 333100, 7394000.
        var drawing = new CadDrawing();
        var line = new CadEntity { Kind = CadKind.Path };
        line.Points.Add(new CadPoint(500000, 7700000));
        line.Points.Add(new CadPoint(500010, 7700000));
        drawing.Blocks["CEO"] = [line];
        var insert = new CadEntity { Kind = CadKind.Insert, Layer = "REDE", Block = "CEO" };
        insert.Points.Add(new CadPoint(333100 - 500005, 7394000 - 7700000));
        drawing.Model.Add(insert);

        var map = CadMapBuilder.Build(drawing, Utm23S, new HashSet<string> { "REDE" });

        var expected = Utm.ToLatLon(23, true, 333100, 7394000);
        var (longitude, latitude) = map.Features.Single().Points[0];
        Assert.Equal(expected.Latitude, latitude, 7);
        Assert.Equal(expected.Longitude, longitude, 7);
    }
}

public class DxfReaderTests
{
    private static byte[] Dxf(params (int Code, string Value)[] groups)
    {
        var text = new StringBuilder();
        foreach (var (code, value) in groups)
            text.Append(code).Append('\n').Append(value).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static (int, string)[] Entities(params (int, string)[][] entities) =>
    [
        (0, "SECTION"), (2, "ENTITIES"), .. entities.SelectMany(e => e), (0, "ENDSEC"), (0, "EOF"),
    ];

    [Fact]
    public void ReadsLinesPolylinesCirclesTextsAndInserts()
    {
        var drawing = DxfReader.Read(Dxf(Entities(
            [(0, "LINE"), (8, "REDE"), (62, "1"), (10, "0"), (20, "0"), (11, "10"), (21, "5")],
            [(0, "LWPOLYLINE"), (8, "REDE"), (70, "1"), (10, "0"), (20, "0"), (10, "10"), (20, "0"), (42, "1"), (10, "10"), (20, "10")],
            [(0, "CIRCLE"), (8, "POSTES"), (10, "5"), (20, "5"), (40, "2")],
            [(0, "TEXT"), (8, "TEXTOS"), (10, "1"), (20, "2"), (1, "Poste 1")],
            [(0, "INSERT"), (8, "POSTES"), (2, "CTO"), (10, "3"), (20, "4"), (50, "90")])));

        Assert.Equal(5, drawing.Model.Count);
        var line = drawing.Model[0];
        Assert.Equal("REDE", line.Layer);
        Assert.Equal(1, line.ColorIndex);
        Assert.Equal(new CadPoint(10, 5), line.Points[1]);
        Assert.True(drawing.Model[1].Closed);
        Assert.True(drawing.Model[1].Points.Count > 4);                    // the bulge became an arc
        Assert.True(drawing.Model[2].Closed);
        Assert.All(drawing.Model[2].Points, p => Assert.Equal(2, Math.Sqrt(Math.Pow(p.X - 5, 2) + Math.Pow(p.Y - 5, 2)), 6));
        Assert.Equal("Poste 1", drawing.Model[3].Text);
        Assert.Equal("CTO", drawing.Model[4].Block);
        Assert.Equal(Math.PI / 2, drawing.Model[4].Rotation, 9);
    }

    [Fact]
    public void RejectsOtherFiles()
    {
        Assert.Throws<AppException>(() => DxfReader.Read(Encoding.UTF8.GetBytes("isto não é um desenho\nnem de longe\n")));
    }
}

public class CadMapTests
{
    private static CadDrawing Sample()
    {
        var drawing = new CadDrawing();
        drawing.Layers["REDE"] = new CadLayer("REDE", 1, null, false);
        var line = new CadEntity { Kind = CadKind.Path, Layer = "REDE" };
        line.Points.Add(new CadPoint(333000, 7394000));
        line.Points.Add(new CadPoint(333100, 7394000));
        drawing.Model.Add(line);
        var label = new CadEntity { Kind = CadKind.Text, Layer = "OUTRA", Text = "Praça", ColorIndex = 3 };
        label.Points.Add(new CadPoint(333050, 7394010));
        drawing.Model.Add(label);
        var insert = new CadEntity { Kind = CadKind.Insert, Layer = "REDE", Block = "POSTE" };
        insert.Points.Add(new CadPoint(333000, 7394000));
        drawing.Model.Add(insert);
        var symbol = new CadEntity { Kind = CadKind.Path, Layer = "0", ColorIndex = 0 };
        symbol.Points.Add(new CadPoint(0, 0));
        symbol.Points.Add(new CadPoint(2, 0));
        drawing.Blocks["POSTE"] = [symbol];
        return drawing;
    }

    private static readonly CadGeoSettings Utm23S = new(false, 23, true, 1.0, false);

    [Fact]
    public void PlacesTheDrawingOnTheMapAndKeepsColorsAndLayers()
    {
        var map = CadMapBuilder.Build(Sample(), Utm23S, new HashSet<string> { "REDE", "OUTRA" });
        var line = map.Features.Single(f => f.Kind == GeoKind.Line);
        Assert.Equal(0xFF0000, line.Rgb);                                  // layer REDE is color 1 (red)
        Assert.InRange(line.Points[0].Latitude, -23.5558, -23.5557);
        Assert.InRange(line.Points[0].Longitude, -46.6362, -46.6361);
        Assert.Equal("Praça", map.Features.Single(f => f.Kind == GeoKind.Label).Name);
        Assert.Equal("POSTE", map.Features.Single(f => f.Kind == GeoKind.Point).Name);
        Assert.InRange(map.ExtentKm, 0.05, 0.5);
    }

    [Fact]
    public void LeavesOutUncheckedLayers()
    {
        var map = CadMapBuilder.Build(Sample(), Utm23S, new HashSet<string> { "OUTRA" });
        Assert.Single(map.Features);
    }

    [Fact]
    public void DrawsBlockContentsWhenAsked()
    {
        var map = CadMapBuilder.Build(Sample(), Utm23S with { DrawBlocks = true }, new HashSet<string> { "REDE" });
        // The block's line comes in by the insert, in the insert's layer and (by block) color.
        Assert.Equal(2, map.Features.Count(f => f.Kind == GeoKind.Line));
    }

    [Fact]
    public void PlacesABlockByItsBasePointScaleAndRotation()
    {
        var drawing = new CadDrawing();
        var insert = new CadEntity { Kind = CadKind.Insert, Layer = "L", Block = "B", ScaleX = 2, ScaleY = 2, Rotation = Math.PI / 2 };
        insert.Points.Add(new CadPoint(333000, 7394000));
        drawing.Model.Add(insert);
        // A block drawn around (100, 100) whose base point is (100, 100): that point lands on the insertion point.
        var line = new CadEntity { Kind = CadKind.Path, Layer = "L" };
        line.Points.Add(new CadPoint(100, 100));
        line.Points.Add(new CadPoint(110, 100));
        drawing.Blocks["B"] = [line];
        drawing.BlockBases["B"] = new CadPoint(100, 100);

        var map = CadMapBuilder.Build(drawing, Utm23S with { DrawBlocks = true }, new HashSet<string> { "L" });

        var drawn = map.Features.Single(f => f.Kind == GeoKind.Line);
        var (lat0, lon0) = Utm.ToLatLon(23, true, 333000, 7394000);
        var (lat1, lon1) = Utm.ToLatLon(23, true, 333000, 7394020);      // 10 units × scale 2, turned 90° = 20 m north
        Assert.Equal(lon0, drawn.Points[0].Longitude, 7);
        Assert.Equal(lat0, drawn.Points[0].Latitude, 7);
        Assert.Equal(lon1, drawn.Points[1].Longitude, 7);
        Assert.Equal(lat1, drawn.Points[1].Latitude, 7);
    }

    [Fact]
    public void WritesAKmzWithOneFolderPerLayer()
    {
        var map = CadMapBuilder.Build(Sample(), Utm23S, new HashSet<string> { "REDE", "OUTRA" });
        using var stream = new MemoryStream();
        CadKmzWriter.Write(stream, "Teste & cia", map, [1, 2, 3]);
        stream.Position = 0;
        using var zip = new ZipArchive(stream);
        Assert.Equal("doc.kml", zip.Entries[0].FullName);
        using var kml = new StreamReader(zip.GetEntry("doc.kml")!.Open());
        var text = kml.ReadToEnd();
        Assert.Contains("<name>REDE</name>", text);
        Assert.Contains("<name>OUTRA</name>", text);
        Assert.Contains("<name>Teste &amp; cia</name>", text);
        Assert.Contains("<color>ff0000ff</color>", text);                  // red as aabbggrr
        Assert.NotNull(zip.GetEntry("files/ponto.png"));
    }

    [Fact]
    public void RejectsDrawingsOutsideTheWorld()
    {
        var map = CadMapBuilder.Build(Sample(), new CadGeoSettings(true, 23, true, 1.0, false), new HashSet<string> { "REDE" });
        Assert.Empty(map.Features);                                        // X = 333000 is not a longitude
    }
}

/// <summary>
/// Reads real DWG files of each AutoCAD version. The files are not kept in the repository (they belong to the
/// LibreDWG project, under another license): set DWG_SAMPLES to a folder with example_2000.dwg ... example_2018.dwg
/// to run these; without it they pass without checking anything.
/// </summary>
public class DwgReaderTests
{
    private static string? Samples => Environment.GetEnvironmentVariable("DWG_SAMPLES") is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;

    [Theory]
    [InlineData("2000")]
    [InlineData("2004")]
    [InlineData("2010")]
    [InlineData("2013")]
    [InlineData("2018")]
    public void ReadsEveryVersionTheSame(string version)
    {
        if (Samples is not { } dir)
            return;
        var drawing = DwgReader.Read(Path.Combine(dir, $"example_{version}.dwg"));
        Assert.Equal(25, drawing.Model.Count(e => e.Kind == CadKind.Path));
        Assert.Equal(1, drawing.Model.Count(e => e.Kind == CadKind.Point));
        Assert.Equal(3, drawing.Model.Count(e => e.Kind == CadKind.Text));
        Assert.Equal(10, drawing.Model.Count(e => e.Kind == CadKind.Insert));
        Assert.Equal(0, drawing.Unreadable);
        Assert.Contains(drawing.Layers.Keys, name => name == "Tavolo 3");
        Assert.Contains(drawing.Model, e => e.Text.StartsWith("Teksto granda", StringComparison.Ordinal));
        Assert.Equal(13, drawing.Blocks["CIRKLO_PUNKTOJ"].Count);
        // One of the lines of the drawing, to the centimeter.
        Assert.Contains(drawing.Model, e => e.Kind == CadKind.Path && e.Points.Count == 2
            && Math.Abs(e.Points[0].X - 370.86) < 0.01 && Math.Abs(e.Points[0].Y - 730.63) < 0.01);
    }

    [Fact]
    public void AGarbledFileFailsWithAMessageNotACrash()
    {
        if (Samples is not { } dir)
            return;
        var original = File.ReadAllBytes(Path.Combine(dir, "example_2018.dwg"));
        var random = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            var bytes = (byte[])original.Clone();
            for (var i = 0; i < 20; i++)
                bytes[random.Next(0x80, bytes.Length)] ^= (byte)random.Next(1, 256);
            try
            {
                DwgReader.Read(bytes);
            }
            catch (AppException)
            {
                // The expected way to refuse a damaged file.
            }
        }
    }

    [Fact]
    public void RefusesOtherFilesAndOldVersions()
    {
        Assert.Throws<AppException>(() => DwgReader.Read(new byte[300]));
        var old = new byte[400];
        Encoding.ASCII.GetBytes("AC1009").CopyTo(old, 0);
        Assert.Contains("antiga", Assert.Throws<AppException>(() => DwgReader.Read(old)).Message, StringComparison.Ordinal);
        var truncated = new byte[400];
        Encoding.ASCII.GetBytes("AC1032").CopyTo(truncated, 0);
        Assert.Throws<AppException>(() => DwgReader.Read(truncated));
    }
}

public class StreetAlignerTests
{
    private const double Degree = 111_320;

    // Three streets in a little grid near Tremembé, as the map has them.
    private static readonly Dictionary<string, List<List<(double Lat, double Lon)>>> Streets = new()
    {
        ["Rua Amadeu Pini"] = [[At(0, 0), At(600, 0)]],
        ["Rua Ernesto Naresi"] = [[At(0, 200), At(600, 200)]],
        ["Avenida Sete de Janeiro"] = [[At(300, -200), At(300, 500)]],
    };

    private static (double Lat, double Lon) At(double east, double north) =>
        (-22.96 + north / Degree, -45.55 + east / (Degree * Math.Cos(-22.96 * Math.PI / 180)));

    private static StreetLabel Label(string name, double east, double north)
    {
        var (lat, lon) = At(east, north);
        return new StreetLabel(name, lat, lon);
    }

    [Fact]
    public void FindsTheShiftThatPutsTheNamesOnTheirStreets()
    {
        // The drawing sits 1900 m east and 500 m north of where it should; names a few meters off the street.
        List<StreetLabel> labels =
        [
            Label("Rua Amadeu Pini", 1900 + 100, 500 + 4), Label("Rua Amadeu Pini", 1900 + 450, 500 - 3),
            Label("Rua Ernesto Naresi", 1900 + 150, 500 + 205), Label("Rua Ernesto Naresi", 1900 + 500, 500 + 196),
            Label("Avenida Sete de Janeiro", 1900 + 305, 500 + 100), Label("Avenida Sete de Janeiro", 1900 + 296, 500 + 400),
        ];

        var fit = StreetAligner.Solve(labels, Streets, StreetAligner.SearchMeters);

        Assert.NotNull(fit);
        Assert.InRange(fit.EastMeters, -1906, -1894);
        Assert.InRange(fit.NorthMeters, -506, -494);
        Assert.Equal(3, fit.Streets);
    }

    [Fact]
    public void LeavesADrawingAlreadyOnItsStreetsWhereItIs()
    {
        List<StreetLabel> labels =
        [
            Label("Rua Amadeu Pini", 100, 3), Label("Rua Ernesto Naresi", 400, 197), Label("Avenida Sete de Janeiro", 303, 50),
            Label("Avenida Sete de Janeiro", 298, 350),
        ];

        var fit = StreetAligner.Solve(labels, Streets, StreetAligner.SearchMeters);

        Assert.NotNull(fit);
        Assert.Equal((0.0, 0.0), (fit.EastMeters, fit.NorthMeters));
    }

    [Fact]
    public void GivesUpWhenTooFewStreetsAreOnTheMap()
    {
        List<StreetLabel> labels = [Label("Rua Amadeu Pini", 100, 3), Label("Rua Que Nao Existe", 400, 197)];

        Assert.Null(StreetAligner.Solve(labels, Streets, StreetAligner.SearchMeters));
    }

    [Theory]
    [InlineData("R. ANÍBAL ORTIZ PATO", "Rua ANIBAL ORTIZ PATO")]
    [InlineData("AV 7 DE JANEIRO", "Avenida 7 DE JANEIRO")]
    [InlineData("RUA 8", null)]
    [InlineData("RUA PROJETADA \"A\"", null)]
    [InlineData("POSTE 12", null)]
    public void ReadsStreetNamesFromTheLabels(string text, string? expected) =>
        Assert.Equal(expected, StreetAligner.StreetName(text));
}

public class LocalPlacerTests
{
    // A little town: a curved main road, a few cross streets, and one far off.
    private static readonly List<List<(double X, double Y)>> Roads =
    [
        [.. Enumerable.Range(0, 60).Select(i => (i * 40.0 - 1200, 300 * Math.Sin(i / 9.0)))],
        [(-800, -600), (-760, 500)],
        [(-200, -500), (-150, 700), (-100, 900)],
        [(300, -700), (420, 400)],
        [(900, -300), (1000, 600)],
        [(-1200, 800), (1200, 820)],
        [(3000, 3000), (3500, 3100)],
    ];

    [Fact]
    public void TurnsAndMovesADrawingWithoutCoordinatesOntoTheStreets()
    {
        // The drawing is the town turned 37° clockwise, moved, and drawn near the origin; with lines both sides of each street.
        const double angle = 37;
        var (c, s) = (Math.Cos(-angle * Math.PI / 180), Math.Sin(-angle * Math.PI / 180));
        var drawn = new List<(double X, double Y)>();
        foreach (var (x, y) in LocalPlacer.Densify(Roads[..6], 2))
        {
            foreach (var side in new[] { -5.0, 5.0 })
            {
                var (px, py) = (x + side * 0.6 - 250, y + side * 0.8 + 140);
                drawn.Add((px * c - py * s + 2000, px * s + py * c + 1500));
            }
        }

        var fit = LocalPlacer.Fit(drawn, -23, -45.5, Roads, Roads, double.MaxValue, "", CancellationToken.None);

        Assert.InRange(fit.Place.Rotation, angle - 0.3, angle + 0.3);
        Assert.True(fit.OnStreets > 0.5, $"{fit.OnStreets}");
        // A point of the drawing lands back on the town.
        var (r, q) = (Math.Cos(fit.Place.Rotation * Math.PI / 180), Math.Sin(fit.Place.Rotation * Math.PI / 180));
        var (dx, dy) = (-250.0 * c - 140 * s + 2000, -250 * s + 140 * c + 1500); // where the town's (0, 0) went, less the side shift
        var (mx, my) = (dx * r - dy * q + fit.EastMeters, dx * q + dy * r + fit.NorthMeters);
        Assert.InRange(mx, -3, 3);
        Assert.InRange(my, -3, 3);
    }

    [Theory]
    [InlineData(138_000_000, -36_000_000, 2_000_000, 0.001)] // millimeters, no real coordinates
    [InlineData(5000, 3000, 2000, 1)] // meters, no real coordinates
    [InlineData(454_000, 7_463_000, 2000, 1)] // UTM in meters
    [InlineData(454_000_000, 7_463_000_000, 2_000_000, 0.001)] // UTM in millimeters
    public void FindsTheUnitWhateverWasChosenBefore(double x, double y, double size, double expected)
    {
        var drawing = new CadDrawing();
        for (var i = 0; i < 20; i++)
        {
            var line = new CadEntity { Kind = CadKind.Path };
            line.Points.Add(new CadPoint(x + size * i / 20, y));
            line.Points.Add(new CadPoint(x + size * i / 20, y + size));
            drawing.Model.Add(line);
        }
        double[] units = [1, 0.01, 0.001];
        foreach (var chosen in new[] { 1, 0.001 })
        {
            var settings = new CadGeoSettings(false, 23, true, chosen, false, false, 0, 0);
            Assert.Equal(expected, LocalPlacer.GuessUnit(drawing, settings, new HashSet<string> { "0" }, units));
        }
    }
}

public class StreetNameMatchTests
{
    [Theory]
    [InlineData("Rua MIGUEL A. CARDOSO", "Rua Miguel Alves Cardoso", true)]
    [InlineData("Avenida GENERAL GABRIEL DA FONSECA", "Avenida General Gabriel Rafael da Fonseca", true)]
    [InlineData("Rua ERNESTO NAREZI", "Rua Ernesto Marezi", true)]
    [InlineData("Rua DR. JOSE SILVA", "Rua Doutor José Silva", true)]
    [InlineData("Avenida GENERAL", "Avenida General Gabriel da Fonseca", false)]
    [InlineData("Rua SAO JOSE", "Rua São João", false)]
    [InlineData("Rua SAO PEDRO", "", false)]
    public void KnowsTheSameStreetWrittenInAnotherWay(string drawn, string map, bool same) => Assert.Equal(same, StreetAligner.SameStreet(drawn, map));
}

public class DrawingChoicesTests
{
    private static CadDrawing Drawing(double x, double y, double size)
    {
        var drawing = new CadDrawing();
        var line = new CadEntity { Kind = CadKind.Path };
        line.Points.AddRange([new CadPoint(x, y), new CadPoint(x + size, y + size)]);
        drawing.Model.Add(line);
        return drawing;
    }

    [Fact]
    public void KnowsADrawingInDegrees()
    {
        Assert.True(LocalPlacer.InDegrees(Drawing(-45.5, -22.9, 0.02)));
        Assert.False(LocalPlacer.InDegrees(Drawing(454_000, 7_463_000, 2000)));
        Assert.False(LocalPlacer.InDegrees(Drawing(-50, -20, 800)));
    }

    [Fact]
    public void CorrectsTheZoneByTheCity()
    {
        var settings = new CadGeoSettings(false, 22, true, 1, false, false, 0, 0);
        Assert.Equal(23, LocalPlacer.GuessZone(Drawing(454_000, 7_463_000, 2000), settings, new HashSet<string> { "0" }, [(-22.958, -45.549)]));
        Assert.Equal(22, LocalPlacer.GuessZone(Drawing(454_000, 7_463_000, 2000), settings, new HashSet<string> { "0" }, []));
    }
}

public class PastedPointTests
{
    [Theory]
    [InlineData("-23.0251, -45.5612", -23.0251, -45.5612)]
    [InlineData("-23,0251 -45,5612", -23.0251, -45.5612)]
    [InlineData("https://www.google.com/maps/@-23.0251,-45.5612,17z", -23.0251, -45.5612)]
    public void ReadsThePointAsGoogleMapsGivesIt(string text, double lat, double lon) =>
        Assert.Equal((lat, lon), ListaMateriais.Pages.DwgPage.ParsePoint(text));

    [Fact]
    public void RefusesTextThatIsNoPoint() => Assert.Null(ListaMateriais.Pages.DwgPage.ParsePoint("Taubaté"));
}
