using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.UI;
using OspreyRelay.Workspace.Google;
using OspreyRelay.WorkspaceApp.Forms;

namespace OspreyRelay.WorkspaceApp;

/// <summary>Osprey Relay for Workspace: delivers through Gmail and Google Drive (domain-wide delegation).</summary>
public sealed class WorkspaceEdition : IRelayEdition
{
    public string ProductName => "Osprey Relay for Workspace";
    public string ProductId => "OspreyRelayWorkspace";
    public string ServiceDescription => "Routes SMTP email from local devices through Google Workspace via the Gmail API.";

    public Color StatusBarColor => Color.FromArgb(20, 50, 30);
    public Color StatusTextColor => Color.FromArgb(180, 200, 180);
    public string ConfigureButtonText => "Configure…";
    public string NotConfiguredHint => "Not configured — click Configure to upload your service account key";

    public bool IsConfigured(RelayConfig cfg) => cfg.IsWorkspaceConfigured;
    public string StatusDetail(RelayConfig cfg) => $"Impersonating: {cfg.ImpersonationEmail}";

    public RelayDelivery CreateDelivery(ConfigManager config, RelayLogger logger) =>
        new(new GmailMailSender(config, logger), new GoogleDriveFileStorer(config, logger));

    public bool ShowSetup(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var form = new WorkspaceSetupForm(config, logger);
        return form.ShowDialog(owner) == DialogResult.OK;
    }

    public bool ShowRoutingRules(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var form = new FileRoutingRulesForm(config, logger);
        return form.ShowDialog(owner) == DialogResult.OK;
    }

    public FtpRoutingRule? EditFtpRule(IWin32Window owner, FtpRoutingRule? rule, ConfigManager config, RelayLogger logger)
    {
        using var dlg = new FtpRuleEditorForm(rule, config, logger);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Result : null;
    }

    public string ServicesSectionTitle => "Google Workspace Services";

    public IReadOnlyList<ServiceToggle> ServiceToggles { get; } = new ServiceToggle[]
    {
        new("Gmail email relay  (gmail.send scope)",
            "Send and relay email via Gmail API using domain-wide delegation.",
            c => c.EnableGmailRelay, (c, v) => c.EnableGmailRelay = v),
        new("Google Drive file storage  (drive scope)",
            "Route email attachments to Google Drive — My Drive or a Shared Drive.",
            c => c.EnableGoogleDrive, (c, v) => c.EnableGoogleDrive = v),
    };

    public string ServicesNote =>
        "Note: The service account key's granted DWD scopes must match the services enabled here.\n" +
        "After changing services, re-open the rule editor and routing forms to see the updated options.";
}
