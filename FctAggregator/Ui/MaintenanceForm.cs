namespace FctAggregator;

    public class MaintenanceForm : AppForm
    {
        public MaintenanceRecord Result { get; }

        private readonly bool _isEdit;
        private readonly List<string> _batchItems;
        private readonly List<string> _resolverPool;

        private TextBox _failItem = null!, _reason = null!;
        private TextBox _resolution = null!, _notes = null!;
        private TextBox _batchView = null!;
        private ComboBox _severity = null!, _status = null!, _resolver = null!;
        private readonly Database? _db;
        private CheckBox _mergeOne = null!;
        private DateTimePicker _date = null!;
        private Control _resolverHost = null!;

        private bool IsBatch => _batchItems.Count > 0;

        public MaintenanceForm(string stationId,
                               MaintenanceRecord? edit = null,
                               IEnumerable<string>? failItems = null,
                               IEnumerable<string>? resolvers = null,
                               Database? db = null)
        {
            _db = db;
            _isEdit = edit is { Id: > 0 };
            _batchItems = failItems?.Where(x => !string.IsNullOrWhiteSpace(x))
                                    .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToList() ?? new List<string>();
            _resolverPool = resolvers?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();

            Result = edit?.Clone() ?? new MaintenanceRecord { StationId = stationId, Status = MaintenanceMeta.DefaultStatus };
            if (!_isEdit && string.IsNullOrEmpty(Result.StationId)) Result.StationId = stationId;
            if (IsBatch) Result.FailItem = _batchItems[0];

        Text = _isEdit ? $"编辑维修记录 #{Result.Id}"
             : IsBatch ? $"新增维修记录（{_batchItems.Count} 个故障项）"
                       : "新增维修记录";
        Width = 470;
        Height = IsBatch ? 620 : 560;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        Font = Theme.CachedFont("Microsoft YaHei UI", 9F);
        BuildUi();
        LoadValues();
    }

    private void BuildUi()
    {
        int rows = IsBatch ? 9 : 8;
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(14), RowCount = rows,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows; i++)
        {
            bool tall = (IsBatch && i == 1) || i == 5 || i == 7;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, tall ? 68 : 34));
        }

        var m = new Padding(3, 5, 3, 5);
        _date = new DateTimePicker
        {
            Dock = DockStyle.Fill, Format = DateTimePickerFormat.Custom,
            CustomFormat = "yyyy-MM-dd HH:mm", ShowUpDown = true, Value = DateTime.Now, Margin = m,
        };
        _failItem = new TextBox { Dock = DockStyle.Fill, Margin = m };
        _batchView = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, Margin = m,
            BackColor = Theme.ToolAltRow,
        };
        _reason = new TextBox { Dock = DockStyle.Fill, Margin = m };
        _severity = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = m };
        _severity.Items.AddRange(MaintenanceMeta.SeverityOrderZh.Cast<object>().ToArray());
        _resolver = new ComboBox
        {
            Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, Margin = m,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
        };
        if (_resolverPool.Count > 0) _resolver.Items.AddRange(_resolverPool.Cast<object>().ToArray());
        var resolverHost = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0),
        };
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        var btnPickWho = new Button
        {
            Dock = DockStyle.Fill, Text = "选择", Margin = new Padding(2, 5, 2, 5),
            BackColor = Theme.BrandRed, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        btnPickWho.Click += (_, _) => PickResolvers();
        btnPickWho.Enabled = _db != null;
        var btnAddWho = new Button
        {
            Dock = DockStyle.Fill, Text = "+ 人员", Margin = new Padding(0, 5, 3, 5),
            BackColor = Theme.NearBlack, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        btnAddWho.Click += (_, _) => ManageResolvers();
        btnAddWho.Enabled = _db != null;
        resolverHost.Controls.Add(_resolver, 0, 0);
        resolverHost.Controls.Add(btnPickWho, 1, 0);
        resolverHost.Controls.Add(btnAddWho, 2, 0);
        _resolverHost = resolverHost;

        _resolution = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Margin = m };
        _status = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = m };
        _status.Items.AddRange(MaintenanceMeta.StatusItems());
        _notes = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Margin = m };
        _mergeOne = new CheckBox
        {
            Dock = DockStyle.Fill, Margin = m,
            Text = $"合并为一条记录（否则建 {_batchItems.Count} 条，每个故障项一条）",
        };

        void AddRow(int r, string label, Control c)
        {
            var lbl = new Label
            {
                Text = label, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, AutoSize = false,
            };
            layout.Controls.Add(lbl, 0, r);
            layout.Controls.Add(c, 1, r);
        }
        AddRow(0, "记录日期 *:", _date);
        AddRow(1, IsBatch ? $"故障项目({_batchItems.Count}):" : "故障项目 *:", IsBatch ? _batchView : _failItem);
        AddRow(2, "故障描述:", _reason);
        AddRow(3, "严重程度:", _severity);
        AddRow(4, "维修人员:", _resolverHost);
        AddRow(5, "维修措施:", _resolution);
        AddRow(6, "当前状态:", _status);
        AddRow(7, "备注:", _notes);
        if (IsBatch) AddRow(8, "", _mergeOne);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(10),
        };
        var ok = new Button { Text = "保存", Width = 80, DialogResult = DialogResult.None };
        ok.Click += OnSave;
        var cancel = new Button { Text = "取消", Width = 80, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        CancelButton = cancel;

        Controls.Add(layout);
        Controls.Add(buttons);
    }

    private void LoadValues()
    {
        _failItem.Text = Result.FailItem;
        _reason.Text = Result.FailReason;
        _resolver.Text = Result.Resolver;
        _resolution.Text = Result.Resolution;
        _notes.Text = Result.Notes;
        if (IsBatch)
            _batchView.Text = string.Join(Environment.NewLine, _batchItems.Select((x, i) => $"{i + 1}. {x}"));

        _severity.SelectedItem = MaintenanceMeta.SeverityZhOf(
            string.IsNullOrEmpty(Result.Severity) ? MaintenanceMeta.DefaultSeverity : Result.Severity);
        if (_severity.SelectedIndex < 0) _severity.SelectedIndex = 0;

        _status.SelectedItem = MaintenanceMeta.ZhOf(MaintenanceMeta.Normalize(Result.Status));
        if (_status.SelectedIndex < 0)
            _status.SelectedItem = MaintenanceMeta.ZhOf(MaintenanceMeta.DefaultStatus);

        if (!string.IsNullOrWhiteSpace(Result.CreatedAt) &&
            DateTime.TryParse(Result.CreatedAt, out var dt))
            _date.Value = dt;
    }

    private void PickResolvers()
    {
        if (_db == null) return;
        using var dlg = new ResolverPickerForm(_db, _resolver.Text);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ReloadResolverItems(dlg.Result);
        _resolver.Text = dlg.Result;
    }

    private void ManageResolvers()
    {
        if (_db == null) return;
        var keep = _resolver.Text.Trim();
        using var dlg = new ResolverManagerForm(_db, keep);
        dlg.ShowDialog(this);
        if (!dlg.Changed) return;
        ReloadResolverItems(keep);
    }

    private void ReloadResolverItems(string keep)
    {
        if (_db == null) return;
        try
        {
            var items = _db.ListResolvers();
            _resolver.BeginUpdate();
            _resolver.Items.Clear();
            _resolver.Items.AddRange(items.Cast<object>().ToArray());
            _resolver.EndUpdate();
            var hit = items.FirstOrDefault(x => string.Equals(x, keep, StringComparison.OrdinalIgnoreCase));
            if (hit != null) _resolver.SelectedItem = hit; else _resolver.Text = keep;
        }
        catch (Exception ex) { Logger.Warning($"刷新维修人候选失败: {ex.Message}"); }
    }

    private void OnSave(object? sender, EventArgs e)
    {
        if (!IsBatch && string.IsNullOrWhiteSpace(_failItem.Text))
        {
            MessageBox.Show("故障项目为必填项。", "提示");
            return;
        }
        if (!IsBatch) Result.FailItem = _failItem.Text.Trim();
        Result.FailReason = _reason.Text.Trim();
        Result.Severity = MaintenanceMeta.SeverityKeyOf(_severity.SelectedItem?.ToString());
        Result.Resolver = ResolverUtil.Normalize(_resolver.Text);
        if (_db != null)
        {
            foreach (var who in ResolverUtil.Split(Result.Resolver))
            {
                try { if (_db.AddResolver(who)) Logger.Info($"维修人员名单自动新增: {who}"); }
                catch (Exception ex) { Logger.Warning($"自动登记维修人失败: {ex.Message}"); }
            }
        }
        Result.Resolution = _resolution.Text.Trim();
        Result.Notes = _notes.Text.Trim();
        Result.Status = MaintenanceMeta.KeyOf(_status.SelectedItem?.ToString());
        if (string.IsNullOrEmpty(Result.Status)) Result.Status = MaintenanceMeta.DefaultStatus;
        Result.CreatedAt = _date.Value.ToString("yyyy-MM-dd HH:mm:ss");
        DialogResult = DialogResult.OK;
        Close();
    }

    public List<MaintenanceRecord> BatchResults()
    {
        if (!IsBatch) return new List<MaintenanceRecord> { Result };

        if (_mergeOne.Checked)
        {
            var one = Result.Clone();
            one.FailItem = string.Join(" / ", _batchItems);
            return new List<MaintenanceRecord> { one };
        }
        return _batchItems.Select(item =>
        {
            var r = Result.Clone();
            r.Id = 0;
            r.FailItem = item;
            return r;
        }).ToList();
    }
}
