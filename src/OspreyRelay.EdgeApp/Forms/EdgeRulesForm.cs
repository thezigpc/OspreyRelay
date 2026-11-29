using OspreyRelay.Core.Config;

namespace OspreyRelay.EdgeApp.Forms;

/// <summary>Edge routing rules: an ordered list (first match wins), plus what happens to email
/// no rule matches.</summary>
internal sealed class EdgeRulesForm : Form
{
    private readonly ConfigManager _config;
    private readonly List<RoutingRule> _rules;
    private readonly ListView _list;
    private readonly ComboBox _noMatch;
    private readonly TextBox _unrouted;

    public EdgeRulesForm(ConfigManager config)
    {
        _config = config;
        var cfg = config.Config;
        _rules = cfg.Rules.Select(r => System.Text.Json.JsonSerializer.Deserialize<RoutingRule>(
            System.Text.Json.JsonSerializer.Serialize(r))!).ToList();

        EdgeUi.Dialog(this, "Routing Rules", 470);
        ClientSize = new Size(640, 470);

        int y = 12;
        EdgeUi.Caption(this, "Rules are checked top to bottom; the first match wins.", ref y);
        _list = new ListView
        {
            Location = new Point(12, y), Size = new Size(520, 220), View = View.Details,
            FullRowSelect = true, HideSelection = false, CheckBoxes = true, Font = EdgeUi.Body
        };
        _list.Columns.Add("Rule", 500);
        _list.DoubleClick += (_, _) => Edit();
        Controls.Add(_list);

        int bx = 540, by = y;
        Button Btn(string text, Action a)
        {
            var b = new Button { Text = text, Location = new Point(bx, by), Width = 88, Font = EdgeUi.Body };
            b.Click += (_, _) => a();
            Controls.Add(b);
            by += 32;
            return b;
        }
        Btn("Add…", Add);
        Btn("Edit…", Edit);
        Btn("Delete", Delete);
        Btn("Move up", () => MoveRule(-1));
        Btn("Move down", () => MoveRule(1));
        y += 230;

        _noMatch = EdgeUi.Combo(this, "When no rule matches:", ref y,
            "Relay via the smarthost", "Save to the unrouted folder", "Reject the email (SMTP 550)");
        _noMatch.SelectedIndex = cfg.GlobalMode == RelayMode.EmailRelay ? 0 : (int)cfg.NoMatchBehavior;
        _unrouted = EdgeUi.FolderField(this, "Unrouted folder (blank = default under ProgramData):", ref y, "");
        _unrouted.Text = cfg.UnroutedLocalPath;

        var (ok, _) = EdgeUi.OkCancel(this, y + 6);
        ok.Location = new Point(456, y + 6);
        Controls[Controls.Count - 1].Location = new Point(542, y + 6);
        ok.Click += (_, _) => Save();

        Refresh_();
    }

    private void Refresh_()
    {
        _list.Items.Clear();
        foreach (var r in _rules)
            _list.Items.Add(new ListViewItem(EdgeRuleEditorForm.Describe(r)) { Checked = r.Enabled, Tag = r });
    }

    private int Selected => _list.SelectedIndices.Count > 0 ? _list.SelectedIndices[0] : -1;

    private void Add()
    {
        using var dlg = new EdgeRuleEditorForm(null);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _rules.Add(dlg.Result);
        Refresh_();
    }

    private void Edit()
    {
        var i = Selected;
        if (i < 0) return;
        _rules[i].Enabled = _list.Items[i].Checked;
        using var dlg = new EdgeRuleEditorForm(_rules[i]);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _rules[i] = dlg.Result;
        Refresh_();
    }

    private void Delete()
    {
        var i = Selected;
        if (i < 0) return;
        _rules.RemoveAt(i);
        Refresh_();
    }

    private void MoveRule(int delta)
    {
        var i = Selected;
        var j = i + delta;
        if (i < 0 || j < 0 || j >= _rules.Count) return;
        (_rules[i], _rules[j]) = (_rules[j], _rules[i]);
        Refresh_();
        _list.Items[j].Selected = true;
    }

    private void Save()
    {
        for (int i = 0; i < _rules.Count; i++) _rules[i].Enabled = _list.Items[i].Checked;

        var cfg = _config.Config;
        cfg.Rules = _rules;
        // Edge always routes per rule; "relay everything" is just "no match → relay".
        cfg.GlobalMode = RelayMode.Hybrid;
        cfg.NoMatchBehavior = (NoMatchBehavior)_noMatch.SelectedIndex;
        cfg.UnroutedAction = UnroutedAction.LocalFolder;
        cfg.UnroutedLocalPath = _unrouted.Text.Trim();
        _config.Save(cfg);
    }
}

/// <summary>Edits one FTP rule for Edge: uploads into a virtual folder (optionally from one FTP
/// user) are saved to a local or network folder.</summary>
internal sealed class EdgeFtpRuleEditorForm : Form
{
    private readonly TextBox _name, _virtual, _user, _folder, _template;
    private readonly CheckBox _enabled;

    public FtpRoutingRule? Result { get; private set; }

    public EdgeFtpRuleEditorForm(FtpRoutingRule? rule)
    {
        EdgeUi.Dialog(this, rule == null ? "Add FTP Rule" : "Edit FTP Rule", 330);
        int y = 12;
        _enabled = EdgeUi.Check(this, "Enabled", ref y);
        _name = EdgeUi.Text(this, "Name:", ref y);
        _virtual = EdgeUi.Text(this, "FTP folder (e.g. / or /scans):", ref y);
        _user = EdgeUi.Text(this, "FTP user (blank = any user):", ref y);
        _folder = EdgeUi.FolderField(this, "Save to folder (variables like %username%, %date% allowed):", ref y,
            @"D:\FtpDrop\%username%");
        _template = EdgeUi.Text(this, "File name template (optional):", ref y);
        var (ok, _) = EdgeUi.OkCancel(this, y + 6);

        var r = rule ?? new FtpRoutingRule { FolderPath = "" };
        _enabled.Checked = r.Enabled;
        _name.Text = r.Name;
        _virtual.Text = r.VirtualPath;
        _user.Text = r.Username;
        _folder.Text = r.FolderPath;
        _template.Text = r.FilenameTemplate ?? "";

        ok.Click += (_, _) =>
        {
            var f = _folder.Text.Trim().Replace('/', '\\');
            if (!Path.IsPathFullyQualified(f))
            {
                MessageBox.Show(this, @"The folder must be a full path, e.g. D:\FtpDrop or \\server\share\FtpDrop.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }
            Result = new FtpRoutingRule
            {
                Id = r.Id, Enabled = _enabled.Checked, Name = _name.Text.Trim(),
                VirtualPath = string.IsNullOrWhiteSpace(_virtual.Text) ? "/" : _virtual.Text.Trim(),
                Username = _user.Text.Trim(), DestinationType = FileDestinationType.LocalFolder,
                FolderPath = _folder.Text.Trim(),
                FilenameTemplate = string.IsNullOrWhiteSpace(_template.Text) ? null : _template.Text.Trim()
            };
        };
    }
}
