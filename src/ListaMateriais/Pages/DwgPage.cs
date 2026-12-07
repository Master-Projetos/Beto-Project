using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ListaMateriais.Cad;
using ListaMateriais.Kmz;

namespace ListaMateriais.Pages;

/// <summary>
/// Turns a DWG (or DXF) drawing into a KMZ for Google Earth: reads the drawing, places it on the map from its UTM
/// coordinates, and writes one folder per layer with the colors of the drawing.
/// </summary>
internal sealed class DwgPage : Page
{
    private static readonly double[] UnitScales = [1.0, 0.01, 0.001];

    private readonly DropZone _drop = new() { Prompt = "Arraste o DWG (ou DXF) aqui" };
    private readonly RadioButton _utm = new() { Text = "UTM", AutoSize = true, Margin = new Padding(0, 4, 8, 0) };
    private readonly RadioButton _degrees = new() { Text = "Já está em graus (X = longitude, Y = latitude)", AutoSize = true, Margin = new Padding(14, 4, 0, 0) };
    private readonly ComboBox _zone = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly ComboBox _hemisphere = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
    private readonly ComboBox _unit = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly ComboBox _datum = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly NumericUpDown _east = Offset();
    private readonly NumericUpDown _north = Offset();
    private readonly Button _align = Ui.Secondary(new Button { Text = "Acertar pelas ruas", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(14, 3, 0, 3) });
    private readonly TextBox _near = new() { Width = 320, PlaceholderText = "ex.: -23.0251, -45.5612 ou Parque das Fontes, Tremembé" };
    private readonly Button _placeNear = Ui.Secondary(new Button { Text = "Posicionar", AutoSize = true, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(8, 3, 0, 3) });
    private readonly FlowLayoutPanel _nearRow;
    private readonly CheckBox _blocks = new() { Text = "Desenhar também o conteúdo dos blocos (símbolos), não só um ponto em cada", AutoSize = true };
    private readonly ListView _layers = new()
    {
        View = View.Details, CheckBoxes = true, FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, MinimumSize = new Size(0, 130),
    };
    private readonly WrapLabel _where = new() { ForeColor = Ui.Muted };
    private readonly WrapLabel _summary = new() { ForeColor = Ui.Muted };
    private readonly Button _generate = Ui.Primary(new Button { Text = "Gerar KMZ", Font = Ui.BigButtonFont, Height = 44, Enabled = false });
    private readonly ProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25, Height = 4, Visible = false };
    private readonly Button _openOutput = Ui.Secondary(new Button { Text = "Abrir arquivo", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });
    private readonly Button _showOutput = Ui.Secondary(new Button { Text = "Mostrar na pasta", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });

    private string? _path;
    private string? _lastOutput;
    private CadDrawing? _drawing;
    private bool _loading;
    private bool _busy;
    private bool _saysSad69;
    private int _outside;

    // A drawing without real coordinates: true once seen, and where it was put on the map (null until found).
    private bool _local;
    private LocalFit? _place;

    // What was corrected in the choices for this drawing, to tell the user.
    private string _corrected = string.Empty;

    public override string Title => "&DWG para KMZ";
    public override string Glyph => "\uE81E";

    private static NumericUpDown Offset() => new() { Minimum = -50000, Maximum = 50000, DecimalPlaces = 1, Width = 90 };

    /// <summary>The button Enter triggers while this page is showing.</summary>
    public Button MainButton => _generate;

    public DwgPage()
    {
        _nearRow = Stack.Flow(new Label { Text = "Ponto, bairro ou endereço da obra:", AutoSize = true, Margin = new Padding(0, 7, 6, 0) },
            _near, _placeNear);
        _nearRow.Visible = false;
        var (degrees, zone, south, unit, drawBlocks) = Config.LoadDwgOptions();
        _utm.Checked = !degrees;
        _degrees.Checked = degrees;
        for (var z = 17; z <= 25; z++)
        {
            // Zone z spans longitudes 6z-186 to 6z-180 (west of Greenwich).
            _zone.Items.Add($"{z}  ({186 - 6 * z}° a {180 - 6 * z}° O)");
        }
        for (var z = 1; z <= 60; z++)
        {
            if (z is < 17 or > 25)
                _zone.Items.Add($"{z}");
        }
        _zone.SelectedIndex = zone is >= 17 and <= 25 ? zone - 17 : 9 + Enumerable.Range(1, 60).Where(z => z is < 17 or > 25).ToList().IndexOf(zone);
        _hemisphere.Items.AddRange(["Sul", "Norte"]);
        _hemisphere.SelectedIndex = south ? 0 : 1;
        _unit.Items.AddRange(["Metros", "Centímetros", "Milímetros"]);
        _unit.SelectedIndex = unit;
        _blocks.Checked = drawBlocks;
        // Not remembered: each drawing says (or does not) which datum it is in.
        _datum.Items.AddRange(["SIRGAS 2000 / WGS 84", "SAD 69 (desenhos antigos)"]);
        _datum.SelectedIndex = 0;

        _layers.Columns.Add("Camada", 280);
        _layers.Columns.Add("Elementos", 90, HorizontalAlignment.Right);
        _layers.Columns.Add("No desenho", 160);
        _layers.ClientSizeChanged += (_, _) => _layers.Columns[2].Width =
            Math.Max(100, _layers.ClientSize.Width - _layers.Columns[0].Width - _layers.Columns[1].Width);

        SetContent(new Stack()
            .Title("DWG para KMZ", "Coloca um desenho do AutoCAD no mapa do Google Earth. Lê DWG do AutoCAD 2000 a 2018 " +
                                   "(e DXF em texto) aqui mesmo, sem programas externos.")
            .Add(_drop, bottom: 14)
            .Caption("Coordenadas do desenho")
            .Add(Stack.Flow(_utm, new Label { Text = "Zona:", AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, _zone,
                new Label { Text = "Hemisfério:", AutoSize = true, Margin = new Padding(12, 7, 6, 0) }, _hemisphere), bottom: 2)
            .Add(_degrees, bottom: 6)
            .Add(Stack.Flow(new Label { Text = "O desenho está em:", AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, _unit,
                new Label { Text = "Datum:", AutoSize = true, Margin = new Padding(12, 7, 6, 0) }, _datum), bottom: 4)
            .Add(Stack.Flow(new Label { Text = "Ajuste fino, em metros:  para leste", AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, _east,
                new Label { Text = "para norte", AutoSize = true, Margin = new Padding(12, 7, 6, 0) }, _north, _align), bottom: 2)
            .Add(Ui.Hint("Ao abrir um desenho, o programa procura no mapa (OpenStreetMap, pela internet) as ruas cujos nomes estão " +
                         "escritos nele e move o desenho para cima delas. Também dá para medir com a régua do Google Earth e " +
                         "preencher à mão (negativo vai para oeste ou sul). O valor fica guardado para este arquivo."), bottom: 4)
            .Add(Ui.Hint("Para o Brasil: São Paulo e a maior parte do Sudeste ficam na zona 23 Sul; o Rio Grande do Sul, na 22; " +
                         "o Nordeste, entre 23 e 25. Se o desenho cair no lugar errado, troque a zona."), bottom: 8)
            .Add(_where, bottom: 4)
            .Add(_nearRow, bottom: 8)
            .Caption("Camadas")
            .Add(_layers, fill: true)
            .Add(_blocks, top: 8)
            .Add(_summary, top: 8)
            .Add(_generate, top: 10)
            .Add(_progress, top: 4)
            .Add(Stack.Flow(_openOutput, _showOutput), top: 8), 840);

        _drop.Activated += (_, _) => Browse();
        // The two options sit in different panels, so they are kept exclusive by hand.
        _utm.CheckedChanged += (_, _) =>
        {
            if (_utm.Checked && _degrees.Checked)
                _degrees.Checked = false;
            OptionsChanged();
        };
        _degrees.CheckedChanged += (_, _) =>
        {
            if (_degrees.Checked && _utm.Checked)
                _utm.Checked = false;
            OptionsChanged();
        };
        _zone.SelectedIndexChanged += (_, _) => OptionsChanged();
        _hemisphere.SelectedIndexChanged += (_, _) => OptionsChanged();
        _unit.SelectedIndexChanged += (_, _) => OptionsChanged();
        _blocks.CheckedChanged += (_, _) => OptionsChanged();
        _datum.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading)
                ShowPlace();
        };
        _layers.ItemChecked += (_, _) =>
        {
            if (!_loading)
                ShowPlace();
        };
        _east.ValueChanged += (_, _) => OffsetChanged();
        _north.ValueChanged += (_, _) => OffsetChanged();
        _align.Click += (_, _) =>
        {
            if (_busy || _drawing is null)
                return;
            Detect(_drawing);
            if (_local)
                PlaceLocal(userAsked: true, near: null);
            else
                Align(userAsked: true, near: null);
        };
        _placeNear.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_near.Text) || _busy)
                return;
            // A point pasted from Google Maps, or a neighborhood / address looked up in OpenStreetMap.
            var point = ParsePoint(_near.Text) ?? await LookUpAsync(_near.Text.Trim());
            if (point is null)
            {
                Dialogs.Warn(this, "Lugar não encontrado", "O OpenStreetMap não achou esse lugar. Escreva o bairro e a cidade " +
                                                           "(por exemplo \"Parque das Fontes, Tremembé\") ou cole um ponto do Google Maps.");
                return;
            }
            if (_busy || _drawing is null)
                return;
            Detect(_drawing);
            // With coordinates, by the names of its streets there first; else turned and fitted onto the streets there.
            if (_local)
                PlaceLocal(userAsked: true, point);
            else
                Align(userAsked: true, point);
        };
        _generate.Click += (_, _) => Generate();
        _openOutput.Click += (_, _) => OpenOutput();
        _showOutput.Click += (_, _) =>
        {
            if (_lastOutput is not null)
                Ui.ShowInFolder(_lastOutput);
        };
        ShowMode();
        ShowSummary();
    }

    private int ZoneNumber => _zone.SelectedIndex switch
    {
        < 0 => 23,
        <= 8 => 17 + _zone.SelectedIndex,
        _ => Enumerable.Range(1, 60).Where(z => z is < 17 or > 25).ElementAt(_zone.SelectedIndex - 9),
    };

    private CadGeoSettings Settings => _place is { } place
        ? new(false, ZoneNumber, true, UnitScales[Math.Max(0, _unit.SelectedIndex)], _blocks.Checked, false,
            place.EastMeters + (double)_east.Value, place.NorthMeters + (double)_north.Value, place.Place)
        : OwnSettings;

    /// <summary>The coordinates of the drawing itself, whatever place it was put in.</summary>
    private CadGeoSettings OwnSettings => new(_degrees.Checked, ZoneNumber, _hemisphere.SelectedIndex == 0,
            UnitScales[Math.Max(0, _unit.SelectedIndex)], _blocks.Checked, _datum.SelectedIndex == 1,
            _place is null ? (double)_east.Value : 0, _place is null ? (double)_north.Value : 0);

    /// <summary>
    /// Corrects the choices that cannot be right for this drawing (degrees or UTM, the unit), left from the last one or
    /// chosen by mistake, and sees whether it has real coordinates.
    /// </summary>
    private void Detect(CadDrawing drawing)
    {
        var loading = _loading;
        _loading = true;
        var all = drawing.Model.Select(e => e.Layer).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var before = (_degrees.Checked, _unit.SelectedIndex);
        var degrees = LocalPlacer.InDegrees(drawing);
        (degrees ? _degrees : _utm).Checked = true;
        _unit.SelectedIndex = degrees ? 0 : Math.Max(0, Array.IndexOf(UnitScales, LocalPlacer.GuessUnit(drawing, OwnSettings, all, UnitScales)));
        _local = LocalPlacer.HasNoCoordinates(drawing, OwnSettings, all);
        if (before != (_degrees.Checked, _unit.SelectedIndex))
            _corrected = $"Corrigido automaticamente: o desenho está em {(degrees ? "graus" : _unit.Text.ToLowerInvariant())}.";
        ShowMode();
        _loading = loading;
    }

    /// <summary>"-23.0251, -45.5612", "-23,0251 -45,5612" or a Google Maps link ("...@-23.0251,-45.5612,17z").</summary>
    internal static (double Lat, double Lon)? ParsePoint(string text)
    {
        var m = Regex.Match(text, @"(-?\d{1,2}\.\d+)\s*[,;]?\s*(-?\d{1,3}\.\d+)");
        if (!m.Success)
            m = Regex.Match(text, @"(-?\d{1,2},\d+)\s*[; ]\s*(-?\d{1,3},\d+)");
        if (!m.Success)
            return null;
        var lat = double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        var lon = double.Parse(m.Groups[2].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        return lat is >= -90 and <= 90 && lon is >= -180 and <= 180 ? (lat, lon) : null;
    }

    /// <summary>
    /// Puts a drawing without real coordinates on the map (see <see cref="LocalPlacer"/>): by the street written in it, or
    /// around the point the user pasted.
    /// </summary>
    private async void PlaceLocal(bool userAsked, (double Lat, double Lon)? near)
    {
        if (_busy || _drawing is null || _path is null)
            return;
        var drawing = _drawing;
        var path = _path;
        var start = OwnSettings;
        var layers = CheckedLayers;
        SetBusy(true, "Procurando o lugar do desenho...");
        _align.Enabled = _placeNear.Enabled = false;
        var progress = new Progress<string>(text => _generate.Text = text);
        string message;
        var ok = false;
        try
        {
            using var geocoder = new NominatimGeocoder();
            using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var fit = await LocalPlacer.FindAsync(drawing, start, layers, geocoder, progress, cancel.Token, near);
            if (!ReferenceEquals(drawing, _drawing))
                return;
            if (fit is null && near is not null)
            {
                message = "As camadas marcadas não têm linhas suficientes para posicionar o desenho com a unidade escolhida. " +
                          "Confira \"O desenho está em\" e marque a camada das ruas.";
            }
            else if (fit is null)
            {
                message = "Este desenho não tem coordenadas reais (foi desenhado perto do ponto 0,0) e a rua escrita nele não está no mapa " +
                          "(OpenStreetMap). Escreva abaixo o bairro da obra (ou cole um ponto do Google Maps) e clique em Posicionar.";
            }
            else
            {
                // The fine adjustment was for where it was before.
                SetOffset(path, 0, 0);
                _place = fit;
                Config.TrySave(() => Config.SaveDwgPlace(path, fit));
                message = double.IsNaN(fit.OnStreets)
                    ? "Desenho colocado com o meio no ponto informado, sem girar: não foi possível encaixá-lo nas ruas " +
                      "(os servidores do mapa podem estar ocupados). Clique em Posicionar para tentar de novo ou acerte com o ajuste fino, se preciso."
                    : $"Desenho posicionado {(fit.Street.Length > 0 ? $"pela {fit.Street}" : "pelo ponto informado")}: " +
                      $"girado {fit.Place.Rotation:0.0}° e encaixado nas ruas do mapa ({fit.OnStreets:P0} das linhas sobre as ruas)." +
                      (fit.OnStreets < 0.3 ? " O encaixe ficou fraco: confira no Google Earth e, se estiver errado, informe um ponto mais perto do meio da obra." : string.Empty);
                ok = true;
            }
        }
        catch (Exception e) when (e is HttpRequestException or GeocoderRefusedException or OperationCanceledException)
        {
            Trace.TraceWarning("Falha ao posicionar o desenho: {0}", e.Message);
            message = "Não foi possível procurar o lugar do desenho (sem internet ou o serviço de mapas não respondeu).";
        }
        finally
        {
            SetBusy(false);
            _align.Enabled = _placeNear.Enabled = _drawing is not null;
        }
        ShowPlace();
        _where.Text += Environment.NewLine + message;
        if (userAsked && !ok)
            Dialogs.Warn(this, "Desenho não posicionado", message);
    }

    /// <summary>Where a neighborhood or address is, by OpenStreetMap; null when not found or no internet.</summary>
    private async Task<(double Lat, double Lon)?> LookUpAsync(string place)
    {
        SetBusy(true, "Procurando o lugar no mapa...");
        try
        {
            using var geocoder = new NominatimGeocoder();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await LocalPlacer.PlaceAsync(geocoder, [("q", place)], cancel.Token);
        }
        catch (Exception e) when (e is HttpRequestException or GeocoderRefusedException or OperationCanceledException)
        {
            Trace.TraceWarning("Falha ao procurar o lugar: {0}", e.Message);
            return null;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private HashSet<string> CheckedLayers =>
        [.. _layers.CheckedItems.Cast<ListViewItem>().Select(i => (string)i.Tag!)];

    private void ShowMode()
    {
        _zone.Enabled = _hemisphere.Enabled = _utm.Checked;
    }

    private void OffsetChanged()
    {
        if (_loading || _path is null)
            return;
        Config.TrySave(() => Config.SaveDwgOffset(_path, (double)_east.Value, (double)_north.Value));
        ShowPlace();
    }

    /// <summary>Moves the drawing onto the streets whose names it carries (see <see cref="StreetAligner"/>).</summary>
    /// <param name="userAsked">False for the run on opening: it only reports in the place line, never with a dialog.</param>
    /// <param name="near">A place given by the user, to look for its streets there.</param>
    private async void Align(bool userAsked, (double Lat, double Lon)? near)
    {
        if (_busy || _drawing is null || _path is null)
            return;
        var drawing = _drawing;
        var path = _path;
        var start = OwnSettings;
        var layers = CheckedLayers;
        SetBusy(true, "Procurando as ruas...");
        _align.Enabled = false;
        var progress = new Progress<string>(text => _generate.Text = text);
        string? message = null;
        var ok = false;
        var byPoint = false;
        try
        {
            using var geocoder = new NominatimGeocoder();
            using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var cities = near is { } given ? [given] : await LocalPlacer.CityCentersAsync(drawing, geocoder, cancel.Token);
            if (!ReferenceEquals(drawing, _drawing))
                return;
            var zone = LocalPlacer.GuessZone(drawing, start, layers, cities);
            if (zone != start.Zone)
            {
                _loading = true;
                _zone.SelectedIndex = zone - 17;
                _loading = false;
                SaveOptions(); // the position found is for this zone
                start = start with { Zone = zone };
                _corrected = $"{_corrected} Zona UTM corrigida para {zone}, a da cidade do desenho.".Trim();
            }
            var placed = await StreetAligner.PlaceAsync(drawing, start, layers, geocoder, progress, cancel.Token, cities, near);
            var fit = placed?.Fit;
            if (!ReferenceEquals(drawing, _drawing))
                return;
            if (fit is null && near is not null && !start.Degrees)
            {
                byPoint = true;
            }
            else if (fit is null)
            {
                message = "Não foi possível conferir a posição pelo mapa: as ruas do desenho não foram achadas no OpenStreetMap " +
                          "(ou os servidores do mapa estão ocupados). Escreva abaixo o bairro e a cidade da obra e clique em Posicionar.";
            }
            else
            {
                _place = null;
                Config.TrySave(() => Config.ClearDwgPlace(path));
                SetOffset(path, placed!.Value.Settings.EastMeters, placed.Value.Settings.NorthMeters);
                var moved = Math.Sqrt(fit.EastMeters * fit.EastMeters + fit.NorthMeters * fit.NorthMeters);
                var how = (fit.Streets > 0 ? $"pelos nomes de {fit.Streets} ruas" : "pelas ruas do mapa") +
                          (fit.Snapped ? " e encaixando as linhas do desenho nas ruas do OpenStreetMap" : string.Empty);
                message = moved < 1
                    ? $"Posição conferida {how}: o desenho já estava sobre elas."
                    : $"Posição acertada {how}: o desenho foi movido {moved:N0} m " +
                      $"({fit.EastMeters:+0;-0} m para leste, {fit.NorthMeters:+0;-0} m para norte).";
                ok = true;
            }
        }
        catch (Exception e) when (e is HttpRequestException or GeocoderRefusedException or OperationCanceledException)
        {
            Trace.TraceWarning("Falha ao conferir a posição pelas ruas: {0}", e.Message);
            message = "Não foi possível conferir a posição pelos nomes das ruas (sem internet ou o serviço de mapas não respondeu).";
        }
        finally
        {
            SetBusy(false);
            _align.Enabled = _drawing is not null;
        }
        if (byPoint)
        {
            PlaceLocal(userAsked, near);
            return;
        }
        ShowPlace();
        if (message is not null)
        {
            _where.Text += Environment.NewLine + message;
            if (userAsked && !ok)
                Dialogs.Warn(this, "Posição não conferida", message);
        }
    }

    private void SetOffset(string path, double east, double north)
    {
        _loading = true;
        _east.Value = Math.Clamp((decimal)Math.Round(east, 1), _east.Minimum, _east.Maximum);
        _north.Value = Math.Clamp((decimal)Math.Round(north, 1), _north.Minimum, _north.Maximum);
        _loading = false;
        Config.TrySave(() => Config.SaveDwgOffset(path, (double)_east.Value, (double)_north.Value));
    }

    private void OptionsChanged()
    {
        ShowMode();
        if (_loading)
            return;
        SaveOptions();
        ShowPlace();
    }

    private void SaveOptions() =>
        Config.TrySave(() => Config.SaveDwgOptions(_degrees.Checked, ZoneNumber, _hemisphere.SelectedIndex == 0,
            Math.Max(0, _unit.SelectedIndex), _blocks.Checked));

    public override bool Accepts(string path) => HasExtension(path, ".dwg") || HasExtension(path, ".dxf");

    public override void Browse()
    {
        if (_busy)
            return;
        using var dialog = new OpenFileDialog
        {
            Title = "Selecione o desenho",
            Filter = "Desenhos do AutoCAD (*.dwg;*.dxf)|*.dwg;*.dxf",
            InitialDirectory = _path is null ? "" : Path.GetDirectoryName(_path),
        };
        if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
            Open(dialog.FileName);
    }

    public override async void Open(string path)
    {
        if (_busy)
            return;
        SetBusy(true, "Lendo...");
        CadDrawing drawing;
        try
        {
            drawing = await Task.Run(() => HasExtension(path, ".dxf") ? DxfReader.Read(path) : DwgReader.Read(path));
        }
        catch (AppException e)
        {
            SetBusy(false);
            Dialogs.Warn(this, "Não foi possível ler o desenho", e.Message);
            return;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Trace.TraceError("Falha ao ler o desenho: {0}", e);
            SetBusy(false);
            Dialogs.Error(this, "Ocorreu um erro inesperado ao ler o desenho",
                "Se continuar acontecendo, avise quem mantém o programa.", e.ToString());
            return;
        }
        SetBusy(false);
        if (drawing.Model.Count == 0)
        {
            Dialogs.Warn(this, "Nada para colocar no mapa",
                $"\"{Path.GetFileName(path)}\" não tem linhas, pontos, textos ou símbolos no espaço de desenho (modelo)." +
                (drawing.Skipped > 0 ? $"\n\n{drawing.Skipped} elemento(s) são de tipos que o programa ainda não desenha (hachuras, cotas, 3D)." : string.Empty));
            return;
        }

        _path = path;
        _drawing = drawing;
        _drop.SetFile(Path.GetFileName(path), $"{drawing.Version} · {drawing.Model.Count:N0} elementos");
        _openOutput.Enabled = _showOutput.Enabled = false;
        _saysSad69 = drawing.MentionsSad69();
        _loading = true;
        _datum.SelectedIndex = _saysSad69 ? 1 : 0;
        var (east, north) = Config.LoadDwgOffset(path);
        _east.Value = Math.Clamp((decimal)east, _east.Minimum, _east.Maximum);
        _north.Value = Math.Clamp((decimal)north, _north.Minimum, _north.Maximum);
        _place = Config.LoadDwgPlace(path);
        _corrected = string.Empty;
        Detect(drawing);
        // A drawing with coordinates has north up: a place that turns it was a wrong guess.
        if (!_local && _place is { Place.Rotation: > 10 and < 350 })
        {
            _place = null;
            Config.TrySave(() => Config.ClearDwgPlace(path));
        }
        _nearRow.Visible = true;
        _near.Text = string.Empty;
        _loading = false;
        FillLayers();
        _align.Enabled = true;
        if (_place is not null)
            return;
        // No real coordinates: found by the street written in it, or by a point the user gives.
        if (_local)
            PlaceLocal(userAsked: false, near: null);
        // A drawing already adjusted keeps its adjustment; a new one is put on its streets right away.
        else if (east == 0 && north == 0)
            Align(userAsked: false, near: null);
    }

    private void FillLayers()
    {
        if (_drawing is null)
            return;
        _loading = true;
        _layers.BeginUpdate();
        _layers.Items.Clear();
        foreach (var group in _drawing.Model.GroupBy(e => e.Layer).OrderByDescending(g => g.Count()))
        {
            var hidden = _drawing.Layers.TryGetValue(group.Key, out var info) && info.Hidden;
            _layers.Items.Add(new ListViewItem([group.Key, group.Count().ToString("N0"), hidden ? "desligada ou congelada" : string.Empty])
                { Checked = !hidden, Tag = group.Key, ForeColor = hidden ? Ui.Muted : _layers.ForeColor });
        }
        _layers.EndUpdate();
        _loading = false;
        ShowPlace();
    }

    /// <summary>Says where the drawing lands with the coordinate choices made, so a wrong zone is seen before the file is made.</summary>
    private void ShowPlace()
    {
        _where.ForeColor = Ui.Muted;
        if (_drawing is null)
        {
            _where.Text = string.Empty;
            ShowSummary();
            return;
        }
        var layers = CheckedLayers;
        var settings = Settings;
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        var centers = new Dictionary<string, CadPoint?>(StringComparer.OrdinalIgnoreCase);
        var (onTheMap, outside) = CadMapBuilder.OnTheMap(_drawing, settings, layers);
        _outside = outside;
        foreach (var entity in onTheMap)
        {
            // Block references count where they show on the map, which is not always where they are inserted.
            IReadOnlyList<CadPoint> points = entity.Kind == CadKind.Insert
                ? [CadMapBuilder.MarkerOf(_drawing, settings, entity, centers)]
                : entity.Points;
            foreach (var p in points)
            {
                minX = Math.Min(minX, p.X);
                maxX = Math.Max(maxX, p.X);
                minY = Math.Min(minY, p.Y);
                maxY = Math.Max(maxY, p.Y);
            }
        }
        if (minX > maxX)
        {
            _where.ForeColor = _local ? Ui.Bad : Ui.Muted;
            _where.Text = _local
                ? "Este desenho não tem coordenadas reais: foi desenhado perto do ponto 0,0, sem dizer onde fica no mapa."
                : layers.Count == 0 ? "Nenhuma camada marcada." : "Nada das camadas marcadas tem coordenadas que caibam no mapa.";
            ShowSummary();
            return;
        }

        (double Lat, double Lon) At(double x, double y) => CadMapBuilder.ToLatLon(settings, x, y);
        var (lat, lon) = At((minX + maxX) / 2, (minY + maxY) / 2);
        var (lat1, lon1) = At(minX, minY);
        var (lat2, lon2) = At(maxX, maxY);
        var widthKm = Math.Sqrt(Math.Pow((lat2 - lat1) * 111.32, 2) + Math.Pow((lon2 - lon1) * 111.32 * Math.Cos(lat * Math.PI / 180), 2));
        var valid = double.IsFinite(lat) && double.IsFinite(lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
        if (!valid)
        {
            _where.ForeColor = Ui.Bad;
            _where.Text = "Com essas escolhas o desenho não cabe no mapa (coordenadas fora do mundo). Confira a zona e a unidade.";
        }
        else
        {
            var text = $"No mapa, o desenho fica perto de {lat.ToString("0.0000", CultureInfo.InvariantCulture)}°, " +
                       $"{lon.ToString("0.0000", CultureInfo.InvariantCulture)}° e tem uns {widthKm:N1} km de ponta a ponta.";
            if (widthKm > 300)
            {
                _where.ForeColor = Ui.Bad;
                text += " Isso é grande demais para um projeto de rede: confira a unidade do desenho.";
            }
            if (_saysSad69)
                text += " A moldura do desenho indica o datum antigo (SAD 69 / Chuá)" +
                        (settings.Sad69 ? ", já selecionado." : ": sem selecioná-lo, o mapa fica uns 60 m fora do lugar.");
            _where.Text = _corrected.Length > 0 ? text + Environment.NewLine + _corrected : text;
        }
        ShowSummary();
    }

    private void ShowSummary()
    {
        if (_drawing is null)
        {
            _summary.Text = "Escolha um DWG ou DXF para começar.";
            _generate.Enabled = false;
            return;
        }
        var notes = new List<string>();
        if (_drawing.Skipped > 0)
            notes.Add($"{_drawing.Skipped:N0} elemento(s) de tipos que o programa ainda não desenha (hachuras, cotas, chamadas com seta, sólidos 3D) ficam de fora.");
        if (_outside > 0)
            notes.Add($"{_outside:N0} elemento(s) fora da área do mapa (legenda, carimbo ou notas desenhados longe das coordenadas reais) ficam de fora.");
        if (_drawing.Unreadable > 0)
            notes.Add($"{_drawing.Unreadable:N0} objeto(s) do arquivo não puderam ser lidos.");
        _summary.Text = string.Join("\n", notes);
        _generate.Enabled = !_busy && _layers.CheckedItems.Count > 0;
    }

    private void SetBusy(bool busy, string text = "Gerando...")
    {
        _busy = busy;
        _generate.Text = busy ? text : "Gerar KMZ";
        _generate.Enabled = !busy && _drawing is not null && _layers.CheckedItems.Count > 0;
        _progress.Visible = busy;
        if (FindForm() is { } window)
            window.UseWaitCursor = busy;
    }

    private async void Generate()
    {
        if (_busy || _drawing is null || _path is null)
            return;
        using var dialog = new SaveFileDialog
        {
            Title = "Salvar o mapa",
            InitialDirectory = Path.GetDirectoryName(_path),
            FileName = Path.GetFileNameWithoutExtension(_path) + ".kmz",
            DefaultExt = "kmz",
            Filter = "Google Earth (*.kmz)|*.kmz|KML (*.kml)|*.kml",
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        var output = dialog.FileName;
        var drawing = _drawing;
        var settings = Settings;
        var layers = CheckedLayers;
        var title = Path.GetFileNameWithoutExtension(output);

        SetBusy(true);
        _openOutput.Enabled = _showOutput.Enabled = false;
        try
        {
            var map = await Task.Run(() =>
            {
                var built = CadMapBuilder.Build(drawing, settings, layers);
                if (built.Features.Count == 0)
                    throw new AppException("Nada do desenho coube no mapa com essas escolhas. Confira a zona UTM, o hemisfério e a unidade.");
                CadKmzWriter.Write(output, title, built, MarkerIcon.Create(MarkerShape.Circle, Color.White, 1.0).Png);
                return built;
            });
            _lastOutput = output;
            _openOutput.Enabled = _showOutput.Enabled = true;
            SetBusy(false);
            var lines = map.Features.Count(f => f.Kind == GeoKind.Line);
            var answer = Dialogs.Choose(this, TaskDialogIcon.ShieldSuccessGreenBar, "Mapa gerado",
                $"{lines:N0} linhas, {map.Features.Count - lines:N0} pontos e textos em {map.Features.Select(f => f.Layer).Distinct().Count()} camada(s).\n\n{output}",
                "Abrir", "Mostrar na pasta", "Fechar");
            if (answer == 0)
                OpenOutput();
            else if (answer == 1)
                Ui.ShowInFolder(output);
        }
        catch (AppException e)
        {
            Trace.TraceWarning("Falha ao gerar o mapa do desenho: {0}", e.InnerException ?? e);
            Dialogs.Warn(this, "Não foi possível gerar o mapa", e.Message);
        }
        catch (Exception e)
        {
            Trace.TraceError("Falha ao gerar o mapa do desenho: {0}", e);
            Dialogs.Error(this, "Ocorreu um erro inesperado ao gerar o mapa", "Se continuar acontecendo, avise quem mantém o programa.", e.ToString());
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OpenOutput()
    {
        if (_lastOutput is not null && Ui.Open(_lastOutput) is { } error)
            Dialogs.Warn(this, "Não foi possível abrir o mapa",
                "Nenhum programa está associado a arquivos .kmz. Instale o Google Earth, ou importe o arquivo no " +
                "Google Maps (Meus mapas > Importar).", error);
    }
}
