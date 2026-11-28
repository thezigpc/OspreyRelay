using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Workspace.Google;

namespace OspreyRelay.WorkspaceApp.Forms;

/// <summary>
/// One-time setup: upload service account JSON key and set the impersonation email.
/// Tests the credential by requesting an OAuth token before accepting.
/// </summary>
public class WorkspaceSetupForm : Form
{
    private readonly ConfigManager _configManager;
    private readonly RelayLogger   _logger;

    private TextBox  _txtKeyPath    = null!;
    private TextBox  _txtImpEmail   = null!;
    private Label    _lblStatus     = null!;
    private Button   _btnTest       = null!;
    private Button   _btnSave       = null!;

    public WorkspaceSetupForm(ConfigManager configManager, RelayLogger logger)
    {
        _configManager = configManager;
        _logger        = logger;
        InitializeComponent();
        LoadExisting();
    }

    private void InitializeComponent()
    {
        var cfg = _configManager.Config;
        bool needsDrive = cfg.EnableGoogleDrive;
        bool needsGmail = cfg.EnableGmailRelay;

        Text            = "Workspace Setup";
        ClientSize      = new Size(600, 520);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox     = false;
        StartPosition   = FormStartPosition.CenterParent;

        var panel = new Panel { Dock = DockStyle.Fill };
        int x = 18;
        int y = 16;
        int w = 558;

        // ── Instructions ──────────────────────────────────────────────────────
        var scopeLines = new List<string>();
        if (needsGmail) scopeLines.Add("       https://www.googleapis.com/auth/gmail.send");
        if (needsDrive) scopeLines.Add("       https://www.googleapis.com/auth/drive");
        if (!needsGmail && !needsDrive)
        {
            scopeLines.Add("       (no services enabled — configure Services in Settings first)");
        }

        string instructions =
            "Set up Osprey Relay for Workspace with a Google service account.\n\n" +
            "Step 1 — Google Cloud Console (console.cloud.google.com):\n" +
            "  a. Create or select a project, then go to IAM & Admin → Service Accounts.\n" +
            "  b. Create a service account. Note the numeric Client ID shown on its details page.\n" +
            "  c. Under Keys → Add Key, create a JSON key. Save the downloaded file on this server.\n" +
            "  d. Edit the service account and enable Domain-Wide Delegation.\n\n" +
            "Step 2 — Google Workspace Admin (admin.google.com):\n" +
            "  a. Go to Security → API Controls → Domain-wide Delegation → Add new.\n" +
            "  b. Enter the Client ID from Step 1b and add the OAuth scopes below:\n" +
            string.Join("\n", scopeLines);

        int instrHeight = 12 + instructions.Split('\n').Length * 17;
        panel.Controls.Add(new Label
        {
            Text      = instructions,
            Location  = new Point(x, y), AutoSize = false, Width = w, Height = instrHeight,
            Font      = new Font("Segoe UI", 9f), ForeColor = SystemColors.ControlText
        });
        y += instrHeight + 12;

        // ── Separator ─────────────────────────────────────────────────────────
        var sep = new Panel { Location = new Point(x, y), Size = new Size(w, 1), BackColor = Color.Silver };
        panel.Controls.Add(sep);
        y += 10;

        // ── Key file ──────────────────────────────────────────────────────────
        panel.Controls.Add(new Label
        {
            Text = "Service account JSON key file:", Location = new Point(x, y),
            AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        });
        y += 22;
        _txtKeyPath = new TextBox { Location = new Point(x, y), Width = 454, Font = new Font("Segoe UI", 9f) };
        var btnBrowse = new Button
        {
            Text = "Browse…", Location = new Point(x + 462, y - 2), Size = new Size(88, 28),
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = true
        };
        btnBrowse.Click += (_, _) => BrowseKeyFile();
        panel.Controls.AddRange(new Control[] { _txtKeyPath, btnBrowse });
        y += 32;
        panel.Controls.Add(new Label
        {
            Text = "Recommended location: %ProgramData%\\OspreyRelayWorkspace\\",
            Location = new Point(x, y), AutoSize = true,
            Font = new Font("Segoe UI", 8f), ForeColor = Color.DimGray
        });
        y += 26;

        // ── Impersonation email ───────────────────────────────────────────────
        panel.Controls.Add(new Label
        {
            Text = "Impersonation email:", Location = new Point(x, y),
            AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        });
        y += 22;
        _txtImpEmail = new TextBox
        {
            Location = new Point(x, y), Width = 380, Font = new Font("Segoe UI", 9f),
            PlaceholderText = "user@yourdomain.com"
        };
        panel.Controls.Add(_txtImpEmail);
        y += 32;

        string emailHint = needsGmail
            ? "Any active mailbox in your domain. Emails are delivered as the original sender; this account handles token acquisition."
            : "Any active mailbox in your domain. Used only for credential verification — no email is sent through this account.";
        panel.Controls.Add(new Label
        {
            Text = emailHint, Location = new Point(x, y), AutoSize = false, Width = w, Height = 32,
            Font = new Font("Segoe UI", 8f), ForeColor = Color.DimGray
        });
        y += 38;

        // ── Status ────────────────────────────────────────────────────────────
        _lblStatus = new Label
        {
            Location = new Point(x, y), AutoSize = false, Width = w, Height = 20,
            Font = new Font("Segoe UI", 9f), ForeColor = Color.DimGray
        };
        panel.Controls.Add(_lblStatus);
        y += 28;

        // ── Buttons ───────────────────────────────────────────────────────────
        _btnTest = new Button
        {
            Text = "Test Connection", Location = new Point(x, y), Size = new Size(140, 30),
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = true,
            Font = new Font("Segoe UI", 9f)
        };
        _btnSave = new Button
        {
            Text = "Save && Close", Location = new Point(x + 148, y), Size = new Size(120, 30),
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = true,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        var btnCancel = new Button
        {
            Text = "Cancel", Location = new Point(x + 276, y), Size = new Size(80, 30),
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = true
        };

        _btnTest.Click  += async (_, _) => await TestConnectionAsync();
        _btnSave.Click  += (_, _) => SaveAndClose();
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        panel.Controls.AddRange(new Control[] { _btnTest, _btnSave, btnCancel });

        Controls.Add(panel);
    }

    private void LoadExisting()
    {
        var cfg = _configManager.Config;
        _txtKeyPath.Text  = cfg.ServiceAccountKeyPath;
        _txtImpEmail.Text = cfg.ImpersonationEmail;
    }

    private void BrowseKeyFile()
    {
        var initial = string.IsNullOrWhiteSpace(_txtKeyPath.Text)
            ? _configManager.GetConfigDir()
            : Path.GetDirectoryName(_txtKeyPath.Text);
        using var picker = new PathPickerDialog("Select Service Account JSON Key", initial, folderOnly: false);
        if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedFile != null)
            _txtKeyPath.Text = picker.SelectedFile;
    }

