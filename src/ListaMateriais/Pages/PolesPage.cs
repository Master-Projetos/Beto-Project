using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.RegularExpressions;
using ListaMateriais.Kmz;
using ListaMateriais.Poles;

namespace ListaMateriais.Pages;

/// <summary>
/// "Postes": the electricity poles ANEEL publishes (BDGD, the public base of the distributors), for a whole
/// city or along a cable drawn in a KMZ, on a map with the streets behind. Along a cable, every pole it passes over
/// (with how sure each one is, and the corners of the cable the base lacks a pole for), and next to it three ways of
/// picking a given number of them, each shown on the map with a click.
/// </summary>
internal sealed partial class PolesPage : Page
{
    private const string SearchText = "Buscar postes";

    /// <summary>Poles are brought this far around the cable: the drawing may be some meters off the base.</summary>
    private const double Reach = 250;

    /// <summary>Meters of cable per pole in the projects the picker learned from (from 25 to 45 in each one).</summary>
    private const double SpanGuess = 32;

    /// <summary>Below this certainty a pole is marked to be checked.</summary>
    private const double Doubt = 0.8;

    /// <summary>In 8 of 10 test projects the count of poles found was this close to the designer's (drawn pole to pole, and freehand).</summary>
    private const double CountBand = 0.10, FreehandBand = 0.15;

    private readonly RadioButton _modeCity = new() { Text = "Todos os postes de uma cidade (não precisa de KMZ)", AutoSize = true, Checked = true };
    private readonly RadioButton _modeCable = new() { Text = "Os postes ao longo de um cabo (KMZ do cabo)", AutoSize = true };
    private readonly NumericUpDown _count = new() { Minimum = 1, Maximum = 1_000_000, Value = 500, Width = 100, ThousandsSeparator = true };
    private readonly FlowLayoutPanel _countRow;
    private readonly TextBox _city = new() { PlaceholderText = "Nome da cidade, por exemplo: São José dos Campos - SP" };
    private readonly DropZone _drop = new() { Prompt = "Arraste o KMZ do cabo aqui" };
    private readonly CheckedListBox _lines = new() { CheckOnClick = true, Height = 92, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label _linesCaption = Ui.Caption("Linhas do KMZ que são o cabo");
    private readonly Button _search = Ui.Primary(new Button { Text = SearchText, Font = Ui.BigButtonFont, Height = 44 });
    private readonly ProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25, Height = 4, Visible = false };
    private readonly WrapLabel _status = new() { ForeColor = Ui.Muted };
    private readonly LinkLabel _others = new() { AutoSize = true, Visible = false, LinkColor = Ui.Accent };
    private readonly ChoiceCard[] _cards = [new(), new(), new(), new()];
    private readonly TableLayoutPanel _cardRow = new() { ColumnCount = 4, RowCount = 1, Height = 96, Visible = false };
    private int _cardWidth = -1;
    private readonly PoleMap _map = new() { MinimumSize = new Size(200, 320) };
    private readonly Button _saveKmz = Ui.Primary(new Button { Text = "Salvar KMZ...", AutoSize = true, Enabled = false, Padding = new Padding(10, 3, 10, 3) });
    private readonly Button _saveCsv = Ui.Secondary(new Button { Text = "Salvar planilha (CSV)...", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });
    private readonly Button _openOutput = Ui.Secondary(new Button { Text = "Abrir arquivo", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });
    private readonly Button _showOutput = Ui.Secondary(new Button { Text = "Mostrar na pasta", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });

    private List<City>? _cities;
    private string? _path;
    private List<LineGroup> _groups = [];
    private CancellationTokenSource? _cancel;

    /// <summary>The last search, and what it was for: "cidade:código" or "kmz:arquivo".</summary>
    private FoundPoles? _found;
    private string? _foundFor;
    private City? _foundCity;

    /// <summary>What the cable passes over, and the three choices, for the current lines and number.</summary>
    private Picked? _picked;

    /// <summary>What shows on the map and goes to the file: 0 every pole of the cable, 1 to 3 the options.</summary>
    private int _chosen;
    private int _version;
    private string? _lastOutput;

    private sealed record LineGroup(string Name, List<IReadOnlyList<GeoPoint>> Lines, double Length)
    {
        public override string ToString() =>
            $"{Name}  ({(Lines.Count == 1 ? "1 linha" : $"{Lines.Count:N0} linhas")}, {Kilometers(Length)})";
    }

