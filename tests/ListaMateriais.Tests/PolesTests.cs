using System.Text;
using ListaMateriais.Kmz;
using ListaMateriais.Poles;

namespace ListaMateriais.Tests;

public class PolePickerTests
{
    private const double Latitude = -23.2, Longitude = -45.9;

    /// <summary>A point <paramref name="east"/> and <paramref name="north"/> meters from a spot in São José dos Campos.</summary>
    internal static GeoPoint At(double east, double north) =>
        new(Latitude + north / 111_320, Longitude + east / (111_320 * Math.Cos(Latitude * Math.PI / 180)));

    internal static Pole Pole(string code, double east, double north)
    {
        var point = At(east, north);
        return new Pole(code, point.Latitude, point.Longitude, 3549904, "", "", "", "");
    }

    /// <summary>Distances between poles along the street: uneven, as on a real street.</summary>
    private static readonly double[] Spans = [31, 28, 35, 30, 33, 27, 36, 29, 32, 34];

    /// <summary>
    /// An L-shaped street: poles "R1"... along it, east and then north, and a parallel street 40 m away whose poles
    /// ("X1"...) the cable does not pass.
    /// </summary>
    private static (List<(double X, double Y)> Street, List<Pole> Poles) Town()
    {
        var street = new List<(double X, double Y)> { (0, 0) };
        foreach (var span in Spans[..6])
            street.Add((street[^1].X + span, 0));
        foreach (var span in Spans[6..])
            street.Add((street[^1].X, street[^1].Y + span));
        var poles = street.Select((p, i) => Pole($"R{i + 1}", p.X, p.Y)).ToList();
        poles.AddRange(street.Take(7).Select((p, i) => Pole($"X{i + 1}", p.X + 5, -40)));
        return (street, poles);
    }

    /// <summary>The cable as a designer draws it: one line per span, ending 1.5 m short of each pole, moved by a shift.</summary>
    private static List<IReadOnlyList<GeoPoint>> Drawn(List<(double X, double Y)> street, double east = 0, double north = 0)
    {
        var lines = new List<IReadOnlyList<GeoPoint>>();
        for (var i = 1; i < street.Count; i++)
        {
            var (a, b) = (street[i - 1], street[i]);
            var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            var (ux, uy) = ((b.X - a.X) / length * 1.5, (b.Y - a.Y) / length * 1.5);
            lines.Add([At(a.X + ux + east, a.Y + uy + north), At(b.X - ux + east, b.Y - uy + north)]);
        }
        return lines;
    }

    private static List<string> Codes(IEnumerable<PolePlace> places) => [.. places.Select(p => p.Pole.Code).Order()];

    private static List<string> Street(int count) => [.. Enumerable.Range(1, count).Select(i => $"R{i}").Order()];

    [Fact]
    public void DrawnPoleToPole_TakesThePolesOfTheStreetOnly()
    {
        var (street, poles) = Town();

        var picker = new PolePicker(Drawn(street), poles);

        Assert.Equal(Street(street.Count), Codes(picker.Chosen));
        Assert.All(picker.Chosen, p => Assert.True(p.Certainty > 0.9, $"{p.Pole.Code}: {p.Certainty}"));
        Assert.False(picker.Freehand);
        Assert.True(picker.Shift < 0.5);
        Assert.Equal(1, picker.Tied, 3);
        // The spans end 1.5 m short of each pole.
        Assert.Equal(Spans.Sum() - 3 * Spans.Length, picker.Length, 2);
    }

    [Fact]
    public void ShiftedDrawing_IsMovedOntoThePoles()
    {
        var (street, poles) = Town();

        var picker = new PolePicker(Drawn(street, east: 7, north: -4), poles);

        Assert.Equal(-7, picker.ShiftEast, 0);
        Assert.Equal(4, picker.ShiftNorth, 0);
        Assert.Equal(Street(street.Count), Codes(picker.Chosen));
        // The cable shown is the moved one.
        Assert.Equal(At(1.5, 0).Longitude, picker.Cable.SelectMany(l => l).Min(p => p.Longitude), 6);
    }

