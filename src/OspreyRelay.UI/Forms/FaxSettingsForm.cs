using System.Drawing.Printing;
using System.Net;
using System.Text.Json;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;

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
    private readonly TextBox _bind, _stationId, _portalGroups, _portalSendGroups;
    private readonly CheckBox _portalOn, _portalSend;
    private readonly NumericUpDown _portalPort, _portalDays;
    private readonly DataGridView _gateways, _rules, _routes;
    private readonly TextBox _faxDomain, _allowedSenders, _plusMailboxes, _triggers, _countries, _blocked;
    private readonly CheckBox _requireAuth, _subjectNumbers, _sequence, _rcptOk, _rcptFail, _rcptPage, _cover, _ecm, _slow;
    private readonly NumericUpDown _maxNumbers, _maxPages, _attempts, _retryMin, _t38After;
    private readonly CheckBox? _inLogOn, _outLogOn;
    private readonly Label? _inLogLib, _outLogLib;
    private readonly RelayLogger? _logger;

    public FaxSettingsForm(ConfigManager config, RelayLogger? logger = null)
    {
        _config = config;
        _logger = logger;
        var fax = JsonSerializer.Deserialize<FaxConfig>(JsonSerializer.Serialize(config.Config.Fax))!;

        Text = "Fax";
        Size = new Size(900, 680);
        MinimumSize = new Size(760, 460);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        // ── General ──────────────────────────────────────────────────────────
        var general = new TabPage("General") { Padding = new Padding(12), AutoScroll = true };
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

        _portalOn = new CheckBox { Text = "Fax web portal on the local network (send faxes, received and sent logs, view, download, reprint)", Location = new Point(12, y), AutoSize = true, Checked = fax.Portal.Enabled };
        general.Controls.Add(_portalOn); y += 28;
        general.Controls.Add(new Label { Text = "Port:", Location = new Point(30, y + 3), AutoSize = true });
        _portalPort = new NumericUpDown { Location = new Point(80, y), Width = 80, Minimum = 1, Maximum = 65535, Value = fax.Portal.Port };
        general.Controls.Add(_portalPort);
        general.Controls.Add(new Label { Text = "Keep faxes (days, 0 = forever):", Location = new Point(190, y + 3), AutoSize = true });
        _portalDays = new NumericUpDown { Location = new Point(390, y), Width = 70, Minimum = 0, Maximum = 3650, Value = fax.Portal.RetentionDays };
        general.Controls.Add(_portalDays); y += 32;
        general.Controls.Add(new Label { Text = @"Windows groups allowed (e.g. CONTOSO\Fax Users; blank = any signed-in Windows user):", Location = new Point(30, y), AutoSize = true }); y += 20;
        _portalGroups = new TextBox { Location = new Point(30, y), Width = 430, Text = string.Join("; ", fax.Portal.AllowedGroups) };
        general.Controls.Add(_portalGroups); y += 32;
        _portalSend = new CheckBox { Text = "Allow sending faxes from the portal", Location = new Point(30, y), AutoSize = true, Checked = fax.Portal.AllowSend };
        general.Controls.Add(_portalSend); y += 28;
        general.Controls.Add(new Label { Text = "Groups allowed to send (blank = every portal user):", Location = new Point(30, y), AutoSize = true }); y += 20;
        _portalSendGroups = new TextBox { Location = new Point(30, y), Width = 430, Text = string.Join("; ", fax.Portal.SendGroups) };
        general.Controls.Add(_portalSendGroups); y += 40;
        general.Controls.Add(new Label
        {
            Location = new Point(12, y), Size = new Size(820, 110), ForeColor = Color.DimGray,
            Text = "Grandstream HT813: set its Unconditional Call Forward to VoIP to <fax number> @ <this server> : <SIP port>, " +
                   "Fax Mode = T.38, Re-INVITE upon fax tone = Yes, Vocoders = PCMU/PCMA, Number of Rings = 2 (for caller ID), " +
                   "and Allow SIP from proxy only = No. Add the HT813 under Gateways with port 5062.\n\n" +
                   "The SIP port only opens while fax is enabled. Calls are accepted only from the gateways listed here.\n" +
                   "To send a fax, email <number>@<fax domain> through this relay (see the Sending tab)."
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
        var dialCol = new DataGridViewComboBoxColumn { Name = "Dial", HeaderText = "Number sent as", Width = 170, FlatStyle = FlatStyle.Flat };
        dialCol.Items.AddRange(DialLabels);
        _gateways.Columns.Add(dialCol);
        AddText(_gateways, "CallerId", "Caller ID", 110);
        AddText(_gateways, "Allowed", "Also accept calls from (IPs/CIDRs, comma-separated)", 230);
        _gateways.Columns.Add(new DataGridViewCheckBoxColumn { Name = "On", HeaderText = "On", Width = 40 });
        foreach (var g in fax.Gateways)
            _gateways.Rows.Add(g.Name, g.Host, g.Port, g.MaxConcurrentCalls, g.DialPrefix, DialLabels[DialIndex(g.DialFormat)], g.CallerId, string.Join(", ", g.AllowedSources), g.Enabled);
        gwPage.Controls.Add(_gateways);
        gwPage.Controls.Add(Hint("One row per gateway. An HT813 is one analog line: Calls = 1, Port = 5062. " +
                                 "\"Number sent as\" is what the gateway dials: analog lines need digits only (no +)."));
        _gateways.DefaultValuesNeeded += (_, e) => { e.Row.Cells["Port"].Value = 5062; e.Row.Cells["Max"].Value = 1; e.Row.Cells["Dial"].Value = DialLabels[0]; e.Row.Cells["On"].Value = true; };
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

        // ── Sending (email → fax) ────────────────────────────────────────────
        var send = new TabPage("Sending") { AutoScroll = true };
        y = 12;
        Label L(string text, int x, int yy) { var l = new Label { Text = text, Location = new Point(x, yy + 3), AutoSize = true }; send.Controls.Add(l); return l; }
        T(out _faxDomain, fax.FaxDomain, 200, 0);
        L("Fax domain:", 12, y); _faxDomain.Location = new Point(200, y);
        L("users email <number>@this domain, e.g. 5551234567@" + (fax.FaxDomain.Length > 0 ? fax.FaxDomain : "fax.local"), 410, y); y += 30;
        _requireAuth = C("Only senders that log in to the relay (SMTP AUTH) may fax", fax.RequireSmtpAuth, ref y);
        T(out _allowedSenders, string.Join("; ", fax.AllowedSenders), 420, 0);
        L("Allowed senders (blank = any):", 12, y); _allowedSenders.Location = new Point(200, y);
        L("addresses or @domain", 630, y); y += 30;
        T(out _countries, string.Join(", ", fax.AllowedCountryCodes), 120, 0);
        L("Country codes allowed:", 12, y); _countries.Location = new Point(200, y);
        L($"blank = home country only (+{fax.DefaultCountryCode})", 330, y); y += 30;
        T(out _blocked, string.Join(", ", fax.BlockedPrefixes), 420, 0);
        L("Never dial (prefixes):", 12, y); _blocked.Location = new Point(200, y); y += 34;

        _subjectNumbers = C("Accept numbers in the subject, e.g. \"[FAX:555-123-4567, 555-987-6543] Invoice\"", fax.AllowSubjectNumber, ref y);
        T(out _triggers, string.Join("; ", fax.SubjectTriggerAddresses), 420, 0);
        L("…for mail sent to:", 30, y); _triggers.Location = new Point(200, y); y += 30;
        T(out _plusMailboxes, string.Join("; ", fax.PlusAddressMailboxes), 420, 0);
        L("Plus-address mailboxes:", 12, y); _plusMailboxes.Location = new Point(200, y);
        L("fax@contoso.com → fax+<number>@contoso.com", 630, y); y += 34;

        _maxNumbers = N(fax.MaxNumbersPerMessage, 1, 100); L("Most numbers per email:", 12, y); _maxNumbers.Location = new Point(200, y);
        _maxPages = N(fax.MaxPagesPerJob, 0, 1000); L("Most pages (0 = no limit):", 300, y); _maxPages.Location = new Point(470, y); y += 30;
        _attempts = N(fax.MaxAttempts, 1, 10); L("Attempts per number:", 12, y); _attempts.Location = new Point(200, y);
        _retryMin = N(fax.RetryDelayMinutes, 1, 120); L("Minutes between attempts:", 300, y); _retryMin.Location = new Point(470, y); y += 32;
        _sequence = C("Several numbers in one email: send one at a time, in the order written", fax.SendInSequence, ref y);
        _cover = C("Add a cover page (sender, numbers, subject and the email text)", fax.UseCoverSheet, ref y);
        _rcptOk = C("Email the sender a receipt when the fax is sent", fax.SendReceiptOnSuccess, ref y);
        _rcptFail = C("Email the sender when a fax fails or is refused", fax.SendReceiptOnFailure, ref y);
        _rcptPage = C("Attach page 1 to the receipt", fax.AttachFirstPageToReceipt, ref y);
        y += 8;
        L("Line compatibility (change only if faxes fail):", 12, y); y += 26;
        _ecm = C("Error correction (ECM)", fax.Ecm, ref y);
        _slow = C("Limit speed to 9600 bps (slower, more tolerant of poor lines and gateways)", fax.MaxBitRate <= 9600, ref y);
        _t38After = N(fax.T38ReinviteSeconds, 0, 60); L("Ask the gateway to switch to T.38 after (seconds; 0 = wait for the gateway to switch):", 12, y); _t38After.Location = new Point(560, y); y += 32;
        send.Controls.Add(new Label
        {
            Location = new Point(12, y + 4), Size = new Size(820, 50), ForeColor = Color.DimGray,
            Text = "Attachments are faxed in order: PDF, TIFF, PNG/JPEG/GIF/BMP and text. Word/Excel files are refused — save them as PDF. " +
                   "A message with no attachment faxes its text. Receipts are sent from the relay's sender address."
        });
        tabs.TabPages.Add(send);

        CheckBox C(string text, bool value, ref int yy)
        {
            var c = new CheckBox { Text = text, Checked = value, Location = new Point(12, yy), AutoSize = true };
            send.Controls.Add(c); yy += 26; return c;
        }
        void T(out TextBox box, string value, int width, int _) { box = new TextBox { Text = value, Width = width }; send.Controls.Add(box); }
        NumericUpDown N(int value, int min, int max)
        {
            var n = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 70 };
            send.Controls.Add(n); return n;
        }

        // ── Outbound routes ──────────────────────────────────────────────────
        var routesPage = new TabPage("Outbound lines");
        _routes = Grid();
        AddText(_routes, "Name", "Name", 120);
        AddText(_routes, "Prefix", "Numbers starting with (+1, +1555, * = any)", 200);
        AddText(_routes, "Sender", "Sender (address, @domain or *)", 190);
        AddText(_routes, "Gateways", "Gateways, in order (comma-separated)", 220);
        AddText(_routes, "CallerId", "Caller ID", 110);
        _routes.Columns.Add(new DataGridViewCheckBoxColumn { Name = "On", HeaderText = "On", Width = 40 });
        foreach (var r in fax.OutboundRoutes)
            _routes.Rows.Add(r.Name, r.DestinationPrefix, r.Sender, string.Join(", ", r.Gateways), r.CallerId, r.Enabled);
        _routes.DefaultValuesNeeded += (_, e) => { e.Row.Cells["Prefix"].Value = "*"; e.Row.Cells["Sender"].Value = "*"; e.Row.Cells["On"].Value = true; };
        routesPage.Controls.Add(_routes);
        routesPage.Controls.Add(Hint("Leave empty to use every enabled gateway, in the order listed. The longest matching prefix wins; " +
                                     "the next gateway is used when one is busy. Numbers no route covers are refused."));
        tabs.TabPages.Add(routesPage);

        // ── SharePoint log (M365) ────────────────────────────────────────────
        if (Edition.Current.SupportsSharePointFaxLog)
        {
            var spPage = new TabPage("SharePoint log") { Padding = new Padding(12) };
            int sy = 12;
            (CheckBox, Label) LogRow(string title, FaxLibraryLog log, string which)
            {
                var on = new CheckBox { Text = title, Checked = log.Enabled, Location = new Point(12, sy), AutoSize = true };
                var lib = new Label { Text = LibText(log), Location = new Point(30, sy + 28), AutoSize = true, ForeColor = Color.DimGray, Tag = log.DriveId };
                var pick = new Button { Text = "Choose library…", Location = new Point(30, sy + 50), Width = 130 };
                var folderLbl = new Label { Text = "Folder:", Location = new Point(175, sy + 54), AutoSize = true };
                var folder = new TextBox { Text = log.FolderPath, Location = new Point(225, sy + 51), Width = 200, Name = which + "Folder" };
                pick.Click += (_, _) =>
                {
                    if (_logger == null) return;
                    if (Edition.Current.PickFaxLibrary(this, _config, _logger) is { } chosen)
                    {
                        lib.Tag = chosen.DriveId;
                        lib.Text = chosen.Name;
                        lib.AccessibleDescription = chosen.Name;
                    }
                };
                spPage.Controls.AddRange(new Control[] { on, lib, pick, folderLbl, folder });
                sy += 100;
                return (on, lib);
            }
            (_inLogOn, _inLogLib) = LogRow("Log received faxes (one row per fax: the PDF plus caller ID, pages, line…)", fax.InboundLog, "in");
            (_outLogOn, _outLogLib) = LogRow("Log sent faxes (one row per number, status updated as it sends)", fax.OutboundLog, "out");
            spPage.Controls.Add(new Label
            {
                Location = new Point(12, sy), Size = new Size(820, 60), ForeColor = Color.DimGray,
                Text = "Columns (Caller number, Pages, Status, …) are added to the library the first time it is used. " +
                       "Creating columns may need the Sites.Manage.All permission; if it fails, add them by hand."
            });
            tabs.TabPages.Add(spPage);
        }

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
                // Keep fields this screen doesn't edit (registration).
                Register = old?.Register ?? false, Username = old?.Username ?? "", PasswordEncrypted = old?.PasswordEncrypted ?? "",
                DialFormat = DialFromLabel(S("Dial")),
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

        _routes.EndEdit();
        var routes = new List<OutboundFaxRoute>();
        foreach (DataGridViewRow row in _routes.Rows)
        {
            if (row.IsNewRow) continue;
            string S(string c) => Convert.ToString(row.Cells[c].Value)?.Trim() ?? "";
            var name = S("Name").Length > 0 ? S("Name") : $"Route {row.Index + 1}";
            var gws = S("Gateways").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (gws.Count == 0) errors.Add($"Outbound line '{name}': list at least one gateway.");
            foreach (var g in gws)
                if (!gateways.Any(x => x.Name.Equals(g, StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"Outbound line '{name}': there is no gateway called '{g}'.");
            var prefix = S("Prefix").Length == 0 ? "*" : S("Prefix");
            if (prefix != "*" && !System.Text.RegularExpressions.Regex.IsMatch(prefix, @"^\+\d{1,14}$"))
                errors.Add($"Outbound line '{name}': the prefix must be * or + and digits (e.g. +1 or +1555).");
            routes.Add(new OutboundFaxRoute
            {
                Name = name, DestinationPrefix = prefix, Sender = S("Sender").Length == 0 ? "*" : S("Sender"),
                Gateways = gws, CallerId = S("CallerId"), Enabled = row.Cells["On"].Value is true,
            });
        }

        if (_faxDomain.Text.Trim().Contains('@') || _faxDomain.Text.Trim().Contains(' '))
            errors.Add("The fax domain is a domain only, e.g. fax.local.");
        var countries = Split(_countries.Text).Select(c => c.TrimStart('+')).ToList();
        if (countries.Any(c => !c.All(char.IsAsciiDigit) || c.Length is 0 or > 3))
            errors.Add("Country codes are 1–3 digits, e.g. 1, 44.");
        var blocked = Split(_blocked.Text);
        if (blocked.Any(b => !System.Text.RegularExpressions.Regex.IsMatch(b, @"^\+\d+$")))
            errors.Add("Blocked prefixes are + and digits, e.g. +1900.");

        if (_inLogOn?.Checked == true && string.IsNullOrEmpty(_inLogLib?.Tag as string))
            errors.Add("Choose a library for the received-fax log.");
        if (_outLogOn?.Checked == true && string.IsNullOrEmpty(_outLogLib?.Tag as string))
            errors.Add("Choose a library for the sent-fax log.");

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
        fax.Portal.AllowSend = _portalSend.Checked;
        fax.Portal.SendGroups = _portalSendGroups.Text.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        fax.Gateways = gateways;
        fax.InboundRules = rules;
        fax.OutboundRoutes = routes;

        fax.FaxDomain = _faxDomain.Text.Trim();
        fax.RequireSmtpAuth = _requireAuth.Checked;
        fax.AllowedSenders = Split(_allowedSenders.Text);
        fax.AllowedCountryCodes = countries;
        fax.BlockedPrefixes = blocked;
        fax.AllowSubjectNumber = _subjectNumbers.Checked;
        fax.SubjectTriggerAddresses = Split(_triggers.Text);
        fax.PlusAddressMailboxes = Split(_plusMailboxes.Text);
        fax.MaxNumbersPerMessage = (int)_maxNumbers.Value;
        fax.MaxPagesPerJob = (int)_maxPages.Value;
        fax.MaxAttempts = (int)_attempts.Value;
        fax.RetryDelayMinutes = (int)_retryMin.Value;
        fax.SendInSequence = _sequence.Checked;
        fax.UseCoverSheet = _cover.Checked;
        fax.SendReceiptOnSuccess = _rcptOk.Checked;
        fax.SendReceiptOnFailure = _rcptFail.Checked;
        fax.AttachFirstPageToReceipt = _rcptPage.Checked;
        fax.Ecm = _ecm.Checked;
        fax.MaxBitRate = _slow.Checked ? 9600 : 14400;
        fax.T38ReinviteSeconds = (int)_t38After.Value;

        void SaveLog(FaxLibraryLog log, CheckBox? on, Label? lib, string which)
        {
            if (on == null || lib == null) return;
            log.Enabled = on.Checked;
            log.DriveId = lib.Tag as string ?? "";
            if (lib.AccessibleDescription is { Length: > 0 } n) log.LibraryName = n;
            if (Controls.Find(which + "Folder", true).FirstOrDefault() is TextBox f)
                log.FolderPath = f.Text.Trim().Length == 0 ? "/" : "/" + f.Text.Trim().Trim('/');
        }
        SaveLog(fax.InboundLog, _inLogOn, _inLogLib, "in");
        SaveLog(fax.OutboundLog, _outLogOn, _outLogLib, "out");

        var cfg = _config.Config;
        cfg.Fax = fax;
        _config.Save(cfg);
        DialogResult = DialogResult.OK;
    }

    // What the gateway is asked to dial. Order: the default first.
    private static readonly string[] DialLabels =
    {
        "Digits: 15551234567", "National: 5551234567", "With plus: +15551234567",
    };

    private static int DialIndex(DialFormat f) => f switch { DialFormat.National => 1, DialFormat.E164 => 2, _ => 0 };

    private static DialFormat DialFromLabel(string label) => Array.IndexOf(DialLabels, label) switch
    {
        1 => DialFormat.National, 2 => DialFormat.E164, _ => DialFormat.E164NoPlus,
    };

    private static List<string> Split(string text) =>
        text.Split(new[] { ';', ',', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string LibText(FaxLibraryLog log) =>
        string.IsNullOrEmpty(log.DriveId) ? "(no library chosen)"
        : log.LibraryName.Length > 0 ? log.LibraryName : "Library " + log.DriveId[..Math.Min(12, log.DriveId.Length)] + "…";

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
