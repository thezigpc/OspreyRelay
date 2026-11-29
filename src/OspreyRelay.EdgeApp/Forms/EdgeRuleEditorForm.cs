using OspreyRelay.Core.Config;

namespace OspreyRelay.EdgeApp.Forms;

/// <summary>Edits one email routing rule for Edge: match an address, subject or sender, then save
/// to a folder or relay through the smarthost.</summary>
internal sealed class EdgeRuleEditorForm : Form
{
    private static readonly (MatchMode Mode, string Label)[] Modes =
    {
        (MatchMode.ExactTo,      "To address is exactly…"),
        (MatchMode.DomainSuffix, "To address has subdomain… (e.g. user@scans.corp.com)"),
        (MatchMode.RegexTo,      "To address matches regex…"),
        (MatchMode.RegexFrom,    "From address matches regex…"),
        (MatchMode.RegexSubject, "Subject matches regex…"),
    };

    private static readonly (FileDestinationType Type, string Label)[] Destinations =
    {
        (FileDestinationType.LocalFolder, "Save to a folder (local or network share)"),
        (FileDestinationType.EmailRelay,  "Relay via the smarthost in Settings"),
    };

    private readonly ComboBox _mode, _dest, _saveWhat, _noAttach;
    private readonly TextBox _pattern, _baseDomain, _folder, _template, _deliverTo;
    private readonly CheckBox _enabled, _caseInsensitive, _perEmail;
    private readonly Label _baseDomainLabel;
    private readonly Control[] _folderControls;

    public RoutingRule Result { get; }

    public EdgeRuleEditorForm(RoutingRule? rule)
    {
        Result = rule != null ? Clone(rule) : new RoutingRule { Mode = MatchMode.ExactTo, DestinationType = FileDestinationType.LocalFolder };
        EdgeUi.Dialog(this, rule == null ? "Add Rule" : "Edit Rule", 560);

        int y = 12;
        _enabled = EdgeUi.Check(this, "Enabled", ref y);
        _mode = EdgeUi.Combo(this, "Match when:", ref y, Modes.Select(m => m.Label).ToArray());
        _pattern = EdgeUi.Text(this, "Value (address, subdomain or regex):", ref y);
        int by = y;
        _baseDomainLabel = EdgeUi.Caption(this, "Base domain (subdomain match only; blank = any):", ref by);
        _baseDomain = new TextBox { Location = new Point(12, by), Width = 440, Font = EdgeUi.Body };
        Controls.Add(_baseDomain);
        y = by + 30;
        _caseInsensitive = EdgeUi.Check(this, "Ignore case (regex)", ref y);

        _dest = EdgeUi.Combo(this, "Then:", ref y, Destinations.Select(d => d.Label).ToArray());

        int fy = y;
        _folder = EdgeUi.FolderField(this, "Folder (variables like %date%, %fromupn%, %subject% allowed):", ref fy,
            @"D:\Scans\%date%   or   \\server\share\Scans");
        _saveWhat = EdgeUi.Combo(this, "Save:", ref fy, "Attachments only", "Attachments and body text", "Whole email (.eml)");
        _noAttach = EdgeUi.Combo(this, "If there are no attachments:", ref fy, "Skip the email", "Save the whole email (.eml)");
        _perEmail = EdgeUi.Check(this, "Put each email in its own subfolder", ref fy);
        _template = EdgeUi.Text(this, "File name template (optional, e.g. %date%_%originalbasefilename%):", ref fy);
        _folderControls = Controls.Cast<Control>().Where(c => c.Top >= y && c.Top < fy).ToArray();

        _deliverTo = EdgeUi.Text(this, "Deliver to instead (smarthost relay only; optional):", ref fy);
        y = fy + 6;

        var vars = new Button { Text = "Variables…", Location = new Point(12, y), Width = 90, Font = EdgeUi.Body };
        vars.Click += (_, _) => new UI.Forms.VariablesHelpForm().ShowDialog(this);
        Controls.Add(vars);
        var (ok, _) = EdgeUi.OkCancel(this, y);
        ok.Click += OnOk;

        _mode.SelectedIndexChanged += (_, _) => UpdateVisibility();
        _dest.SelectedIndexChanged += (_, _) => UpdateVisibility();
        LoadRule();
    }