    [Fact]
    public void CornerWithoutPole_IsAPoleOutsideTheBase()
    {
        var (street, poles) = Town();
        // The base lacks the pole at the corner of the L.
        poles.RemoveAll(p => p.Code == "R7");

        var picker = new PolePicker(Drawn(street), poles);

        var corner = Assert.Single(picker.Chosen, p => !p.InBase);
        Assert.Equal(string.Empty, corner.Pole.Code);
        // Where the two spans end, a meter or so from the corner.
        Assert.InRange(PlaneMeters(corner.Pole.Point).X, street[6].X - 1.5, street[6].X + 1.5);
        Assert.InRange(PlaneMeters(corner.Pole.Point).Y, street[6].Y - 1.5, street[6].Y + 1.5);
        Assert.Equal(PoleRole.Angulo, corner.Role);
        Assert.Equal(90, corner.Angle, 0);
        Assert.Equal(street.Count, picker.Chosen.Count);
    }

    private static (double X, double Y) PlaneMeters(GeoPoint point) =>
        ((point.Longitude - Longitude) * 111_320 * Math.Cos(Latitude * Math.PI / 180), (point.Latitude - Latitude) * 111_320);

    [Fact]
    public void Roles_EndsBranchesAndTurns()
    {
        var (street, poles) = Town();
        var cable = Drawn(street);
        // A branch from R4 to the south, to a new pole.
        poles.Add(Pole("B1", street[3].X, -30));
        cable.Add([At(street[3].X, -1.5), At(street[3].X, -28.5)]);

        var picker = new PolePicker(cable, poles);
        PolePlace Of(string code) => picker.Chosen.Single(p => p.Pole.Code == code);

        Assert.Equal(PoleRole.Fim, Of("R1").Role);
        Assert.Equal(PoleRole.Fim, Of("R11").Role);
        Assert.Equal(PoleRole.Fim, Of("B1").Role);
        Assert.Equal(PoleRole.Derivacao, Of("R4").Role);
        Assert.Equal(PoleRole.Angulo, Of("R7").Role);
        Assert.Equal(PoleRole.Passagem, Of("R3").Role);
    }

    [Fact]
    public void CableDrawnTwiceSideBySide_CountsEachPoleOnce()
    {
        var (street, poles) = Town();
        var cable = Drawn(street);
        cable.AddRange(Drawn(street, north: 0.8));

        var picker = new PolePicker(cable, poles);

        Assert.Equal(Street(street.Count), Codes(picker.Chosen));
    }

    [Fact]
    public void Freehand_TakesThePolesUnderTheLine()
    {
        var (_, poles) = Town();
        // Drawn freehand 2 m off the poles: a point every 5 m along the street, both ends away from any pole.
        var random = new Random(3);
        List<GeoPoint> line = [.. Enumerable.Range(0, 38).Select(i => At(-15 + i * 5, 2 + (random.NextDouble() - 0.5) * 0.6))];

        var picker = new PolePicker([line], poles);

        Assert.True(picker.Freehand);
        Assert.Equal(Street(6), Codes(picker.Chosen));
        Assert.All(picker.Chosen, p => Assert.True(p.InBase));
    }

    [Fact]
    public void CoarseRoute_FollowsTheRowOfPolesAlongIt()
    {
        // A road route drawn with a point every 600 m; the poles run 20 m to its side, 80 m apart, and a few stray ones
        // stand around (a branch crossing, houses).
        var poles = Enumerable.Range(0, 38).Select(i => Pole($"L{i}", i * 80 + 10, 20)).ToList();
        poles.AddRange([Pole("S1", 1000, -45), Pole("S2", 1500, 48), Pole("S3", 2200, -30)]);
        List<GeoPoint> route = [.. Enumerable.Range(0, 6).Select(i => At(i * 600, 0))];

        var picker = new PolePicker([route], poles);

        var codes = picker.Chosen.Select(p => p.Pole.Code).ToList();
        Assert.True(codes.Count(c => c.StartsWith('L')) >= 34, string.Join(",", codes));
        Assert.DoesNotContain(codes, c => c.StartsWith('S'));
        Assert.True(picker.Followed > 0);
        Assert.All(picker.Chosen.Where(p => p.Followed), p => Assert.True(p.Certainty < 0.8));
        Assert.True(new PoleChoice("", "", picker.Chosen).LongestGap < 300);
    }

