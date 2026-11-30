using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.M365.Graph;

namespace OspreyRelay.App.Forms;

/// <summary>Picks a SharePoint document library (by site URL) — used for the fax logs.</summary>
public sealed class LibraryPickerForm : Form
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly TextBox _siteUrl;
    private readonly ComboBox _library;
    private readonly Button _resolve, _ok;
    private List<(string Name, string DriveId)> _libraries = new();
    private string _siteName = "";

    public string DriveId { get; private set; } = "";
    public string LibraryName { get; private set; } = "";

    public LibraryPickerForm(ConfigManager config, RelayLogger logger)
    {
        _config = config;
        _logger = logger;
        Text = "Choose a SharePoint library";
        Size = new Size(560, 230);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9);

        Controls.Add(new Label { Text = "Site URL (e.g. https://contoso.sharepoint.com/sites/Fax):", Location = new Point(12, 12), AutoSize = true });
        _siteUrl = new TextBox { Location = new Point(12, 32), Width = 420 };
        _resolve = new Button { Text = "Load", Location = new Point(440, 31), Width = 90 };
        _resolve.Click += async (_, _) => await LoadAsync();
        Controls.Add(new Label { Text = "Library:", Location = new Point(12, 68), AutoSize = true });
        _library = new ComboBox { Location = new Point(12, 88), Width = 420, DropDownStyle = ComboBoxStyle.DropDownList };

        _ok = new Button { Text = "OK", Location = new Point(360, 140), Width = 80, Enabled = false };
        var cancel = new Button { Text = "Cancel", Location = new Point(450, 140), Width = 80, DialogResult = DialogResult.Cancel };
        _library.SelectedIndexChanged += (_, _) => _ok.Enabled = _library.SelectedIndex >= 0;
        _ok.Click += (_, _) =>
        {
            var lib = _libraries[_library.SelectedIndex];
            DriveId = lib.DriveId;
            LibraryName = string.IsNullOrEmpty(_siteName) ? lib.Name : $"{_siteName} / {lib.Name}";
            DialogResult = DialogResult.OK;
        };
        Controls.AddRange(new Control[] { _siteUrl, _resolve, _library, _ok, cancel });
        AcceptButton = _resolve;
        CancelButton = cancel;
    }

    private async Task LoadAsync()
    {
        var url = _siteUrl.Text.Trim();
        if (url.Length == 0) return;
        _resolve.Enabled = false;
        Cursor = Cursors.WaitCursor;
        try
        {
            var sender = new GraphMailSender(_config, _logger);
            var storer = new GraphFileStorer(_config, sender, _logger);
            var siteId = await storer.ResolveSiteIdAsync(url, default);
            _siteName = url.TrimEnd('/').Split('/').Last();
            _libraries = await storer.GetLibrariesAsync(siteId, default);
            _library.Items.Clear();
            foreach (var (name, _) in _libraries) _library.Items.Add(name);
            if (_library.Items.Count > 0) _library.SelectedIndex = 0;
            AcceptButton = _ok;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not load the site:\n{ex.Message}", "SharePoint", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _resolve.Enabled = true;
            Cursor = Cursors.Default;
        }
    }
}