    private void LoadRule()
    {
        var r = Result;
        _enabled.Checked = r.Enabled;
        _mode.SelectedIndex = Math.Max(0, Array.FindIndex(Modes, m => m.Mode == r.Mode));
        _pattern.Text = r.Mode == MatchMode.DomainSuffix ? r.Suffix : r.Pattern;
        _baseDomain.Text = r.BaseDomain;
        _caseInsensitive.Checked = r.CaseInsensitive;
        _dest.SelectedIndex = Math.Max(0, Array.FindIndex(Destinations, d => d.Type == r.DestinationType));
        _folder.Text = r.FolderPath;
        _saveWhat.SelectedIndex = (int)(r.SaveWhat ?? SaveWhat.AttachmentsOnly);
        _noAttach.SelectedIndex = (int)(r.NoAttachmentBehavior ?? NoAttachmentBehavior.SaveAsEml);
        _perEmail.Checked = r.UsePerEmailSubfolder ?? false;
        _template.Text = r.FilenameTemplate ?? "";
        _deliverTo.Text = r.DeliverToOverride;
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        bool suffix = Modes[Math.Max(0, _mode.SelectedIndex)].Mode == MatchMode.DomainSuffix;
        _baseDomain.Enabled = _baseDomainLabel.Enabled = suffix;
        _caseInsensitive.Enabled = !suffix && Modes[Math.Max(0, _mode.SelectedIndex)].Mode != MatchMode.ExactTo;
        bool folder = Destinations[Math.Max(0, _dest.SelectedIndex)].Type == FileDestinationType.LocalFolder;
        foreach (var c in _folderControls) c.Enabled = folder;
        _deliverTo.Enabled = !folder;
    }

    private void OnOk(object? sender, EventArgs e)
    {
        var mode = Modes[_mode.SelectedIndex].Mode;
        var dest = Destinations[_dest.SelectedIndex].Type;
        var value = _pattern.Text.Trim();

        string? error = null;
        if (value.Length == 0 && mode != MatchMode.DomainSuffix) error = "Enter the value to match.";
        else if (mode is MatchMode.RegexTo or MatchMode.RegexFrom or MatchMode.RegexSubject)
        {
            try { _ = new System.Text.RegularExpressions.Regex(value); }
            catch (ArgumentException ex) { error = "The regex is not valid: " + ex.Message; }
        }
        if (error == null && dest == FileDestinationType.LocalFolder)
        {
            var f = _folder.Text.Trim().Replace('/', '\\');
            if (f.Length == 0) error = "Choose a folder.";
            else if (!Path.IsPathFullyQualified(f)) error = @"The folder must be a full path, e.g. D:\Scans or \\server\share\Scans.";
        }
        if (error != null)
        {
            MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        var r = Result;
        r.Enabled = _enabled.Checked;
        r.Mode = mode;
        r.Suffix = mode == MatchMode.DomainSuffix ? value : "";
        r.Pattern = mode == MatchMode.DomainSuffix ? "" : value;
        r.BaseDomain = mode == MatchMode.DomainSuffix ? _baseDomain.Text.Trim() : "";
        r.CaseInsensitive = _caseInsensitive.Checked;
        r.DestinationType = dest;
        r.FolderPath = _folder.Text.Trim();
        r.SaveWhat = (SaveWhat)_saveWhat.SelectedIndex;
        r.NoAttachmentBehavior = (NoAttachmentBehavior)_noAttach.SelectedIndex;
        r.UsePerEmailSubfolder = _perEmail.Checked;
        r.FilenameTemplate = string.IsNullOrWhiteSpace(_template.Text) ? null : _template.Text.Trim();
        r.DeliverToOverride = dest == FileDestinationType.EmailRelay ? _deliverTo.Text.Trim() : "";
    }

    private static RoutingRule Clone(RoutingRule r) =>
        System.Text.Json.JsonSerializer.Deserialize<RoutingRule>(System.Text.Json.JsonSerializer.Serialize(r))!;

    public static string Describe(RoutingRule r)
    {
        var match = r.Mode switch
        {
            MatchMode.ExactTo      => $"To = {r.Pattern}",
            MatchMode.DomainSuffix => $"To subdomain {r.Suffix}{(r.BaseDomain.Length > 0 ? "." + r.BaseDomain : "")}",
            MatchMode.RegexTo      => $"To ~ {r.Pattern}",
            MatchMode.RegexFrom    => $"From ~ {r.Pattern}",
            _                      => $"Subject ~ {r.Pattern}",
        };
        var dest = r.DestinationType == FileDestinationType.LocalFolder ? $"→ {r.FolderPath}" : "→ smarthost";
        return $"{match}  {dest}";
    }
}