    [Fact]
    public void CoarseRoute_WithoutARow_TakesNothingAstray()
    {
        // Scattered poles near a coarse route, none in a row along it.
        var random = new Random(5);
        var poles = Enumerable.Range(0, 30).Select(i => Pole($"S{i}", random.Next(0, 3000), random.Next(-48, 48))).ToList();

        var picker = new PolePicker([[At(0, 0), At(600, 0), At(1200, 0), At(1800, 0), At(2400, 0), At(3000, 0)]], poles);

        Assert.True(picker.Followed <= 3, $"{picker.Followed}");
    }

    [Fact]
    public void LongestGap_DoesNotJumpBetweenPiecesOfTheCable()
    {
        List<PolePlace> poles = [new(Pole("A", 0, 0), 0, 0), new(Pole("B", 30, 0), 30, 0),
                                 new(Pole("C", 5000, 0), 5000, 0, Piece: 1), new(Pole("D", 5040, 0), 5040, 0, Piece: 1)];

        Assert.Equal(40, new PoleChoice("", "", poles).LongestGap);
    }

    [Fact]
    public void Corridor_KeepsOnlyPolesNearTheCable()
    {
        var near = PoleFinder.Corridor([[At(0, 0), At(5000, 5000)]], 250);

        Assert.True(near(Pole("1", 2500, 2600)));
        Assert.False(near(Pole("2", 4000, 0)));
        Assert.False(near(Pole("3", 0, 5000)));
    }

    [Fact]
    public void CableAwayFromPoles_FindsNone()
    {
        var (_, poles) = Town();

        var picker = new PolePicker([[At(0, 200), At(300, 200)]], poles);

        Assert.Empty(picker.Chosen);
        Assert.Equal(0, picker.Tied);
    }

    [Fact]
    public void NoCable_IsEmpty()
    {
        var picker = new PolePicker([], [Pole("1", 0, 0)]);

        Assert.Empty(picker.Chosen);
        Assert.Equal(0, picker.Length);
    }

    private static PolePlace Place(string code, double station, double certainty = 1, PoleRole role = PoleRole.Passagem) =>
        new(Pole(code, station, 0), station, 0, certainty, role);

    [Fact]
    public void Choose_GivesThreeOptionsOfTheNumberAsked()
    {
        List<PolePlace> pool = [.. Enumerable.Range(0, 20).Select(i => Place($"P{i}", i * 30, 0.6 + i % 4 * 0.1))];

        var choices = PolePicker.Choose(pool, 5);

        Assert.Equal(["Espalhados por igual", "Os de maior certeza", "Amarração primeiro"], choices.Select(c => c.Name));
        Assert.All(choices, c => Assert.Equal(5, c.Poles.Count));
        Assert.All(choices, c => Assert.Equal(c.Poles.OrderBy(p => p.Station), c.Poles));
        Assert.Equal(["P0", "P5", "P9", "P14", "P19"], choices[0].Poles.Select(p => p.Pole.Code));
        Assert.All(choices[1].Poles, p => Assert.Equal(0.9, p.Certainty, 6));
    }

    [Fact]
    public void Choose_Surest_StillCoversTheWholeCable()
    {
        // The sure ones all at the start: the option still takes one pole in each stretch.
        List<PolePlace> pool = [.. Enumerable.Range(0, 20).Select(i => Place($"P{i}", i * 30, i < 10 ? 0.95 : 0.6))];

        var surest = PolePicker.Choose(pool, 4)[1];

        Assert.Equal(4, surest.Poles.Count);
        Assert.True(surest.LongestGap <= 300, $"{surest.LongestGap}");
        Assert.Contains(surest.Poles, p => p.Station >= 450);
    }

    [Fact]
    public void Choose_Anchors_TakesEndsBranchesAndTurnsFirst()
    {
        List<PolePlace> pool = [.. Enumerable.Range(0, 10).Select(i => Place($"P{i}", i * 30))];
        pool[0] = pool[0] with { Role = PoleRole.Fim };
        pool[9] = pool[9] with { Role = PoleRole.Fim };
        pool[4] = pool[4] with { Role = PoleRole.Angulo };

        var anchors = PolePicker.Choose(pool, 4)[2];

        Assert.Contains(anchors.Poles, p => p.Pole.Code == "P0");
        Assert.Contains(anchors.Poles, p => p.Pole.Code == "P9");
        Assert.Contains(anchors.Poles, p => p.Pole.Code == "P4");
        Assert.Equal(4, anchors.Poles.Count);
    }