    private sealed record Picked(PolePicker Picker, List<PoleChoice> Choices, int Count);

    public override string Title => "Pos&tes";
    public override string Glyph => "";

    /// <summary>The button Enter triggers while this page is showing.</summary>
    public Button MainButton => _search;

    public PolesPage()
    {
        for (var i = 0; i < _cards.Length; i++)
        {
            var index = i;
            _cards[i].Dock = DockStyle.Fill;
            _cards[i].Picked += (_, _) => Choose(index);
            _cardRow.Controls.Add(_cards[i]);
        }
        _cardRow.SizeChanged += (_, _) => LayoutCards();
        _countRow = Stack.Flow(new Label { Text = "Quantos postes nas 3 opções:", AutoSize = true, Margin = new Padding(0, 4, 6, 0) }, _count,
            new Label { Text = "Clique numa delas (ou em Todos) para ver no mapa e salvar.", AutoSize = true, ForeColor = Ui.Muted, Margin = new Padding(12, 4, 0, 0) });
        _countRow.Visible = false;
        _city.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
        _city.AutoCompleteSource = AutoCompleteSource.CustomSource;
        _city.Text = Config.LoadPoleCity();

        SetContent(new Stack()
            .Title("Postes", "Os postes de energia da ANEEL (a base pública das distribuidoras), de uma cidade inteira ou ao longo de um cabo.")
            .Caption("O que você quer?")
            .Add(_modeCity)
            .Add(_modeCable, top: 2)
            .Add(_city, top: 12)
            .Add(_drop, top: 12)
            .Add(_linesCaption, top: 8, bottom: 4)
            .Add(_lines)
            .Add(_search, top: 12)
            .Add(_progress, top: 4)
            .Add(_status, top: 6)
            .Add(_others, top: 2)
            .Add(_countRow, top: 8)
            .Add(_cardRow, top: 4)
            .Add(_map, top: 8, fill: true)
            .Add(Stack.Flow(_saveKmz, _saveCsv, _openOutput, _showOutput), top: 8), 980);

        foreach (var mode in new[] { _modeCity, _modeCable })
            mode.CheckedChanged += (_, _) =>
            {
                if (mode.Checked)
                    ModeChanged();
            };
        _count.ValueChanged += (_, _) => Recompute();
        _lines.ItemCheck += (_, _) => BeginInvoke(Recompute);
        _drop.Activated += (_, _) => Browse();
        _search.Click += (_, _) => Search();
        // Enter searches through the window's accept button; another name hides the result of the last one.
        _city.TextChanged += (_, _) => Recompute();
        _others.LinkClicked += (_, _) => SearchOthers();
        _saveKmz.Click += (_, _) => Save(csv: false);
        _saveCsv.Click += (_, _) => Save(csv: true);
        _openOutput.Click += (_, _) => OpenOutput();
        _showOutput.Click += (_, _) =>
        {
            if (_lastOutput is not null)
                Ui.ShowInFolder(_lastOutput);
        };
        VisibleChanged += (_, _) =>
        {
            if (Visible && _cities is null)
                LoadCities();
        };
        ModeChanged();
    }

    private bool CityMode => _modeCity.Checked;

    // ---- Input ---------------------------------------------------------------------------------

    private void ModeChanged()
    {
        _city.Visible = CityMode;
        _drop.Visible = _linesCaption.Visible = _lines.Visible = !CityMode;
        Recompute();
    }

    /// <summary>The list of municipalities, for the suggestions while typing.</summary>
    private async void LoadCities()
    {
        try
        {
            _cities = await Ibge.CitiesAsync(CancellationToken.None);
            var names = new AutoCompleteStringCollection();
            names.AddRange([.. _cities.Select(c => c.ToString())]);
            _city.AutoCompleteCustomSource = names;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or AppException or TaskCanceledException
                                      or System.Text.Json.JsonException)
        {
            // Only the suggestions are missing; the search tries again.
            Trace.TraceWarning("Não foi possível baixar a lista de municípios: {0}", e.Message);
        }
    }

    public override bool Accepts(string path) => HasExtension(path, ".kmz") || HasExtension(path, ".kml");

