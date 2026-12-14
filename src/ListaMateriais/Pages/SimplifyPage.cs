using System.Diagnostics;
using ListaMateriais.Kmz;

namespace ListaMateriais.Pages;

/// <summary>
/// "KMZ de Beta": turns a busy technical KMZ (thousands of points, lines in short pieces, dozens of
/// colors, tables of data) into a map anyone can read. One list says it all: what shows, in which color,
/// and what the legend calls it. A folder of cables opens into its cables, each with its own choices.
/// </summary>
internal sealed class SimplifyPage : Page
{
    private const string GenerateText = "Gerar KMZ de Beta";
    private const int OpenColumn = 0, ShowColumn = 1, ColorColumn = 2, NameColumn = 3, CountColumn = 4, OriginColumn = 5;
    private static readonly int[] Widths = [2, 3, 4, 6, 10, 14];

    private readonly DropZone _drop = new() { Prompt = "Arraste o KMZ aqui" };
    private readonly ComboBox _scope = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly Button _paintScope = Ui.Secondary(new Button { Text = "Escolher cor...", AutoSize = true, Enabled = false });
    private readonly ItemGrid _grid = new();
    private readonly Button _checkAll = Ui.Secondary(new Button { Text = "Marcar tudo", AutoSize = true });
    private readonly Button _checkNone = Ui.Secondary(new Button { Text = "Desmarcar tudo", AutoSize = true });
    private readonly ComboBox _width = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly ComboBox _level = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly CheckBox _legend = new() { Text = "Desenhar a legenda no canto do mapa", AutoSize = true, Checked = true };
    private readonly TextBox _legendTitle = new() { Text = "Legenda", PlaceholderText = "Título da legenda" };
    private readonly TextBox _legendText = new()
    {
        PlaceholderText = "Texto livre embaixo da legenda (opcional)", Multiline = true, AcceptsReturn = true, Height = 48, ScrollBars = ScrollBars.Vertical,
    };
    private readonly WrapLabel _summary = new() { ForeColor = Ui.Muted };
    private readonly Button _generate = Ui.Primary(new Button { Text = GenerateText, Font = Ui.BigButtonFont, Height = 44, Enabled = false });
    private readonly ProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25, Height = 4, Visible = false };
    private readonly Button _openOutput = Ui.Secondary(new Button { Text = "Abrir arquivo", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });
    private readonly Button _showOutput = Ui.Secondary(new Button { Text = "Mostrar na pasta", AutoSize = true, Enabled = false, Padding = new Padding(8, 2, 8, 2) });

    private string? _path;
    private string? _lastOutput;
    private MapContent? _content;
    private SimpleMap? _map;
    private List<Item> _items = [];

    /// <summary>The thickness each entry of <see cref="_scope"/> paints; null for every cable.</summary>
    private double?[] _scopes = [];
    private bool _recomputePending;
    private bool _busy;

    /// <summary>A row of the list: a group of the map or, inside it, one of its cables.</summary>
    private sealed class Item
    {
        public required MapGroup Group { get; init; }
        public Item? Parent { get; init; }

        /// <summary>The cable, for a row inside a group.</summary>
        public int Feature { get; init; } = -1;
        public required string Name { get; set; }
        public required Color Color { get; set; }
        public required bool Show { get; set; }

        /// <summary>Made the first time the group is opened; until then its cables are all like the group.</summary>
        public List<Item> Cables { get; set; } = [];
        public bool Open { get; set; }
        public bool CanOpen => Parent is null && Group.Kind == FeatureKind.Line && Group.Features.Count > 1;
        public bool ManyColors => Cables.Select(c => c.Color).Distinct().Skip(1).Any();
    }

    /// <summary>The list itself, drawn without flicker.</summary>
    private sealed class ItemGrid : DataGridView
    {
        public ItemGrid()
        {
            DoubleBuffered = true;
            AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToResizeRows = AllowUserToOrderColumns = false;
            RowHeadersVisible = false;
            SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            BackgroundColor = Color.White;
            BorderStyle = BorderStyle.FixedSingle;
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            GridColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
            EnableHeadersVisualStyles = false;
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            ColumnHeadersDefaultCellStyle.BackColor = ColumnHeadersDefaultCellStyle.SelectionBackColor = Ui.Pane;
            DefaultCellStyle.SelectionBackColor = Color.FromArgb(0xDC, 0xEB, 0xF3);
            DefaultCellStyle.SelectionForeColor = Color.Black;
            MinimumSize = new Size(0, 200);
        }
    }

    public override string Title => "KMZ de &Beta";
    public override string Glyph => "";

    /// <summary>The button Enter triggers while this page is showing.</summary>
    public Button MainButton => _generate;

    public SimplifyPage()
    {
        _width.Items.AddRange(["Mode (pequeno)", "Molinho (um pouco maior)", "Mediano (normal)", "Grosso", "Bem grosso", "Grossíssimo"]);
        var width = Array.IndexOf(Widths, Config.LoadSimplifyWidth());
        _width.SelectedIndex = width >= 0 ? width : Array.IndexOf(Widths, 4);
        _level.Items.AddRange(["Pouco (só junta e limpa)", "Médio", "Bastante (bem resumido)"]);
        _level.SelectedIndex = 1;
        BuildColumns();

        SetContent(new Stack()
            .Title("KMZ de Beta", "Marque o que aparece, clique na cor para trocar e escreva o nome que quiser na legenda.")
            .Add(_drop, bottom: 14)
            .Add(_grid, fill: true)
            .Add(Stack.Flow(_checkAll, _checkNone,
                new Label { Text = "Pintar de uma vez:", AutoSize = true, Margin = new Padding(18, 8, 6, 0) }, _scope, _paintScope), top: 6)
            .Add(Stack.Flow(
                new Label { Text = "Espessura:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) }, _width,
                new Label { Text = "Simplificar:", AutoSize = true, Margin = new Padding(18, 6, 6, 0) }, _level), top: 8)
            .Add(_legend, top: 8)
            .Add(_legendTitle, top: 4)
            .Add(_legendText, top: 4)
            .Add(_summary, top: 8)
            .Add(_generate, top: 10)
            .Add(_progress, top: 4)
            .Add(Stack.Flow(_openOutput, _showOutput), top: 8), 760);

        _drop.Activated += (_, _) => Browse();
        _grid.CellClick += (_, e) => ClickCell(e.RowIndex, e.ColumnIndex);
        _grid.CellMouseClick += (_, e) =>
        {
            // The right button keeps the selection: it paints every selected row at once.
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                if (!_grid.Rows[e.RowIndex].Selected)
                    _grid.CurrentCell = _grid[ColorColumn, e.RowIndex];
                PickColor(SelectedItems(), Cursor.Position);
            }
        };
        _grid.CellPainting += PaintCell;
        _grid.CellEndEdit += (_, e) => Rename(e.RowIndex);
        _grid.KeyDown += GridKey;
        _grid.HandleCreated += (_, _) => ScaleGrid();
        _grid.DpiChangedAfterParent += (_, _) => ScaleGrid();
        _checkAll.Click += (_, _) => CheckAll(true);
        _checkNone.Click += (_, _) => CheckAll(false);
        _paintScope.Click += (_, _) => PaintScope();
        _width.SelectedIndexChanged += (_, _) =>
        {
            Config.TrySave(() => Config.SaveSimplifyWidth(Widths[_width.SelectedIndex]));
            Recompute();
        };
        _level.SelectedIndexChanged += (_, _) => Recompute();
        _legend.CheckedChanged += (_, _) => _legendTitle.Enabled = _legendText.Enabled = _legend.Checked;
        _generate.Click += (_, _) => Generate();
        _openOutput.Click += (_, _) => OpenOutput();
        _showOutput.Click += (_, _) =>
        {
            if (_lastOutput is not null)
                Ui.ShowInFolder(_lastOutput);
        };
        ShowSummary();
    }

    // ---- The list ------------------------------------------------------------------------------

    private void BuildColumns()
    {
        _grid.Columns.AddRange(
            new DataGridViewTextBoxColumn { ReadOnly = true, Resizable = DataGridViewTriState.False },
            new DataGridViewCheckBoxColumn { ReadOnly = true, Resizable = DataGridViewTriState.False },
            new DataGridViewTextBoxColumn { HeaderText = "Cor", ReadOnly = true },
            new DataGridViewTextBoxColumn { HeaderText = "Nome na legenda", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 55 },
            new DataGridViewTextBoxColumn { HeaderText = "Quantos", ReadOnly = true },
            new DataGridViewTextBoxColumn { HeaderText = "No mapa original", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 45 });
        _grid.Columns[CountColumn].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _grid.Columns[CountColumn].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
        foreach (DataGridViewColumn column in _grid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        _grid.Columns[OriginColumn].DefaultCellStyle.ForeColor = Ui.Muted;
    }

    /// <summary>The grid does not follow the scale of the screen by itself.</summary>
    private void ScaleGrid()
    {
        _grid.ColumnHeadersHeight = LogicalToDeviceUnits(30);
        _grid.RowTemplate.Height = LogicalToDeviceUnits(30);
        foreach (DataGridViewRow row in _grid.Rows)
            row.Height = _grid.RowTemplate.Height;
        _grid.Columns[OpenColumn].Width = LogicalToDeviceUnits(28);
        _grid.Columns[ShowColumn].Width = LogicalToDeviceUnits(32);
        _grid.Columns[ColorColumn].Width = LogicalToDeviceUnits(140);
        _grid.Columns[CountColumn].Width = LogicalToDeviceUnits(80);
    }

    private static Item? ItemOf(DataGridViewRow row) => row.Tag as Item;

    private List<Item> SelectedItems() => [.. _grid.SelectedRows.Cast<DataGridViewRow>().Select(ItemOf).OfType<Item>()];

    private DataGridViewRow RowFor(Item item)
    {
        var row = (DataGridViewRow)_grid.RowTemplate.Clone();
        var feature = item.Parent is null ? null : _content!.Features[item.Feature];
        var origin = feature is null ? Origin(item.Group) : feature.Name.Length == 0 ? "(sem nome)" : feature.Name;
        var count = feature is null ? item.Group.Features.Count.ToString("N0") : $"{MapSimplifier.Length(feature.Points):N0} m";
        row.CreateCells(_grid, string.Empty, item.Show, string.Empty, item.Name, count, origin);
        row.Tag = item;
        return row;
    }

    private static string Origin(MapGroup group)
    {
        var kind = group.Kind switch { FeatureKind.Point => "pontos", FeatureKind.Line => $"espessura {group.Width:0.##}", _ => "áreas" };
        return $"{(group.Folder.Length == 0 ? "(sem pasta)" : group.Folder)} · {kind}";
    }

    private void FillGrid()
    {
        _grid.Rows.Clear();
        _grid.Rows.AddRange([.. _items.Select(RowFor)]);
    }

    private void ClickCell(int row, int column)
    {
        // With Ctrl or Shift the click is only choosing rows.
        if (row < 0 || (ModifierKeys & (Keys.Control | Keys.Shift)) != 0 || ItemOf(_grid.Rows[row]) is not { } item)
            return;
        switch (column)
        {
            case OpenColumn when item.CanOpen:
                Toggle(row, item);
                break;
            case ShowColumn:
                SetShown([item], !item.Show);
                break;
            case ColorColumn:
                var cell = _grid.GetCellDisplayRectangle(column, row, cutOverflow: false);
                PickColor([item], _grid.PointToScreen(new Point(cell.Left, cell.Bottom)));
                break;
            case NameColumn:
                _grid.BeginEdit(selectAll: true);
                break;
        }
    }

    private void GridKey(object? sender, KeyEventArgs e)
    {
        if (_grid.CurrentCell is not { } cell || ItemOf(_grid.Rows[cell.RowIndex]) is not { } item)
            return;
        if (e.KeyData == Keys.Space)
            SetShown(SelectedItems(), !item.Show);
        else if (e.KeyData is Keys.F4 or (Keys.Alt | Keys.Down))
            PickColor(SelectedItems(), _grid.PointToScreen(_grid.GetCellDisplayRectangle(ColorColumn, cell.RowIndex, cutOverflow: false).Location));
        else if (e.KeyData == Keys.F2)
        {
            _grid.CurrentCell = _grid[NameColumn, cell.RowIndex];
            _grid.BeginEdit(selectAll: true);
        }
        else if ((e.KeyData == Keys.Right && item is { CanOpen: true, Open: false }) || (e.KeyData == Keys.Left && item.Open))
            Toggle(cell.RowIndex, item);
        else
            return;
        e.Handled = e.SuppressKeyPress = true;
    }

    /// <summary>Shows or hides the cables of a group under it.</summary>
    private void Toggle(int row, Item item)
    {
        if (item.Open)
        {
            item.Open = false;
            // Filled again: taking thousands of rows out one by one is slow.
            var top = _grid.FirstDisplayedScrollingRowIndex;
            Refill();
            _grid.CurrentCell = _grid[NameColumn, row];
            _grid.FirstDisplayedScrollingRowIndex = Math.Min(top, row);
            return;
        }
        if (item.Cables.Count == 0)
        {
            item.Cables = [.. item.Group.Features.Select(feature => new Item
            {
                Group = item.Group, Parent = item, Feature = feature, Name = item.Name, Color = item.Color, Show = item.Show,
            })];
        }
        item.Open = true;
        _grid.Rows.InsertRange(row + 1, [.. item.Cables.Select(RowFor)]);
        _grid.InvalidateRow(row);
    }

    private void Refill()
    {
        _grid.Rows.Clear();
        _grid.Rows.AddRange([.. _items.SelectMany(item => item.Open ? item.Cables.Prepend(item) : [item]).Select(RowFor)]);
    }

    private void SetShown(IReadOnlyList<Item> items, bool show)
    {
        foreach (var item in items)
        {
            item.Show = show;
            foreach (var cable in item.Cables)
                cable.Show = show;
            if (item.Parent is { } parent)
                parent.Show = parent.Cables.Any(c => c.Show);
        }
        Changed();
    }

    private void SetColor(IReadOnlyList<Item> items, Color color)
    {
        foreach (var item in items)
        {
            item.Color = color;
            foreach (var cable in item.Cables)
                cable.Color = color;
            // With every cable in one color, that is the color of the group.
            if (item.Parent is { ManyColors: false } parent)
                parent.Color = color;
        }
        Changed();
    }

    private void Rename(int row)
    {
        if (row < 0 || ItemOf(_grid.Rows[row]) is not { } item)
            return;
        var name = (_grid[NameColumn, row].Value as string ?? string.Empty).Trim();
        if (name == item.Name)
            return;
        // The cables that still had the name of the group follow it; the ones given a name keep theirs.
        foreach (var cable in item.Cables.Where(c => c.Name == item.Name))
            cable.Name = name;
        item.Name = name;
        Changed();
    }

    private void CheckAll(bool show) => SetShown(_items, show);

    /// <summary>Brings the rows up to date and makes the map again, once the event in course is over.</summary>
    private void Changed()
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (ItemOf(row) is not { } item)
                continue;
            if (!Equals(row.Cells[ShowColumn].Value, item.Show))
                row.Cells[ShowColumn].Value = item.Show;
            if (!row.Cells[NameColumn].IsInEditMode && !Equals(row.Cells[NameColumn].Value, item.Name))
                row.Cells[NameColumn].Value = item.Name;
        }
        _grid.Invalidate();
        if (_recomputePending || !IsHandleCreated)
            return;
        _recomputePending = true;
        BeginInvoke(() =>
        {
            _recomputePending = false;
            Recompute();
        });
    }

    private void PaintCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.Graphics is not { } g || ItemOf(_grid.Rows[e.RowIndex]) is not { } item)
            return;
        if (e.ColumnIndex == OpenColumn)
        {
            e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
            if (item.CanOpen)
                TextRenderer.DrawText(g, item.Open ? "▾" : "▸", Ui.ListFont, e.CellBounds, Ui.Accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            e.Handled = true;
            return;
        }
        if (e.ColumnIndex != ColorColumn)
            return;

        // Drawn as a box to choose from: the color, its name and the arrow.
        e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
        var gap = LogicalToDeviceUnits(4);
        var box = Rectangle.Inflate(e.CellBounds, -gap, -gap);
        g.FillRectangle(Brushes.White, box);
        using (var edge = new Pen(Ui.Border))
            g.DrawRectangle(edge, box);
        var side = box.Height - gap * 2;
        var swatch = new Rectangle(box.Left + gap, box.Top + gap, side, side);
        var many = item.ManyColors;
        if (!many)
        {
            using var fill = new SolidBrush(item.Show ? item.Color : Color.FromArgb(0x50, item.Color));
            g.FillRectangle(fill, swatch);
            g.DrawRectangle(Pens.Gray, swatch);
        }
        var arrow = new Rectangle(box.Right - LogicalToDeviceUnits(18), box.Top, LogicalToDeviceUnits(18), box.Height);
        TextRenderer.DrawText(g, "▾", Font, arrow, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        var left = many ? box.Left + gap : swatch.Right + gap;
        TextRenderer.DrawText(g, many ? "Várias" : Capital(MapColors.ChoiceName(item.Color)), Font,
            Rectangle.FromLTRB(left, box.Top, arrow.Left, box.Bottom), item.Show ? Color.Black : Ui.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        e.Handled = true;
    }

    // ---- Colors --------------------------------------------------------------------------------

    private static string Capital(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private void PickColor(IReadOnlyList<Item> items, Point where)
    {
        if (items.Count > 0)
            PickColor(where, items[0].Color, color => SetColor(items, color));
    }

    /// <summary>Opens the list of colors; the last entry lets the user make any other.</summary>
    private void PickColor(Point where, Color current, Action<Color> picked)
    {
        var side = LogicalToDeviceUnits(16);
        var menu = new ContextMenuStrip { ImageScalingSize = new Size(side, side), Font = Font };
        foreach (var (name, color) in MapColors.Choices)
        {
            var image = new Bitmap(side, side);
            using (var g = Graphics.FromImage(image))
            using (var fill = new SolidBrush(color))
            {
                g.FillRectangle(fill, 0, 0, side - 1, side - 1);
                g.DrawRectangle(Pens.Gray, 0, 0, side - 1, side - 1);
            }
            menu.Items.Add(Capital(name), image, (_, _) => picked(color));
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Outra cor...", null, (_, _) =>
        {
            using var dialog = new ColorDialog { FullOpen = true, Color = current };
            if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
                picked(Color.FromArgb(dialog.Color.R, dialog.Color.G, dialog.Color.B));
        });
        // The click on an entry comes after the menu closes: it goes away only then.
        menu.Closed += (_, _) => BeginInvoke(() =>
        {
            foreach (ToolStripItem entry in menu.Items)
                entry.Image?.Dispose();
            menu.Dispose();
        });
        menu.Show(where);
    }

    private void PaintScope()
    {
        if (_scope.SelectedIndex < 0)
            return;
        var width = _scopes[_scope.SelectedIndex];
        var items = _items.Where(i => i.Group.Kind == FeatureKind.Line && (width is null || i.Group.Width == width)).ToList();
        if (items.Count == 0)
            return;
        PickColor(_paintScope.PointToScreen(new Point(0, _paintScope.Height)), items[0].Color, color =>
        {
            SetColor(items, color);
            // The color of a thickness is remembered for the next maps, when it is one of the list.
            if (width is { } w && MapColors.Choices.FirstOrDefault(c => c.Color == color).Name is { } name)
            {
                var saved = Config.LoadWidthColors();
                saved[w] = name;
                Config.TrySave(() => Config.SaveWidthColors(saved));
            }
        });
    }

    // ---- The map -------------------------------------------------------------------------------

    public override bool Accepts(string path) => HasExtension(path, ".kmz") || HasExtension(path, ".kml");

    public override void Browse()
    {
        if (_busy)
            return;
        using var dialog = new OpenFileDialog
        {
            Title = "Selecione o mapa",
            Filter = "Mapas do Google Earth (*.kmz;*.kml)|*.kmz;*.kml",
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
        MapContent content;
        try
        {
            content = await Task.Run(() => KmlReader.Read(path));
        }
        catch (AppException e)
        {
            SetBusy(false);
            Dialogs.Warn(this, "Não foi possível ler o mapa", e.Message);
            return;
        }
        SetBusy(false);
        if (content.Features.Count == 0)
        {
            Dialogs.Warn(this, "Nenhum ponto, linha ou área no mapa",
                $"\"{Path.GetFileName(path)}\" não tem nada desenhado que dê para aproveitar." +
                (content.Skipped > 0 ? $"\n\n{content.Skipped} item(ns) são imagens, fotos ou links para outros arquivos." : string.Empty));
            return;
        }

        _path = path;
        _content = content;
        _items = Items(MapGroup.Of(content));
        var widths = _items.Where(i => i.Group.Kind == FeatureKind.Line).Select(i => i.Group.Width).Distinct().Order().ToList();
        _scopes = [null, .. widths.Select(w => (double?)w)];
        _scope.Items.Clear();
        _scope.Items.AddRange([.. _scopes.Select(w => w is null ? "Todos os cabos" : $"Cabos de espessura {w:0.##}")]);
        _scope.SelectedIndex = 0;
        _paintScope.Enabled = widths.Count > 0;
        _drop.SetFile(Path.GetFileName(path), Describe(content));
        _openOutput.Enabled = _showOutput.Enabled = false;
        FillGrid();
        Recompute();
    }

    /// <summary>How the list starts: the cables shown, colored by thickness; points and areas there to be checked.</summary>
    private static List<Item> Items(IReadOnlyList<MapGroup> groups)
    {
        var widths = groups.Where(g => g.Kind == FeatureKind.Line).Select(g => g.Width).Distinct().Order().ToList();
        var names = MapColors.ForWidths(widths, Config.LoadWidthColors());
        var byWidth = widths.Select((w, i) => (w, MapColors.Choices.First(c => c.Name == names[i]).Color)).ToDictionary(x => x.w, x => x.Color);
        var others = groups.Where(g => g.Kind != FeatureKind.Line).ToList();
        var colors = MapColors.Assign([.. others.Select(g => g.ColorName)], byWidth.Values);
        // A map with only points would start with nothing to make.
        var noCables = widths.Count == 0;
        return [.. groups.Select(g => new Item
        {
            Group = g, Name = g.SuggestedName,
            Color = g.Kind == FeatureKind.Line ? byWidth[g.Width] : colors[others.IndexOf(g)],
            Show = g.Kind == FeatureKind.Line || noCables,
        })];
    }

    private static string Describe(MapContent content)
    {
        var points = content.Features.Count(f => f.Kind == FeatureKind.Point);
        var lines = content.Features.Count(f => f.Kind == FeatureKind.Line);
        var areas = content.Features.Count(f => f.Kind == FeatureKind.Area);
        return Count(points, lines, areas);
    }

    private static string Count(int points, int lines, int areas)
    {
        var parts = new List<string>();
        if (points > 0 || lines == 0)
            parts.Add(points == 1 ? "1 ponto" : $"{points:N0} pontos");
        parts.Add(lines == 1 ? "1 linha" : $"{lines:N0} linhas");
        if (areas > 0)
            parts.Add(areas == 1 ? "1 área" : $"{areas:N0} áreas");
        return string.Join(", ", parts);
    }

    /// <summary>Makes the map again with the current choices and shows the result in numbers.</summary>
    private void Recompute()
    {
        if (_content is null)
            return;
        var choices = new FeatureChoice?[_content.Features.Count];
        foreach (var item in _items)
        {
            if (item.Cables.Count > 0)
            {
                foreach (var cable in item.Cables.Where(c => c.Show))
                    choices[cable.Feature] = new FeatureChoice(cable.Name, cable.Color);
            }
            else if (item.Show)
            {
                foreach (var feature in item.Group.Features)
                    choices[feature] = new FeatureChoice(item.Name, item.Color);
            }
        }
        _map = MapSimplifier.Draw(_content, choices, (SimplifyLevel)_level.SelectedIndex, Widths[_width.SelectedIndex]);
        ShowSummary();
    }

    private void ShowSummary()
    {
        if (_content is null || _map is null)
        {
            _summary.Text = "Escolha um KMZ ou KML para começar.";
            _generate.Enabled = false;
            return;
        }
        _summary.Text = _map.Layers.Count == 0
            ? "Nada marcado: marque pelo menos um item da lista."
            : $"No mapa novo: {Summary(_map)}. Os pedaços de cabo que se encontram viram um só.";
        _generate.Enabled = !_busy && _map.Layers.Count > 0;
    }

    private static string Summary(SimpleMap map)
    {
        var colors = map.Layers.Select(layer => layer.Color).Distinct().Count();
        return $"{Count(map.Points, map.Lines, map.Areas)}, em {(colors == 1 ? "1 cor" : $"{colors} cores")}";
    }

    private void SetBusy(bool busy, string text = "Gerando...")
    {
        _busy = busy;
        _generate.Text = busy ? text : GenerateText;
        _generate.Enabled = !busy && _map is { Layers.Count: > 0 };
        _progress.Visible = busy;
        if (FindForm() is { } window)
            window.UseWaitCursor = busy;
    }

    private async void Generate()
    {
        // A name still being typed counts.
        _grid.EndEdit();
        Recompute();
        if (_busy || _map is not { Layers.Count: > 0 } map || _path is null)
            return;
        using var dialog = new SaveFileDialog
        {
            Title = "Salvar KMZ de Beta",
            InitialDirectory = Path.GetDirectoryName(_path),
            FileName = Path.GetFileNameWithoutExtension(_path) + " - beta.kmz",
            DefaultExt = "kmz",
            Filter = "Google Earth (*.kmz)|*.kmz",
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        var output = dialog.FileName;
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            Dialogs.Warn(this, "Escolha outro nome", "O KMZ de Beta não pode substituir o original: salve com outro nome.");
            return;
        }
        var legend = _legend.Checked;
        var simple = map with
        {
            Title = Path.GetFileNameWithoutExtension(output), LegendTitle = _legendTitle.Text.Trim(), LegendText = _legendText.Text.Trim(),
        };

        SetBusy(true);
        _openOutput.Enabled = _showOutput.Enabled = false;
        try
        {
            await Task.Run(() => SimpleKmzWriter.Write(output, simple, legend));
            _lastOutput = output;
            _openOutput.Enabled = _showOutput.Enabled = true;
            SetBusy(false);
            var answer = Dialogs.Choose(this, TaskDialogIcon.ShieldSuccessGreenBar, "KMZ de Beta gerado",
                $"{Summary(simple)}.\n\n{output}", "Abrir", "Mostrar na pasta", "Fechar");
            if (answer == 0)
                OpenOutput();
            else if (answer == 1)
                Ui.ShowInFolder(output);
        }
        catch (AppException e)
        {
            Trace.TraceWarning("Falha ao gerar o KMZ de Beta: {0}", e.InnerException ?? e);
            Dialogs.Warn(this, "Não foi possível gerar o mapa", e.Message);
        }
        catch (Exception e)
        {
            Trace.TraceError("Falha ao gerar o KMZ de Beta: {0}", e);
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
            Dialogs.Warn(this, "Não foi possível abrir o KMZ",
                "Nenhum programa está associado a arquivos .kmz. Instale o Google Earth, ou importe o arquivo no " +
                "Google Maps (Meus mapas > Importar).", error);
    }
}