    [Fact]
    public void Choose_MoreThanThereAre_TakesAll()
    {
        List<PolePlace> pool = [Place("A", 0), Place("B", 30)];

        var choices = PolePicker.Choose(pool, 10);

        Assert.All(choices, c => Assert.Equal(2, c.Poles.Count));
        Assert.Equal(30, choices[0].LongestGap);
    }

    [Fact]
    public void Choose_FromPicker_FillsWithTheNextMostLikely()
    {
        var (street, poles) = Town();
        var picker = new PolePicker(Drawn(street), poles);

        var choices = picker.Choose(picker.Chosen.Count + picker.Extra.Count + 5);

        Assert.All(choices, c => Assert.Equal(picker.Chosen.Count + picker.Extra.Count, c.Poles.Count));
    }

    [Fact]
    public void Simplify_KeepsOnlyTheBends()
    {
        (double X, double Y)[] line = [(0, 0), (10, 0.5), (20, -0.5), (30, 0), (30, 10), (30.4, 20), (30, 30)];

        var simple = PolePicker.Simplify(line, 2);

        Assert.Equal([(0, 0), (30, 0), (30, 30)], simple);
    }
}

public class AneelTests
{
    [Theory]
    [InlineData("EDP_SP_391_2025-12-31_V11_20260830-0340", "EDP SP", 391, "2025-12-31")]
    [InlineData("CEMIG-D_4950_2024-12-31_V10_20250620-1131", "CEMIG-D", 4950, "2024-12-31")]
    public void Parse_ReadsNameCodeAndDate(string title, string name, int code, string date)
    {
        var distributor = Aneel.Parse(title, "abc");

        Assert.NotNull(distributor);
        Assert.Equal(name, distributor.Name);
        Assert.Equal(code, distributor.Code);
        Assert.Equal(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), distributor.Date);
        Assert.Equal("abc", distributor.Id);
    }

    [Theory]
    [InlineData("Base de dados geográfica")]
    [InlineData("EDP_SP_2025-12-31")]
    public void Parse_IgnoresOtherTitles(string title) => Assert.Null(Aneel.Parse(title, "abc"));

    [Fact]
    public void Inside_UsesEvenOdd()
    {
        GeoPoint[] outer = [new(0, 0), new(0, 10), new(10, 10), new(10, 0)];
        GeoPoint[] hole = [new(4, 4), new(4, 6), new(6, 6), new(6, 4)];

        Assert.True(Geometry.Inside([outer, hole], new GeoPoint(2, 2)));
        Assert.False(Geometry.Inside([outer, hole], new GeoPoint(5, 5)));
        Assert.False(Geometry.Inside([outer, hole], new GeoPoint(12, 5)));
    }

    [Fact]
    public void Serving_TakesTheMainDistributorAndLeavesTheEdgeOnesApart()
    {
        static GeoPoint[] Square(double south, double west, double north, double east) =>
            [new(south, west), new(south, east), new(north, east), new(north, west)];
        var main = new Distributor("1", "Principal", 1, new DateOnly(2025, 12, 31), 0);
        var edge = new Distributor("2", "Vizinha", 2, new DateOnly(2025, 12, 31), 0);
        var far = new Distributor("3", "Longe", 3, new DateOnly(2025, 12, 31), 0);
        List<Aneel.Area> areas =
        [
            Aneel.MakeArea(1, [Square(0, 0, 10, 9.5)]),
            Aneel.MakeArea(2, [Square(0, 9.5, 10, 20)]),
            Aneel.MakeArea(3, [Square(50, 50, 60, 60)]),
        ];
        var samples = PoleFinder.Inside([Square(0, 0, 10, 10)]);

        var (serving, others) = PoleFinder.Serving([main, edge, far], areas, samples, sure: 0.3, maybe: 0.03);

        Assert.Equal([main], serving);
        Assert.Equal([edge], others);
    }
}

public class IbgeTests
{
    private static readonly List<City> Cities =
    [
        new(3549904, "São José dos Campos", "SP"),
        new(2201903, "Bom Jesus", "PI"),
        new(4302303, "Bom Jesus", "RS"),
    ];