    private async Task TestConnectionAsync()
    {
        var keyPath = _txtKeyPath.Text.Trim();
        var email   = _txtImpEmail.Text.Trim();

        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
        {
            SetStatus("Key file not found. Check the path.", Color.DarkOrange);
            return;
        }
        if (string.IsNullOrWhiteSpace(email))
        {
            SetStatus("Enter an impersonation email address.", Color.DarkOrange);
            return;
        }

        var cfg       = _configManager.Config;
        bool testDrive = cfg.EnableGoogleDrive;
        bool testGmail = cfg.EnableGmailRelay;

        if (!testDrive && !testGmail)
        {
            SetStatus("No services are enabled — enable Gmail or Google Drive in Settings → Services first.", Color.DarkOrange);
            return;
        }

        _btnTest.Enabled = false;
        SetStatus("Testing…", Color.DimGray);

        try
        {
            if (testDrive)
            {
                var cred  = WorkspaceCredentialProvider.ForDrive(keyPath, email);
                var token = await cred.UnderlyingCredential
                    .GetAccessTokenForRequestAsync(cancellationToken: CancellationToken.None);
                if (string.IsNullOrWhiteSpace(token))
                    throw new InvalidOperationException("Received empty Drive access token.");
            }

            if (testGmail)
            {
                var cred  = WorkspaceCredentialProvider.ForGmail(keyPath, email);
                var token = await cred.UnderlyingCredential
                    .GetAccessTokenForRequestAsync(cancellationToken: CancellationToken.None);
                if (string.IsNullOrWhiteSpace(token))
                    throw new InvalidOperationException("Received empty Gmail access token.");
            }

            var tested = string.Join(" + ", new[] { testDrive ? "Drive" : null, testGmail ? "Gmail" : null }
                .Where(s => s != null));
            SetStatus($"Connection successful — {tested} credentials valid.", Color.FromArgb(40, 140, 40));
            _logger.Success($"[Setup] Workspace credential test passed ({tested}) for {email}");
        }
        catch (Exception ex)
        {
            SetStatus($"Test failed: {ex.Message}", Color.DarkRed);
            _logger.Error($"[Setup] Credential test failed: {ex.Message}");
        }
        finally
        {
            _btnTest.Enabled = true;
        }
    }

    private void SaveAndClose()
    {
        var keyPath = _txtKeyPath.Text.Trim();
        var email   = _txtImpEmail.Text.Trim();

        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
        {
            SetStatus("Key file not found. Check the path.", Color.DarkOrange);
            return;
        }
        if (string.IsNullOrWhiteSpace(email))
        {
            SetStatus("Enter an impersonation email address.", Color.DarkOrange);
            return;
        }

        var cfg = _configManager.Config;
        cfg.ServiceAccountKeyPath = keyPath;
        cfg.ImpersonationEmail    = email;
        _configManager.Save(cfg);

        _logger.Info($"[Setup] Workspace credentials saved. Impersonation: {email}");
        DialogResult = DialogResult.OK;
        Close();
    }

    private void SetStatus(string text, Color color)
    {
        _lblStatus.Text      = text;
        _lblStatus.ForeColor = color;
    }
}
