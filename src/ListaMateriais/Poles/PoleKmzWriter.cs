using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>
/// Writes the poles found: one small marker per pole, named after the distributor's code for it, with its
/// ANEEL data in the balloon; and the cable, when there is one, with how sure each pole is and what it does
/// for the cable. Poles the cable needs but the ANEEL base lacks go in a folder of their own, in another color.
/// Written as it goes: a city has some hundred thousand poles.
/// </summary>
internal static class PoleKmzWriter
{
    private const string Icon = "files/poste.png", OutsideIcon = "files/poste-fora.png";
    private static readonly Color PoleColor = Color.FromArgb(0xFF, 0xC1, 0x07);
    private static readonly Color OutsideColor = Color.FromArgb(0xE5, 0x39, 0x35);
    private static readonly Color CableColor = Color.FromArgb(0x1E, 0x88, 0xE5);

    public static void Write(string output, string title, IReadOnlyList<PolePlace> poles, IReadOnlyList<IReadOnlyList<GeoPoint>>? cable)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(output))!;
        var temp = Path.Combine(folder, $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Write(file, title, poles, cable);
            File.Move(temp, output, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            KmzWriter.TryDelete(temp);
            throw new AppException($"Não foi possível salvar \"{Path.GetFileName(output)}\" em:\n{folder}\n\n" +
                                   "Se o arquivo estiver aberto no Google Earth, feche-o e tente de novo.\n\n" +
                                   $"Detalhe: {e.Message}", e);
        }
    }

    public static void Write(Stream output, string title, IReadOnlyList<PolePlace> poles, IReadOnlyList<IReadOnlyList<GeoPoint>>? cable)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var kml = zip.CreateEntry("doc.kml", CompressionLevel.Optimal).Open())
        using (var xml = XmlWriter.Create(kml, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
        {
            xml.WriteStartElement("kml", "http://www.opengis.net/kml/2.2");
            xml.WriteStartElement("Document");
            xml.WriteElementString("name", KmzWriter.Clean(title));
            PoleStyle(xml, "poste", Icon);
            PoleStyle(xml, "fora", OutsideIcon);
            xml.WriteStartElement("Style");
            xml.WriteAttributeString("id", "cabo");
            xml.WriteStartElement("LineStyle");
            xml.WriteElementString("color", SimpleKmzWriter.KmlColor(CableColor, 0xFF));
            xml.WriteElementString("width", "4");
            xml.WriteEndElement();
            xml.WriteEndElement();

            if (cable is { Count: > 0 })
            {
                xml.WriteStartElement("Folder");
                xml.WriteElementString("name", "Cabo");
                foreach (var line in cable)
                {
                    xml.WriteStartElement("Placemark");
                    xml.WriteElementString("styleUrl", "#cabo");
                    xml.WriteStartElement("LineString");
                    xml.WriteElementString("tessellate", "1");
                    xml.WriteElementString("coordinates", string.Join(' ', line.Select(p => $"{Number(p.Longitude)},{Number(p.Latitude)},0")));
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }

            var rated = cable is not null;
            var inBase = poles.Where(p => p.InBase).ToList();
            var outside = poles.Where(p => !p.InBase).ToList();
            Folder(xml, rated && outside.Count > 0 ? $"Postes da ANEEL ({inBase.Count:N0})" : $"Postes ({inBase.Count:N0})", inBase, rated);
            if (outside.Count > 0)
                Folder(xml, $"Postes fora da base da ANEEL ({outside.Count:N0})", outside, rated);
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        Picture(zip, Icon, PoleColor);
        if (poles.Any(p => !p.InBase))
            Picture(zip, OutsideIcon, OutsideColor);
    }

    private static void Picture(ZipArchive zip, string name, Color color)
    {
        using var bitmap = MarkerIcon.Draw(MarkerShape.Circle, color, 32);
        using var picture = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        picture.Write(MarkerIcon.Png(bitmap));
    }

    private static void PoleStyle(XmlWriter xml, string id, string icon)
    {
        xml.WriteStartElement("Style");
        xml.WriteAttributeString("id", id);
        xml.WriteStartElement("IconStyle");
        xml.WriteElementString("scale", "0.6");
        xml.WriteStartElement("Icon");
        xml.WriteElementString("href", icon);
        xml.WriteEndElement();
        xml.WriteEndElement();
        // Names on thousands of poles would cover the map; they show when a pole is clicked.
        xml.WriteStartElement("LabelStyle");
        xml.WriteElementString("scale", "0");
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void Folder(XmlWriter xml, string name, List<PolePlace> poles, bool rated)
    {
        xml.WriteStartElement("Folder");
        xml.WriteElementString("name", name);
        var number = 0;
        foreach (var place in poles)
        {
            var pole = place.Pole;
            xml.WriteStartElement("Placemark");
            xml.WriteElementString("name", place.InBase ? KmzWriter.Clean(pole.Code) : $"Fora da base {++number}");
            xml.WriteStartElement("description");
            xml.WriteCData(Description(place, rated));
            xml.WriteEndElement();
            xml.WriteElementString("styleUrl", place.InBase ? "#poste" : "#fora");
            xml.WriteStartElement("Point");
            xml.WriteElementString("coordinates", $"{Number(pole.Longitude)},{Number(pole.Latitude)},0");
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }

    internal static string RoleName(PoleRole role) => role switch
    {
        PoleRole.Fim => "Fim de rede",
        PoleRole.Derivacao => "Derivação",
        PoleRole.Angulo => "Ângulo",
        _ => "Passagem",
    };

    private static string Percent(double value) => value.ToString("0%", CultureInfo.GetCultureInfo("pt-BR"));

    private static string Description(PolePlace place, bool rated)
    {
        var pole = place.Pole;
        var rows = new List<(string, string)>();
        if (rated)
        {
            rows.Add(("Certeza de que o cabo passa aqui", Percent(place.Certainty) + (place.Certainty < 0.8 ? " (conferir)" : "")));
            rows.Add(("Função", RoleName(place.Role) + (place.Role == PoleRole.Angulo ? $" ({place.Angle:0}°)" : "")));
            if (place.Followed)
                rows.Add(("Origem", "Achado seguindo a fileira de postes ao longo de um trecho do cabo desenhado sem precisão. Conferir."));
        }
        if (!place.InBase)
        {
            rows.Add(("Situação", "Canto do cabo sem poste da ANEEL a menos de 6 m: provável poste não cadastrado pela distribuidora. Conferir em campo."));
            return string.Join("<br>", rows.Select(r => $"<b>{Escape(r.Item1)}:</b> {Escape(r.Item2)}"));
        }
        rows.Add(("Código na distribuidora", pole.Code));
        if (pole.Structure.Length > 0)
            rows.Add(("Estrutura (código ANEEL)", pole.Structure));
        if (pole.Material.Length > 0)
            rows.Add(("Material (código ANEEL)", pole.Material));
        if (pole.Height.Length > 0)
            rows.Add(("Altura (código ANEEL)", pole.Height));
        if (pole.Strength.Length > 0)
            rows.Add(("Esforço (código ANEEL)", pole.Strength));
        rows.Add(("Município (código IBGE)", pole.City.ToString(CultureInfo.InvariantCulture)));
        rows.Add(("Fonte", "ANEEL, BDGD"));
        return string.Join("<br>", rows.Select(r => $"<b>{Escape(r.Item1)}:</b> {Escape(r.Item2)}"));
    }

    private static string Escape(string text) => System.Net.WebUtility.HtmlEncode(KmzWriter.Clean(text));

    private static string Number(double value) => value.ToString("0.#######", CultureInfo.InvariantCulture);

    /// <summary>The same poles as a spreadsheet (CSV, with ";" as Excel in Portuguese expects).</summary>
    public static void WriteCsv(string output, IReadOnlyList<PolePlace> poles, bool rated)
    {
        var text = new StringBuilder("codigo;latitude;longitude;municipio_ibge;estrutura;material;altura;esforco")
            .Append(rated ? ";na_base_aneel;certeza;funcao;angulo;origem\r\n" : "\r\n");
        foreach (var place in poles)
        {
            var pole = place.Pole;
            text.Append(Csv(pole.Code)).Append(';')
                .Append(Decimal(pole.Latitude, "0.#######")).Append(';')
                .Append(Decimal(pole.Longitude, "0.#######")).Append(';')
                .Append(place.InBase ? pole.City.ToString(CultureInfo.InvariantCulture) : "").Append(';')
                .Append(Csv(pole.Structure)).Append(';').Append(Csv(pole.Material)).Append(';')
                .Append(Csv(pole.Height)).Append(';').Append(Csv(pole.Strength));
            if (rated)
            {
                text.Append(';').Append(place.InBase ? "sim" : "nao").Append(';').Append(Decimal(place.Certainty, "0.00")).Append(';')
                    .Append(RoleName(place.Role)).Append(';').Append(place.Role == PoleRole.Angulo ? Decimal(place.Angle, "0") : "").Append(';')
                    .Append(place.Followed ? "fileira" : place.InBase ? "modelo" : "canto_do_cabo");
            }
            text.Append("\r\n");
        }
        try
        {
            File.WriteAllText(output, text.ToString(), new UTF8Encoding(true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AppException($"Não foi possível salvar \"{Path.GetFileName(output)}\". Se estiver aberto no Excel, feche e tente de novo.\n\nDetalhe: {e.Message}", e);
        }
    }

    private static string Decimal(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture).Replace('.', ',');

    private static string Csv(string value) =>
        value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
}