    [Theory]
    [InlineData("São José dos Campos", 3549904)]
    [InlineData("sao jose dos campos - sp", 3549904)]
    [InlineData("SÃO JOSÉ DOS CAMPOS", 3549904)]
    [InlineData("Bom Jesus/PI", 2201903)]
    [InlineData("bom jesus - rs", 4302303)]
    public void Find_TakesTheNameWithOrWithoutTheState(string typed, int code) =>
        Assert.Equal([code], Ibge.Find(Cities, typed).Select(c => c.Code));

    [Fact]
    public void Find_GivesEveryCityWithTheName() => Assert.Equal(2, Ibge.Find(Cities, "Bom Jesus").Count);

    [Fact]
    public void Find_GivesNothingForAnUnknownName() => Assert.Empty(Ibge.Find(Cities, "Atlântida"));

    [Fact]
    public void City_ShowsTheState() => Assert.Equal("Bom Jesus - PI", Cities[1].ToString());
}

public class PoleKmzWriterTests
{
    [Fact]
    public void Write_PutsEveryPoleAndTheCable()
    {
        PolePlace[] poles = [new(PolePickerTests.Pole("12345", 0, 0) with { Structure = "PD", Material = "CC" }, 0, 0, 0.97, PoleRole.Fim),
                             new(PolePickerTests.Pole("67890", 40, 0), 40, 0, 0.6, PoleRole.Fim)];
        IReadOnlyList<IReadOnlyList<GeoPoint>> cable = [[PolePickerTests.At(0, 0), PolePickerTests.At(40, 0)]];
        using var stream = new MemoryStream();

        PoleKmzWriter.Write(stream, "Postes do cabo", poles, cable);
        var content = KmlReader.Read(stream.ToArray(), "x", "postes.kmz");

        var points = content.Features.Where(f => f.Kind == FeatureKind.Point).ToList();
        Assert.Equal(["12345", "67890"], points.Select(p => p.Name));
        Assert.Equal(poles[0].Pole.Latitude, points[0].Points[0].Latitude, 6);
        Assert.Equal(poles[0].Pole.Longitude, points[0].Points[0].Longitude, 6);
        Assert.Single(content.Features, f => f.Kind == FeatureKind.Line);
        var kml = Kml(stream);
        Assert.Contains("97%", kml);
        Assert.Contains("60% (conferir)", kml);
        Assert.Contains("Fim de rede", kml);
    }

