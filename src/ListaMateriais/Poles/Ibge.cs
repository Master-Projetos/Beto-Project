using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ListaMateriais.Kmz;

namespace ListaMateriais.Poles;

/// <summary>A municipality, with its IBGE code (the same the poles of ANEEL carry).</summary>
internal sealed record City(int Code, string Name, string State)
{
    public override string ToString() => $"{Name} - {State}";
}

/// <summary>The municipalities of IBGE and their borders, from IBGE's open services.</summary>
internal static class Ibge
{
    private const string Cities = "https://servicodados.ibge.gov.br/api/v1/localidades/municipios";
    private const string Border = "https://servicodados.ibge.gov.br/api/v3/malhas/municipios/{0}?formato=application/vnd.geo%2Bjson&qualidade=minima";

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ListaMateriais", Updater.Current.ToString()));
        return http;
    }

    /// <summary>Every municipality of Brazil, kept for three months.</summary>
    public static async Task<List<City>> CitiesAsync(CancellationToken cancel)
    {
        var file = Path.Combine(Aneel.Folder, "municipios.txt");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(90))
        {
            var kept = (await File.ReadAllLinesAsync(file, cancel).ConfigureAwait(false))
                .Select(line => line.Split('\t')).Where(parts => parts.Length == 3)
                .Select(parts => new City(int.Parse(parts[0], CultureInfo.InvariantCulture), parts[1], parts[2])).ToList();
            if (kept.Count > 5000)
                return kept;
        }

        var json = JsonNode.Parse(await Http.GetStringAsync(Cities, cancel).ConfigureAwait(false))?.AsArray() ?? [];
        var cities = new List<City>();
        foreach (var item in json)
        {
            if (item?["id"]?.GetValue<int>() is not { } code || item["nome"]?.GetValue<string>() is not { } name)
                continue;
            // A few new municipalities have no micro-region: their state comes from the immediate region.
            var state = item["microrregiao"]?["mesorregiao"]?["UF"]?["sigla"]?.GetValue<string>()
                        ?? item["regiao-imediata"]?["regiao-intermediaria"]?["UF"]?["sigla"]?.GetValue<string>() ?? string.Empty;
            cities.Add(new City(code, name, state));
        }
        if (cities.Count == 0)
            throw new AppException("O IBGE não mandou a lista de municípios. Tente de novo mais tarde.");
        cities.Sort((a, b) => string.Compare(a.ToString(), b.ToString(), StringComparison.CurrentCulture));
        Directory.CreateDirectory(Aneel.Folder);
        await File.WriteAllLinesAsync(file, cities.Select(c => $"{c.Code}\t{c.Name}\t{c.State}"), cancel).ConfigureAwait(false);
        return cities;
    }

    /// <summary>The city the user typed: "São José dos Campos", "sao jose dos campos - sp", "Bom Jesus/PI".</summary>
    public static List<City> Find(IReadOnlyList<City> cities, string typed)
    {
        var text = typed.Trim();
        var state = string.Empty;
        var cut = text.LastIndexOfAny(['-', '/']);
        if (cut > 0 && text[(cut + 1)..].Trim() is { Length: 2 } uf)
            (text, state) = (text[..cut].Trim(), uf.ToUpperInvariant());
        var plain = AddressText.Plain(text);
        return [.. cities.Where(c => AddressText.Plain(c.Name) == plain && (state.Length == 0 || c.State == state))];
    }

    /// <summary>The border of the municipality, simplified; rings in longitude and latitude.</summary>
    public static async Task<List<GeoPoint[]>> BorderAsync(City city, CancellationToken cancel)
    {
        var url = string.Format(CultureInfo.InvariantCulture, Border, city.Code);
        var json = JsonNode.Parse(await Http.GetStringAsync(url, cancel).ConfigureAwait(false));
        var rings = new List<GeoPoint[]>();
        foreach (var feature in json?["features"]?.AsArray() ?? [])
        {
            var geometry = feature?["geometry"];
            var polygons = geometry?["type"]?.GetValue<string>() switch
            {
                "Polygon" => [geometry["coordinates"]],
                "MultiPolygon" => geometry["coordinates"]?.AsArray().ToList() ?? [],
                _ => [],
            };
            foreach (var polygon in polygons)
            {
                foreach (var ring in polygon?.AsArray() ?? [])
                {
                    var points = (ring?.AsArray() ?? []).Select(p => p!.AsArray())
                        .Select(p => new GeoPoint(p[1]!.GetValue<double>(), p[0]!.GetValue<double>())).ToArray();
                    if (points.Length >= 3)
                        rings.Add(points);
                }
            }
        }
        if (rings.Count == 0)
            Trace.TraceWarning("IBGE sem contorno para {0}", city);
        return rings;
    }
}