    public override void Browse()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Escolha o KMZ do cabo",
            Filter = "Google Earth (*.kmz;*.kml)|*.kmz;*.kml",
        };
        if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
            Open(dialog.FileName);
    }

    public override async void Open(string path)
    {
        if (_cancel is not null)
            return;
        MapContent content;
        try
        {
            content = await Task.Run(() => KmlReader.Read(path));
        }
        catch (AppException e)
        {
            Dialogs.Warn(this, "Não foi possível ler o mapa", e.Message);
            return;
        }
        var groups = content.Features.Where(f => f.Kind == FeatureKind.Line && f.Points.Count >= 2)
            .GroupBy(f => f.Folder.Length == 0 ? "(fora de pasta)" : f.Folder)
            .Select(g => new LineGroup(g.Key, [.. g.Select(f => f.Points)], g.Sum(f => MapSimplifier.Length(f.Points))))
            .ToList();
        if (groups.Count == 0)
        {
            Dialogs.Warn(this, "Nenhum cabo no mapa", $"\"{Path.GetFileName(path)}\" não tem nenhuma linha desenhada para seguir.");
            return;
        }

        _path = path;
        _groups = groups;
        _found = null;
        _foundFor = null;
        _lines.Items.Clear();
        // The folders named like a cable start checked; when none is, all of them.
        var cables = groups.Select(g => CableName().IsMatch(g.Name)).ToList();
        var any = cables.Contains(true);
        for (var i = 0; i < groups.Count; i++)
            _lines.Items.Add(groups[i], !any || cables[i]);
        _drop.SetFile(Path.GetFileName(path), $"{groups.Sum(g => g.Lines.Count):N0} linhas, {Kilometers(groups.Sum(g => g.Length))}");
        if (CityMode)
            _modeCable.Checked = true;
        else
            Recompute();
    }

    [GeneratedRegex(@"FIBRA|CABO|\bFO\b|REDE|CORDOALHA|DROP|BACKBONE|ROTA|TRONCO|OPTIC|ÓPTIC", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CableName();

    private List<IReadOnlyList<GeoPoint>> CheckedLines() =>
        [.. _lines.CheckedItems.Cast<LineGroup>().SelectMany(g => g.Lines)];

    private string? Key() => CityMode ? null : _path is null ? null : "kmz:" + _path;

    // ---- Search --------------------------------------------------------------------------------

    private async void Search()
    {
        if (_cancel is not null)
        {
            _cancel.Cancel();
            return;
        }
        City? city = null;
        if (CityMode)
        {
            city = await FindCity();
            if (city is null)
                return;
            Config.TrySave(() => Config.SavePoleCity(city.ToString()));
        }
        else if (_path is null)
        {
            Browse();
            return;
        }

        await Run(async (progress, cancel) =>
        {
            if (city is not null)
            {
                _found = await PoleFinder.InCityAsync(city, progress, cancel);
                _foundFor = "cidade:" + city.Code;
                _foundCity = city;
            }
            else
            {
                var all = _groups.SelectMany(g => g.Lines).ToList();
                _found = await PoleFinder.AroundAsync(all, Reach, progress, cancel);
                _foundFor = "kmz:" + _path;
            }
        });
    }

    /// <summary>The city typed, asking for the state when the name is in more than one.</summary>
    private async Task<City?> FindCity()
    {
        var typed = _city.Text.Trim();
        if (typed.Length == 0)
        {
            Dialogs.Warn(this, "Escreva o nome da cidade", "Por exemplo: São José dos Campos - SP.");
            _city.Focus();
            return null;
        }
        if (_cities is null)
        {
            SetBusy(true, "Baixando a lista de municípios do IBGE...");
            try
            {
                _cities = await Ibge.CitiesAsync(CancellationToken.None);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or AppException or TaskCanceledException
                                          or System.Text.Json.JsonException)
            {
                Dialogs.Warn(this, "Sem conexão com o IBGE", "Não foi possível baixar a lista de municípios. Confira a internet e tente de novo.", e.Message);
                return null;
            }
            finally
            {
                SetBusy(false);
            }
        }
        var found = Ibge.Find(_cities, typed);
        if (found.Count == 1)
            return found[0];
        if (found.Count == 0)
            Dialogs.Warn(this, "Cidade não encontrada", $"Nenhum município do IBGE se chama \"{typed}\". Confira o nome (pode escrever sem acento).");
        else
            Dialogs.Warn(this, "Tem mais de uma cidade com esse nome",
                $"Escreva também o estado, por exemplo: {found[0]}.\n\n{string.Join("\n", found.Select(c => c.ToString()))}");
        _city.Focus();
        return null;
    }

    /// <summary>Brings the poles of the distributors that may serve a corner of the place.</summary>
    private async void SearchOthers()
    {
        if (_found is not { Others.Count: > 0 } found || _cancel is not null)
            return;
        await Run(async (progress, cancel) =>
        {
            foreach (var distributor in found.Others.ToList())
                await found.AddAsync(distributor, progress, cancel);
        });
    }

    private async Task Run(Func<IProgress<PoleProgress>, CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        SetBusy(true, "Procurando...");
        var progress = new Progress<PoleProgress>(p =>
        {
            if (_cancel is null)
                return;
            _status.Text = p.Text;
            _status.ForeColor = Ui.Muted;
            _progress.Style = p.Fraction is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            if (p.Fraction is { } fraction)
                _progress.Value = (int)Math.Round(fraction * 100);
        });
        string? failure = null;
        try
        {
            await work(progress, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            failure = "Busca cancelada.";
        }
        catch (AppException e)
        {
            failure = e.Message;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Trace.TraceWarning("Falha ao buscar os postes: {0}", e);
            failure = "Não foi possível falar com a ANEEL ou o IBGE. Confira a internet e tente de novo." +
                      $"\n(Detalhe: {e.Message})";
        }
        catch (Exception e)
        {
            Trace.TraceError("Falha ao buscar os postes: {0}", e);
            Dialogs.Error(this, "Ocorreu um erro inesperado ao buscar os postes", "Se continuar acontecendo, avise quem mantém o programa.", e.ToString());
            failure = "Ocorreu um erro inesperado.";
        }
        finally
        {
            _cancel = null;
            SetBusy(false);
        }
        Recompute();
        if (failure is not null)
        {
            _status.Text = failure;
            _status.ForeColor = Ui.Bad;
        }
    }

    private void SetBusy(bool busy, string text = "")
    {
        _search.Text = busy ? "Cancelar" : SearchText;
        _progress.Visible = busy;
        _progress.Style = ProgressBarStyle.Marquee;
        if (busy)
        {
            _status.Text = text;
            _status.ForeColor = Ui.Muted;
        }
        foreach (var control in new Control[] { _modeCity, _modeCable, _city, _drop, _lines, _others, _count, _cardRow })
            control.Enabled = !busy;
        if (busy)
            _saveKmz.Enabled = _saveCsv.Enabled = false;
        if (FindForm() is { } window)
            window.UseWaitCursor = busy;
        // The cancel button must not show the wait cursor.
        _search.UseWaitCursor = false;
    }

    // ---- Result --------------------------------------------------------------------------------

    /// <summary>Shows what the last search found for the current choices; along a cable, picks the poles again first.</summary>
    private async void Recompute()
    {
        var version = ++_version;
        if (_cancel is not null)
            return;
        var current = _found is not null && (CityMode
            ? _foundCity is not null && _foundFor == "cidade:" + _foundCity.Code && Ibge.Find([_foundCity], _city.Text).Count == 1
            : _foundFor == Key());
        if (!current)
        {
            _picked = null;
            ShowNothing();
            return;
        }
        if (CityMode)
        {
            _picked = null;
            ShowResult();
            return;
        }

        var lines = CheckedLines();
        if (lines.Count == 0)
        {
            _picked = null;
            ShowNothing("Marque pelo menos uma linha do KMZ que seja o cabo.");
            return;
        }
        var poles = _found!.Poles;
        var count = (int)_count.Value;
        Picked picked;
        try
        {
            // The picker is the slow part; a new number of poles only chooses again.
            var key = new PickKey(lines, poles, poles.Count);
            var last = _picked is not null && key.Same(_pickedFor) ? _picked.Picker : null;
            picked = await Task.Run(() =>
            {
                var picker = last ?? new PolePicker(lines, poles);
                return new Picked(picker, picker.Choose(count), count);
            });
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            Trace.TraceError("Falha ao escolher os postes: {0}", e);
            ShowNothing("Não foi possível seguir o cabo: " + e.Message);
            return;
        }
        // A newer change already asked for another result.
        if (version != _version)
            return;
        // Another cable is seen whole; another number keeps where the user was looking.
        var same = _picked is not null && ReferenceEquals(_picked.Picker, picked.Picker);
        _keepView = same;
        _picked = picked;
        _pickedFor = new PickKey(lines, poles, poles.Count);
        ShowResult();
    }

    private bool _keepView;

    /// <summary>The lines and poles <see cref="_picked"/> was worked out from (more poles are added to the same list).</summary>
    private PickKey? _pickedFor;

    private sealed record PickKey(List<IReadOnlyList<GeoPoint>> Lines, List<Pole> Poles, int Count)
    {
        public bool Same(PickKey? other) =>
            other is not null && ReferenceEquals(Poles, other.Poles) && Count == other.Count && Lines.SequenceEqual(other.Lines, ReferenceEqualityComparer.Instance);
    }

    private void ShowNothing(string? why = null)
    {
        _status.Text = why ?? (CityMode
            ? "Escreva a cidade e clique em Buscar postes. Na primeira vez, os postes da distribuidora são baixados da ANEEL."
            : _path is null
                ? "Escolha o KMZ com o cabo. Na primeira vez, os postes da distribuidora são baixados da ANEEL."
                : "Clique em Buscar postes." + Guess());
        _status.ForeColor = Ui.Muted;
        _others.Visible = false;
        _countRow.Visible = _cardRow.Visible = false;
        _map.Set([], []);
        _pickedFor = null;
        _saveKmz.Enabled = _saveCsv.Enabled = false;
    }

    /// <summary>A first idea of how many poles, from the length of the cable alone, before the search.</summary>
    private string Guess()
    {
        var length = _lines.CheckedItems.Cast<LineGroup>().Sum(g => g.Length);
        return length < SpanGuess ? string.Empty
            : $" Pela extensão das linhas marcadas ({Kilometers(length)}), algo em torno de {Poles((int)Math.Round(length / SpanGuess))} (um a cada ~{SpanGuess:0} m); a busca diz quais são.";
    }

    private void ShowResult()
    {
        var found = _found!;
        var source = $"Fonte: ANEEL, base da {Join(found.From.Select(d => $"{d.Name} de {d.Date:dd/MM/yyyy}"))}.";
        ShowOthers(found);
        _status.ForeColor = Ui.Muted;
        if (_picked is null)
        {
            var city = _foundCity!;
            _status.Text = $"{Poles(found.Poles.Count)} em {city}. {source}";
            _countRow.Visible = _cardRow.Visible = false;
            _map.Set([], [.. found.Poles.Select(p => new PoleMap.Dot(p.Point, PoleMap.DotKind.Sure, Info(new PolePlace(p, 0, 0), rated: false)))]);
            _saveKmz.Enabled = _saveCsv.Enabled = found.Poles.Count > 0;
            return;
        }

        var picker = _picked.Picker;
        var on = picker.Chosen;
        var outside = on.Count(p => !p.InBase);
        var doubtful = on.Count(p => p.Certainty < Doubt);
        var parts = new List<string>
        {
            $"O cabo ({Kilometers(picker.Length)}) passa por {Poles(on.Count)}" +
            (outside > 0 ? $": {on.Count - outside:N0} da ANEEL e {outside:N0} fora da base (cantos do cabo sem poste cadastrado, em vermelho)." : "."),
        };
        if (picker.Followed > 0)
            parts.Add($"{(picker.Followed == 1 ? "1 foi achado" : $"{picker.Followed:N0} foram achados")} seguindo a fileira de postes ao longo de trechos desenhados sem precisão (pontos a centenas de metros um do outro).");
        if (doubtful > 0)
            parts.Add($"{(doubtful == 1 ? "1 é para conferir" : $"{doubtful:N0} são para conferir")} (certeza abaixo de {Doubt:0%}, vazados no mapa).");
        var band = picker.Freehand ? FreehandBand : CountBand;
        if (on.Count >= 10 && picker.Followed == 0)
            parts.Add($"Previsão: de {Math.Floor(on.Count * (1 - band)):N0} a {Math.Ceiling(on.Count * (1 + band)):N0} postes (nos projetos de teste, a contagem certa ficou a até {band:0%} da encontrada em 8 de cada 10).");
        var got = _picked.Choices[0].Poles.Count;
        if (got < _picked.Count)
            parts.Add($"Não há {_picked.Count:N0} postes ao longo do cabo: as 3 opções ficam com {Poles(got)}" +
                      (got > on.Count ? $", {got - on.Count:N0} deles de menor certeza." : "."));
        else if (got > on.Count)
            parts.Add($"Para chegar a {_picked.Count:N0}, as 3 opções levam também {Poles(got - on.Count)} de menor certeza.");
        _status.Text = string.Join(" ", parts.Concat(Notes(picker)).Append(source));

        _cards[0].Set("Todos os postes do cabo", $"{Poles(on.Count)} · {Gaps(on)}\ncerteza média {Mean(on):0%}");
        for (var i = 0; i < _picked.Choices.Count; i++)
        {
            var choice = _picked.Choices[i];
            _cards[i + 1].Set($"{i + 1}. {choice.Name}", $"{Poles(choice.Poles.Count)} · {Gaps(choice.Poles)}\ncerteza média {choice.MeanCertainty:0%}",
                choice.Description);
        }
        _countRow.Visible = _cardRow.Visible = true;
        LayoutCards(force: true);
        ShowChosen();
    }

    /// <summary>
    /// The four cards side by side, or two by two when narrow, as tall as their text needs at the current size of
    /// the text (it grows with the scale of the screen).
    /// </summary>
    private void LayoutCards(bool force = false)
    {
        var width = _cardRow.ClientSize.Width;
        if (width <= 0 || (!force && width == _cardWidth))
            return;
        _cardWidth = width;
        var columns = width >= _cardRow.LogicalToDeviceUnits(4 * 210) ? 4 : 2;
        var rows = _cards.Length / columns;
        var gap = _cardRow.LogicalToDeviceUnits(6);
        _cardRow.SuspendLayout();
        _cardRow.ColumnCount = columns;
        _cardRow.RowCount = rows;
        _cardRow.ColumnStyles.Clear();
        _cardRow.RowStyles.Clear();
        for (var c = 0; c < columns; c++)
            _cardRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
        var cardWidth = width / columns - gap;
        var height = _cards.Max(c => c.Needed(cardWidth));
        for (var r = 0; r < rows; r++)
            _cardRow.RowStyles.Add(new RowStyle(SizeType.Absolute, height + (r < rows - 1 ? gap : 0)));
        for (var i = 0; i < _cards.Length; i++)
        {
            var (column, row) = (i % columns, i / columns);
            _cards[i].Margin = new Padding(column == 0 ? 0 : gap / 2, 0, column == columns - 1 ? 0 : gap / 2, row < rows - 1 ? gap : 0);
            _cardRow.SetCellPosition(_cards[i], new TableLayoutPanelCellPosition(column, row));
        }
        var total = rows * height + (rows - 1) * gap;
        _cardRow.ResumeLayout();
        if (_cardRow.Height != total || _cardRow.MinimumSize.Height != total)
        {
            // Asked while the page lays itself out, a new height would be lost: the page lays out again right after.
            _cardRow.MinimumSize = new Size(0, total);
            _cardRow.Height = total;
            if (IsHandleCreated)
                BeginInvoke(() => _cardRow.Parent?.PerformLayout());
        }
    }

    /// <summary>The poles of the card chosen, on the map, and the card marked.</summary>
    private void ShowChosen()
    {
        if (_picked is null)
            return;
        _chosen = Math.Clamp(_chosen, 0, _cards.Length - 1);
        for (var i = 0; i < _cards.Length; i++)
            _cards[i].Selected = i == _chosen;
        _map.Set(_picked.Picker.Cable, Dots(Chosen()), _keepView);
        _keepView = true;
        _saveKmz.Enabled = _saveCsv.Enabled = Chosen().Count > 0;
    }

    /// <summary>What the user should know about how the cable was read: moved onto the base, drawn freehand, not over poles.</summary>
    private static List<string> Notes(PolePicker picker)
    {
        var notes = new List<string>();
        if (picker.Shift >= 1)
            notes.Add($"O KMZ estava {picker.Shift:0} m deslocado dos postes da ANEEL; foi alinhado antes de escolher.");
        if (picker.Tied < 0.15 && picker.Chosen.Count + picker.Extra.Count > 0 && picker.Followed == 0)
            notes.Add("Atenção: quase nenhum canto do cabo cai sobre um poste da ANEEL. O cabo pode ser subterrâneo, estar longe dos postes ou a base pode não cobrir o lugar: confira o resultado.");
        else if (picker.Freehand)
            notes.Add("O cabo parece desenhado à mão livre, não de poste em poste: os postes são os da ANEEL ao longo da linha, com menos certeza.");
        return notes;
    }

    private static double Mean(IReadOnlyList<PolePlace> poles) => poles.Count == 0 ? 0 : poles.Average(p => p.Certainty);

    private static PoleMap.Dot[] Dots(IEnumerable<PolePlace> poles) =>
        [.. poles.Select(p => new PoleMap.Dot(p.Pole.Point,
            !p.InBase ? PoleMap.DotKind.Outside : p.Certainty < Doubt ? PoleMap.DotKind.Doubt : PoleMap.DotKind.Sure, Info(p, rated: true)))];

    /// <summary>What the tip says about a pole on the map.</summary>
    private static string Info(PolePlace place, bool rated)
    {
        var lines = new List<string> { place.InBase ? $"Poste {place.Pole.Code}" : "Poste fora da base da ANEEL (canto do cabo sem poste cadastrado)" };
        if (rated)
        {
            lines.Add($"Certeza: {place.Certainty:0%}{(place.Certainty < Doubt ? " (conferir)" : "")}");
            lines.Add("Função: " + PoleKmzWriter.RoleName(place.Role) + (place.Role == PoleRole.Angulo ? $" ({place.Angle:0}°)" : ""));
            if (place.Followed)
                lines.Add("Achado seguindo a fileira de postes ao longo do traçado");
            lines.Add($"A {place.Distance:0.#} m do cabo, a {Kilometers(place.Station)} do começo");
        }
        if (place.InBase && place.Pole.Height.Length > 0)
            lines.Add($"Altura (código ANEEL): {place.Pole.Height}");
        return string.Join("\n", lines);
    }

    private void ShowOthers(FoundPoles found)
    {
        if (found.Others.Count == 0)
        {
            _others.Visible = false;
            return;
        }
        const string Action = "Buscar lá também";
        var text = $"Uma parte pode ser atendida também pela {Join(found.Others.Select(d => d.Name))} (base de {found.Others.Sum(d => d.Size) / 1e6:N0} MB na ANEEL). {Action}";
        _others.Text = text;
        _others.LinkArea = new LinkArea(text.Length - Action.Length, Action.Length);
        _others.Visible = true;
    }

    private static string Gaps(IReadOnlyList<PolePlace> poles) =>
        poles.Count < 2 ? "sem vão" : $"maior vão {Kilometers(new PoleChoice(string.Empty, string.Empty, poles).LongestGap)}";

    private void Choose(int index)
    {
        _chosen = index;
        ShowChosen();
    }

    /// <summary>The poles that go to the file.</summary>
    private List<PolePlace> Chosen() =>
        _found is null ? []
        : _picked is null ? (CityMode ? [.. _found.Poles.Select(p => new PolePlace(p, 0, 0))] : [])
        : _chosen == 0 ? [.. _picked.Picker.Chosen]
        : [.. _picked.Choices[_chosen - 1].Poles];

    // ---- Output --------------------------------------------------------------------------------

    private async void Save(bool csv)
    {
        var poles = Chosen();
        if (poles.Count == 0 || _cancel is not null)
            return;
        var name = _picked is null ? $"Postes - {_foundCity}"
            : _chosen == 0 ? $"{Path.GetFileNameWithoutExtension(_path)} - postes"
            : $"{Path.GetFileNameWithoutExtension(_path)} - {poles.Count} postes ({_picked.Choices[_chosen - 1].Name.ToLowerInvariant()})";
        using var dialog = new SaveFileDialog
        {
            Title = csv ? "Salvar planilha dos postes" : "Salvar KMZ dos postes",
            InitialDirectory = _path is null || _picked is null ? null : Path.GetDirectoryName(_path),
            FileName = Clean(name) + (csv ? ".csv" : ".kmz"),
            DefaultExt = csv ? "csv" : "kmz",
            Filter = csv ? "Planilha (*.csv)|*.csv" : "Google Earth (*.kmz)|*.kmz",
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        var output = dialog.FileName;
        if (_path is not null && string.Equals(Path.GetFullPath(output), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            Dialogs.Warn(this, "Escolha outro nome", "O arquivo dos postes não pode substituir o KMZ do cabo: salve com outro nome.");
            return;
        }
        var cable = _picked?.Picker.Cable;
        var title = Path.GetFileNameWithoutExtension(output);
        _saveKmz.Enabled = _saveCsv.Enabled = false;
        try
        {
            await Task.Run(() =>
            {
                if (csv)
                    PoleKmzWriter.WriteCsv(output, poles, rated: cable is not null);
                else
                    PoleKmzWriter.Write(output, title, poles, cable);
            });
            _lastOutput = output;
            _openOutput.Enabled = _showOutput.Enabled = true;
            var answer = Dialogs.Choose(this, TaskDialogIcon.ShieldSuccessGreenBar, csv ? "Planilha salva" : "KMZ salvo",
                $"{Poles(poles.Count)}{Outside(poles)}.\n\n{output}", "Abrir", "Mostrar na pasta", "Fechar");
            if (answer == 0)
                OpenOutput();
            else if (answer == 1)
                Ui.ShowInFolder(output);
        }
        catch (AppException e)
        {
            Dialogs.Warn(this, "Não foi possível salvar", e.Message);
        }
        finally
        {
            _saveKmz.Enabled = _saveCsv.Enabled = Chosen().Count > 0;
        }
    }

    private void OpenOutput()
    {
        if (_lastOutput is not null && Ui.Open(_lastOutput) is { } error)
            Dialogs.Warn(this, "Não foi possível abrir o arquivo", "Nenhum programa está associado a esse tipo de arquivo.", error);
    }

    private static string Clean(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();

    private static string Outside(List<PolePlace> poles) =>
        poles.Count(p => !p.InBase) is var outside and > 0 ? $", {outside:N0} deles fora da base da ANEEL (pasta própria, em vermelho)" : string.Empty;

    private static string Poles(int count) => count == 1 ? "1 poste" : $"{count:N0} postes";

    private static string Kilometers(double meters) => meters < 1000 ? $"{meters:N0} m" : $"{meters / 1000:N1} km";

    private static string Join(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list[..^1]) + " e " + list[^1];
    }

    /// <summary>
    /// One of the four ways to see the poles along the cable (every pole, or one of the three options): a title and
    /// its numbers, clicked to show it on the map and to save it.
    /// </summary>
    private sealed class ChoiceCard : Control
    {
        private string? _heading;
        private string? _detail;
        private bool _selected;
        private bool _hover;
        private readonly ToolTip _tip = new();

        public event EventHandler? Picked;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                AccessibleDescription = value ? "Escolhida" : null;
                Invalidate();
            }
        }

        public ChoiceCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
            BackColor = Color.White;
            MinimumSize = new Size(100, 60);
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.RadioButton;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _tip.Dispose();
            base.Dispose(disposing);
        }

        private const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;

        /// <summary>The height the card needs to show all its text at <paramref name="width"/> pixels wide.</summary>
        public int Needed(int width)
        {
            var pad = LogicalToDeviceUnits(10);
            var inner = new Size(Math.Max(20, width - 2 * pad), 0);
            var heading = TextRenderer.MeasureText(_heading ?? "X", Ui.BoldFont, inner, Wrap).Height;
            var detail = _detail is null ? 0 : TextRenderer.MeasureText(_detail, Ui.BodyFont, inner, Wrap).Height;
            return 2 * pad + heading + 2 + detail + LogicalToDeviceUnits(2);
        }

        public void Set(string heading, string detail, string? tip = null)
        {
            (_heading, _detail) = (heading, detail);
            AccessibleName = heading;
            _tip.SetToolTip(this, tip);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Focus();
            Picked?.Invoke(this, e);
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Space || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Space or Keys.Enter)
            {
                e.Handled = true;
                Picked?.Invoke(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Color.White);
            using (var path = Ui.Rounded(new RectangleF(1, 1, Width - 3, Height - 3), 8))
            {
                using (var fill = new SolidBrush(_selected ? Ui.AccentSoft : Color.FromArgb(0xFA, 0xFB, 0xFC)))
                    g.FillPath(fill, path);
                var active = _selected || _hover || Focused;
                using var pen = new Pen(active ? Ui.Accent : Ui.Border, _selected ? 2.5f : 1.2f);
                g.DrawPath(pen, path);
            }
            if (_heading is null)
                return;
            var pad = LogicalToDeviceUnits(10);
            var width = Width - 2 * pad;
            var flags = Wrap | TextFormatFlags.EndEllipsis;
            var headingHeight = TextRenderer.MeasureText(g, _heading, Ui.BoldFont, new Size(width, 0), Wrap).Height;
            TextRenderer.DrawText(g, _heading, Ui.BoldFont, new Rectangle(pad, pad, width, headingHeight), _selected ? Ui.AccentDark : Color.Black, flags);
            if (_detail is not null)
                TextRenderer.DrawText(g, _detail, Ui.BodyFont, new Rectangle(pad, pad + headingHeight + 2, width, Height - 2 * pad - headingHeight), Ui.Muted, flags);
        }
    }
}