    [Fact]
    public void Write_PolesOutsideTheBase_GoInTheirOwnFolder()
    {
        var outside = PolePickerTests.Pole("", 40, 0);
        PolePlace[] poles = [new(PolePickerTests.Pole("1", 0, 0), 0, 0), new(outside, 40, 0, 0.8, PoleRole.Angulo, 90, InBase: false)];
        using var stream = new MemoryStream();

        PoleKmzWriter.Write(stream, "Postes do cabo", poles, [[PolePickerTests.At(0, 0), PolePickerTests.At(40, 0)]]);
        var content = KmlReader.Read(stream.ToArray(), "x", "postes.kmz");

        var point = Assert.Single(content.Features, f => f.Kind == FeatureKind.Point && f.Name == "Fora da base 1");
        Assert.Contains("fora da base", point.Folder, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Postes da ANEEL (1)", Kml(stream));
        Assert.Contains("Ângulo (90°)", System.Net.WebUtility.HtmlDecode(Kml(stream)));
    }

    private static string Kml(MemoryStream stream)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(stream.ToArray()));
        using var reader = new StreamReader(zip.GetEntry("doc.kml")!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void Write_WithoutCable_HasOnlyPoles()
    {
        using var stream = new MemoryStream();

        PoleKmzWriter.Write(stream, "Cidade", [new PolePlace(PolePickerTests.Pole("1", 0, 0), 0, 0)], null);
        var content = KmlReader.Read(stream.ToArray(), "x", "postes.kmz");

        Assert.All(content.Features, f => Assert.Equal(FeatureKind.Point, f.Kind));
        Assert.DoesNotContain("Certeza", Kml(stream));
    }

    [Fact]
    public void WriteCsv_UsesSemicolonsAndDecimalCommas()
    {
        var file = Path.Combine(Path.GetTempPath(), $"postes-{Guid.NewGuid():N}.csv");
        try
        {
            PoleKmzWriter.WriteCsv(file, [new PolePlace(new Pole("A;1", -23.25, -45.5, 3549904, "PD", "CC", "11", "300"), 0, 0)], rated: false);
            var lines = File.ReadAllLines(file, Encoding.UTF8);

            Assert.Equal("codigo;latitude;longitude;municipio_ibge;estrutura;material;altura;esforco", lines[0]);
            Assert.Equal("\"A;1\";-23,25;-45,5;3549904;PD;CC;11;300", lines[1]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void WriteCsv_AlongACable_SaysHowSureAndWhatEachPoleDoes()
    {
        var file = Path.Combine(Path.GetTempPath(), $"postes-{Guid.NewGuid():N}.csv");
        try
        {
            PolePlace[] poles = [new(new Pole("7", -23.25, -45.5, 3549904, "", "", "", ""), 0, 0, 0.934, PoleRole.Derivacao),
                                 new(new Pole("", -23.26, -45.5, 0, "", "", "", ""), 10, 0, 0.71, PoleRole.Angulo, 87.4, InBase: false)];
            PoleKmzWriter.WriteCsv(file, poles, rated: true);
            var lines = File.ReadAllLines(file, Encoding.UTF8);

            Assert.EndsWith(";na_base_aneel;certeza;funcao;angulo;origem", lines[0]);
            Assert.EndsWith(";sim;0,93;Derivação;;modelo", lines[1]);
            Assert.EndsWith(";nao;0,71;Ângulo;87;canto_do_cabo", lines[2]);
        }
        finally
        {
            File.Delete(file);
        }
    }
}

public class FileGdbTests
{
    private const double Origin = -400, Scale = 1e9;

    private static void Utf16(List<byte> b, string text)
    {
        b.Add((byte)text.Length);
        b.AddRange(Encoding.Unicode.GetBytes(text));
    }

    private static void VarUInt(List<byte> b, ulong value)
    {
        while (value >= 0x80)
        {
            b.Add((byte)(value | 0x80));
            value >>= 7;
        }
        b.Add((byte)value);
    }

    private static void VarInt(List<byte> b, long value)
    {
        var rest = (ulong)Math.Abs(value);
        var first = (byte)(rest & 0x3F);
        if (value < 0)
            first |= 0x40;
        rest >>= 6;
        if (rest > 0)
            first |= 0x80;
        b.Add(first);
        while (rest > 0)
        {
            var next = (byte)(rest & 0x7F);
            rest >>= 7;
            if (rest > 0)
                next |= 0x80;
            b.Add(next);
        }
    }

    private static void StringField(List<byte> b, string name)
    {
        Utf16(b, name);
        Utf16(b, string.Empty);
        b.Add((byte)GdbFieldType.String);
        b.AddRange(BitConverter.GetBytes(50));
        b.Add(1); // nullable
        VarUInt(b, 0);
    }

    /// <summary>A PONNOT-like table: object id, a point, the code, the kind and the municipality.</summary>
    private static byte[] Table(params (string? Code, string Kind, GeoPoint Point)[] rows)
    {
        var fields = new List<byte>();
        fields.AddRange(BitConverter.GetBytes(4));
        fields.AddRange(BitConverter.GetBytes(0));
        fields.AddRange(BitConverter.GetBytes((short)5));
        Utf16(fields, "OBJECTID");
        Utf16(fields, string.Empty);
        fields.AddRange([(byte)GdbFieldType.ObjectId, 4, 2]);
        Utf16(fields, "SHAPE");
        Utf16(fields, string.Empty);
        fields.AddRange([(byte)GdbFieldType.Geometry, 0, 1]);
        var wkt = Encoding.Unicode.GetBytes("GEOGCS[\"SIRGAS 2000\"]");
        fields.AddRange(BitConverter.GetBytes((ushort)wkt.Length));
        fields.AddRange(wkt);
        fields.Add(0); // no M, no Z
        foreach (var value in new[] { Origin, Origin, Scale, 1e-9, -50, -30, -40, -10 })
            fields.AddRange(BitConverter.GetBytes(value));
        fields.AddRange([0, 1, 0, 0, 0]);
        fields.AddRange(BitConverter.GetBytes(0.1));
        StringField(fields, "COD_ID");
        StringField(fields, "TIP_PN");
        StringField(fields, "MUN");

        var table = new List<byte>();
        var header = new byte[40];
        BitConverter.GetBytes(3).CopyTo(header, 0);
        BitConverter.GetBytes(rows.Length).CopyTo(header, 4);
        BitConverter.GetBytes(40L).CopyTo(header, 32);
        table.AddRange(header);
        table.AddRange(BitConverter.GetBytes(fields.Count));
        table.AddRange(fields);

        // A deleted row first: only its size, negative, and its old bytes.
        table.AddRange(BitConverter.GetBytes(-3));
        table.AddRange([9, 9, 9]);
        foreach (var (code, kind, point) in rows)
        {
            var row = new List<byte> { (byte)(code is null ? 0b0010 | 0b1000 : 0b1000) }; // MUN always null
            var shape = new List<byte>();
            VarUInt(shape, 1);
            VarUInt(shape, (ulong)Math.Round((point.Longitude - Origin) * Scale) + 1);
            VarUInt(shape, (ulong)Math.Round((point.Latitude - Origin) * Scale) + 1);
            VarUInt(row, (ulong)shape.Count);
            row.AddRange(shape);
            foreach (var text in new[] { code, kind })
            {
                if (text is null)
                    continue;
                var bytes = Encoding.UTF8.GetBytes(text);
                VarUInt(row, (ulong)bytes.Length);
                row.AddRange(bytes);
            }
            table.AddRange(BitConverter.GetBytes(row.Count));
            table.AddRange(row);
        }
        return [.. table];
    }

    [Fact]
    public void Reader_ReadsFieldsRowsAndPoints()
    {
        var bytes = Table(("SJC-1", "POS", new GeoPoint(-23.18, -45.88)), (null, "EST", new GeoPoint(-23.5, -46.1)));
        var reader = new GdbTableReader(new MemoryStream(bytes));

        Assert.Equal(["OBJECTID", "SHAPE", "COD_ID", "TIP_PN", "MUN"], reader.Fields.Select(f => f.Name));
        Assert.Equal(2, reader.RowCount);
        var shape = reader.Fields[1];

        var first = reader.Next()!;
        Assert.Equal("SJC-1", first["COD_ID"]);
        Assert.Equal("POS", first["TIP_PN"]);
        Assert.Null(first["MUN"]);
        var point = GdbTableReader.Point(shape, first["SHAPE"] as byte[])!.Value;
        Assert.Equal(-23.18, point.Latitude, 8);
        Assert.Equal(-45.88, point.Longitude, 8);

        var second = reader.Next()!;
        Assert.Null(second["COD_ID"]);
        Assert.Equal("EST", second["TIP_PN"]);
        Assert.Null(reader.Next());
    }

    [Fact]
    public void Parts_ReadsTheRingsOfAPolygon()
    {
        var field = new GdbField("SHAPE", GdbFieldType.Geometry, true, Origin, Origin, Scale);
        (double Lon, double Lat)[] ring = [(-46, -23), (-45, -23), (-45, -22), (-46, -23)];
        var shape = new List<byte>();
        VarUInt(shape, 5);
        VarUInt(shape, (ulong)ring.Length);
        VarUInt(shape, 1);
        for (var i = 0; i < 4; i++)
            VarUInt(shape, 0); // extent, not used
        long x = 0, y = 0;
        foreach (var (lon, lat) in ring)
        {
            var (nx, ny) = ((long)Math.Round((lon - Origin) * Scale), (long)Math.Round((lat - Origin) * Scale));
            VarInt(shape, nx - x);
            VarInt(shape, ny - y);
            (x, y) = (nx, ny);
        }

        var parts = GdbTableReader.Parts(field, [.. shape]);

        var part = Assert.Single(parts);
        Assert.Equal(4, part.Length);
        Assert.Equal(-45, part[1].Longitude, 8);
        Assert.Equal(-22, part[2].Latitude, 8);
    }

    [Fact]
    public void Index_GivesThePositionOfEachRow()
    {
        var tablx = new List<byte>();
        tablx.AddRange(BitConverter.GetBytes(3));
        tablx.AddRange(BitConverter.GetBytes(1)); // blocks
        tablx.AddRange(BitConverter.GetBytes(3)); // rows
        tablx.AddRange(BitConverter.GetBytes(5)); // bytes per offset
        foreach (var offset in new long[] { 40, 0, 0x1_0000_0010 })
            tablx.AddRange(BitConverter.GetBytes(offset).Take(5));

        Assert.Equal([40L, 0L, 0x1_0000_0010L], GdbIndex.Offsets([.. tablx]));
    }
}
