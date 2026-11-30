using System.Drawing.Printing;
using System.Net;
using System.Text.Json;
using OspreyRelay.Core.Config;

namespace OspreyRelay.UI.Forms;

/// <summary>
/// Fax (SIP / T.38) settings shared by every edition: switch fax on, list the gateways (e.g.
/// Grandstream HT813s) and route received faxes by the number or SIP user they were sent to.
/// </summary>
public class FaxSettingsForm : Form
{
    private readonly ConfigManager _config;
    private readonly CheckBox _enabled;
    private readonly NumericUpDown _port;
    private readonly TextBox _bind, _stationId, _portalGroups;
    private readonly CheckBox _portalOn;
    private readonly NumericUpDown _portalPort, _portalDays;
    private readonly DataGridView _gateways, _rules;

    public FaxSettingsForm(ConfigManager config)
    {
        _config = config;
        var fax = JsonSerializer.Deserialize<FaxConfig>(JsonSerializer.Serialize(config.Config.Fax))!;

        Text = "Fax";
        Size = new Size(900, 680);
        MinimumSize = new Size(760, 460);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        // ── General ──────────────────────────────────────────────────────────
        var general = new TabPage("General") { Padding = new Padding(12) };
        int y = 12;
        _enabled = new CheckBox { Text = "Enable fax (SIP / T.38)", Location = new Point(12, y), AutoSize = true, Checked = fax.Enabled };
        general.Controls.Add(_enabled); y += 32;
        general.Controls.Add(new Label { Text = "SIP port (gateways send calls here):", Location = new Point(12, y), AutoSize = true }); y += 20;
        _port = new NumericUpDown { Location = new Point(12, y), Width = 90, Minimum = 1, Maximum = 65535, Value = fax.SipPort };
        general.Controls.Add(_port); y += 34;
        general.Controls.Add(new Label { Text = "Listen on address (0.0.0.0 = all):", Location = new Point(12, y), AutoSize = true }); y += 20;
        _bind = new TextBox { Location = new Point(12, y), Width = 160, Text = fax.SipBindAddress };
        general.Controls.Add(_bind); y += 34;
        general.Controls.Add(new Label { Text = "Station ID sent to remote fax machines (max 20 characters):", Location = new Point(12, y), AutoSize = true }); y += 20;
        _stationId = new TextBox { Location = new Point(12, y), Width = 220, MaxLength = 20, Text = fax.StationId };
        general.Controls.Add(_stationId); y += 40;

        _portalOn = new CheckBox { Text = "Fax web portal on the local network (received-fax log, view, download, reprint)", Location = new Point(12, y), AutoSize = true, Checked = fax.Portal.Enabled };
        general.Controls.Add(_portalOn); y += 28;
        general.Controls.Add(new Label { Text = "Port:", Location = new Point(30, y + 3), AutoSize = true });
        _portalPort = new NumericUpDown { Location = new Point(80, y), Width = 80, Minimum = 1, Maximum = 65535, Value = fax.Portal.Port };
        general.Controls.Add(_portalPort);
        general.Controls.Add(new Label { Text = "Keep faxes (days, 0 = forever):", Location = new Point(190, y + 3), AutoSize = true });
        _portalDays = new NumericUpDown { Location = new Point(390, y), Width = 70, Minimum = 0, Maximum = 3650, Value = fax.Portal.RetentionDays };
        general.Controls.Add(_portalDays); y += 32;
        general.Controls.Add(new Label { Text = @"Windows groups allowed (e.g. CONTOSO\Fax Users; blank = any signed-in Windows user):", Location = new Point(30, y), AutoSize = true }); y += 20;
        _portalGroups = new TextBox { Location = new Point(30, y), Width = 430, Text = string.Join("; ", fax.Portal.AllowedGroups) };
        general.Controls.Add(_portalGroups); y += 40;
        general.Controls.Add(new Label
        {
            Location = new Point(12, y), Size = new Size(820, 110), ForeColor = Color.DimGray,
            Text = "Grandstream HT813: set its Unconditional Call Forward to VoIP to <fax number> @ <this server> : <SIP port>, " +
                   "Fax Mode = T.38, Re-INVITE upon fax tone = Yes, Vocoders = PCMU/PCMA, Number of Rings = 2 (for caller ID), " +
                   "and Allow SIP from proxy only = No. Add the HT813 under Gateways with port 5062.\n\n" +
                   "The SIP port only opens while fax is enabled. Calls are accepted only from the gateways listed here.\n" +
                   "Sending faxes from email is configured separately (coming in the next update)."
        });
        tabs.TabPages.Add(general);

        // ── Gateways ─────────────────────────────────────────────────────────
        var gwPage = new TabPage("Gateways");
        _gateways = Grid();
        AddText(_gateways, "Name", "Name", 130);
        AddText(_gateways, "Host", "Address (IP or host name)", 170);
        AddText(_gateways, "Port", "Port", 60);
        AddText(_gateways, "Max", "Calls", 50);
        AddText(_gateways, "Prefix", "Dial prefix", 80);
        AddText(_gateways, "CallerId", "Caller ID", 110);
        AddText(_gateways, "Allowed", "Also accept calls from (IPs/CIDRs, comma-separated)", 230);
        _gateways.Columns.Add(new DataGridViewCheckBoxColumn { Name = "On", HeaderText = "On", Width = 40 });
        foreach (var g in fax.Gateways)
            _gateways.Rows.Add(g.Name, g.Host, g.Port, g.MaxConcurrentCalls, g.DialPrefix, g.CallerId, string.Join(", ", g.AllowedSources), g.Enabled);
        gwPage.Controls.Add(_gateways);
        gwPage.Controls.Add(Hint("One row per gateway. An HT813 is one analog line: Calls = 1, Port = 5062. New rows default to that."));
        _gateways.DefaultValuesNeeded += (_, e) => { e.Row.Cells["Port"].Value = 5062; e.Row.Cells["Max"].Value = 1; e.Row.Cells["On"].Value = true; };
        tabs.TabPages.Add(gwPage);

        // ── Inbound rules ────────────────────────────────────────────────────
        var rulesPage = new TabPage("Inbound rules");
        _rules = Grid();
        AddText(_rules, "Name", "Name", 110);
        AddText(_rules, "User", "Called number / SIP user (* = any, 555* = prefix)", 190);
        var gwCol = new DataGridViewComboBoxColumn { Name = "Gateway", HeaderText = "Gateway", Width = 120, FlatStyle = FlatStyle.Flat };
        gwCol.Items.Add("*");
        foreach (var g in fax.Gateways) if (!string.IsNullOrWhiteSpace(g.Name)) gwCol.Items.Add(g.Name);
        _rules.Columns.Add(gwCol);
        AddText(_rules, "Folder", @"Save to folder (D:\Faxes\%date%, \\server\share)", 220);
        var printers = new DataGridViewComboBoxColumn { Name = "Printer", HeaderText = "Print on", Width = 150, FlatStyle = FlatStyle.Flat };
        printers.Items.Add("");
        try { foreach (string p in PrinterSettings.InstalledPrinters) printers.Items.Add(p); } catch { }
        _rules.Columns.Add(printers);
        AddText(_rules, "Email", "Email to (comma-separated)", 170);
        _rules.Columns.Add(new DataGridViewCheckBoxColumn { Name = "On", HeaderText = "On", Width = 40 });
        foreach (var r in fax.InboundRules)
        {
            var user = r.CalledUser is "" or "*" ? r.CalledNumber : r.CalledUser;
            var gw = gwCol.Items.Contains(r.Gateway) ? r.Gateway : "*";
            if (!printers.Items.Contains(r.PrinterName)) printers.Items.Add(r.PrinterName);
            _rules.Rows.Add(r.Name, user, gw, r.SaveFolder, r.PrinterName, r.EmailTo, r.Enabled);
        }
        _rules.DefaultValuesNeeded += (_, e) => { e.Row.Cells["User"].Value = "*"; e.Row.Cells["Gateway"].Value = "*"; e.Row.Cells["Printer"].Value = ""; e.Row.Cells["On"].Value = true; };
        rulesPage.Controls.Add(_rules);
        rulesPage.Controls.Add(Hint("The most specific matching rule wins. A fax can go to a folder, a printer and email at once. " +
                                    "Faxes no rule matches are saved to the unrouted folder — never dropped. Email uses the relay's normal sender."));
        tabs.TabPages.Add(rulesPage);

        // ── Buttons ──────────────────────────────────────────────────────────
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80 };
        var ok = new Button { Text = "OK", Width = 80 };
        ok.Click += (_, _) => Save(fax);
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        Controls.Add(tabs);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private void Save(FaxConfig fax)
    {
        _gateways.EndEdit();
        _rules.EndEdit();
        var errors = new List<string>();

        var gateways = new List<SipFaxGateway>();
        foreach (DataGridViewRow row in _gateways.Rows)
        {
            if (row.IsNewRow) continue;
            string S(string c) => Convert.ToString(row.Cells[c].Value)?.Trim() ?? "";
            int I(string c, int d) => int.TryParse(S(c), out var v) ? v : d;
            var name = S("Name");
            if (name.Length == 0) { errors.Add($"Gateway row {row.Index + 1}: enter a name."); continue; }
            if (S("Host").Length == 0) errors.Add($"Gateway '{name}': enter its address.");
            var allowed = S("Allowed").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            foreach (var a in allowed)
                if (!IPAddress.TryParse(a.Split('/')[0], out _)) errors.Add($"Gateway '{name}': '{a}' is not an IP address or CIDR range.");
            var old = fax.Gateways.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            gateways.Add(new SipFaxGateway
            {
                Name = name, Host = S("Host"), Port = I("Port", 5062), MaxConcurrentCalls = Math.Max(1, I("Max", 1)),
                DialPrefix = S("Prefix"), CallerId = S("CallerId"), AllowedSources = allowed,
                Enabled = row.Cells["On"].Value is true,
                // Keep fields this screen doesn't edit (registration, dial format).
                Register = old?.Register ?? false, Username = old?.Username ?? "", PasswordEncrypted = old?.PasswordEncrypted ?? "",
                DialFormat = old?.DialFormat ?? DialFormat.E164,
            });
        }
        foreach (var dup in gateways.GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Two gateways are called '{dup.Key}'. Names must be unique.");

        var rules = new List<InboundFaxRule>();
        foreach (DataGridViewRow row in _rules.Rows)
        {
            if (row.IsNewRow) continue;
            string S(string c) => Convert.ToString(row.Cells[c].Value)?.Trim() ?? "";
            var name = S("Name").Length > 0 ? S("Name") : $"Rule {row.Index + 1}";
            var folder = S("Folder");
            if (folder.Length > 0 && !Path.IsPathFullyQualified(folder.Replace('/', '\\')))
                errors.Add($"Rule '{name}': the folder must be a full path (D:\\Faxes or \\\\server\\share\\Faxes).");
            if (folder.Length == 0 && S("Printer").Length == 0 && S("Email").Length == 0)
                errors.Add($"Rule '{name}': choose at least one of folder, printer or email.");
            var user = S("User").Length == 0 ? "*" : S("User");
            var old = fax.InboundRules.FirstOrDefault(r => r.Name == name);
            rules.Add(new InboundFaxRule
            {
                Id = old?.Id ?? Guid.NewGuid().ToString("N")[..8], Name = name, Enabled = row.Cells["On"].Value is true,
                // Digits (with optional + and trailing *) are a number; anything else is a SIP user.
                CalledUser = user, CalledNumber = "*",
                Gateway = S("Gateway").Length == 0 ? "*" : S("Gateway"),
                SaveFolder = folder, PrinterName = S("Printer"), EmailTo = S("Email"),
                DestinationType = S("Email").Length > 0 ? FileDestinationType.EmailRelay : (old?.DestinationType ?? FileDestinationType.EmailRelay),
                FolderPath = old?.FolderPath ?? "", OneDriveUser = old?.OneDriveUser ?? "", LibraryDriveId = old?.LibraryDriveId ?? "",
                FilenameTemplate = old?.FilenameTemplate ?? "",
            });
        }

        if (_enabled.Checked && gateways.Count(g => g.Enabled) == 0)
            errors.Add("Fax is enabled but no gateway is enabled.");
        if (!IPAddress.TryParse(_bind.Text.Trim(), out _))
            errors.Add($"'{_bind.Text}' is not a valid listen address.");

        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", errors.Take(10)), "Fax settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        fax.Enabled = _enabled.Checked;
        fax.SipPort = (int)_port.Value;
        fax.SipBindAddress = _bind.Text.Trim();
        fax.StationId = _stationId.Text.Trim();
        fax.Portal.Enabled = _portalOn.Checked;
        fax.Portal.Port = (int)_portalPort.Value;
        fax.Portal.RetentionDays = (int)_portalDays.Value;
        fax.Portal.AllowedGroups = _portalGroups.Text.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        fax.Gateways = gateways;
        fax.InboundRules = rules;

        var cfg = _config.Config;
        cfg.Fax = fax;
        _config.Save(cfg);
        DialogResult = DialogResult.OK;
    }

    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = true, AllowUserToDeleteRows = true,
        RowHeadersWidth = 24, BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.None,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, EditMode = DataGridViewEditMode.EditOnEnter,
    };

    private static void AddText(DataGridView g, string name, string header, int width) =>
        g.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = header, Width = width });

    private static Label Hint(string text) => new()
    {
        Text = text, Dock = DockStyle.Bottom, Height = 36, ForeColor = Color.DimGray, Padding = new Padding(6, 4, 6, 0)
    };
}
