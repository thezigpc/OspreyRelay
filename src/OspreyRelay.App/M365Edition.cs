using OspreyRelay.App.Forms;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.M365.Graph;
using OspreyRelay.UI;

namespace OspreyRelay.App;

/// <summary>Osprey Relay for M365: delivers through Microsoft Graph (Exchange Online, OneDrive, SharePoint).</summary>
public sealed class M365Edition : IRelayEdition
{
    public string ProductName => "Osprey Relay for M365";
    public string ProductId => "OspreyRelay365";
    public string ServiceDescription => "Routes SMTP email from local devices through Microsoft 365 via the Graph API.";

    public Color StatusBarColor => Color.FromArgb(30, 30, 60);
    public Color StatusTextColor => Color.FromArgb(180, 180, 200);
    public string ConfigureButtonText => "Configure App";
    public string NotConfiguredHint => "Not configured — click Configure App, then Settings";

    public bool IsConfigured(RelayConfig cfg) => cfg.IsConfigured;
    public string StatusDetail(RelayConfig cfg) => $"Tenant: {cfg.TenantId}";

    public RelayDelivery CreateDelivery(ConfigManager config, RelayLogger logger)
    {
        var sender = new GraphMailSender(config, logger);
        return new RelayDelivery(sender, new GraphFileStorer(config, sender, logger));
    }

    public bool ShowSetup(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var wizard = new SetupWizardForm(config, logger);
        return wizard.ShowDialog(owner) == DialogResult.OK;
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

    public bool SupportsSharePointFaxLog => true;

    public (string DriveId, string Name)? PickFaxLibrary(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var dlg = new LibraryPickerForm(config, logger);
        return dlg.ShowDialog(owner) == DialogResult.OK ? (dlg.DriveId, dlg.LibraryName) : null;
    }

    public OspreyRelay.Fax.Logging.IFaxLog? CreateFaxLog(ConfigManager config, RelayLogger logger, RelayDelivery delivery)
    {
        var fax = config.Config.Fax;
        if (!fax.InboundLog.Enabled && !fax.OutboundLog.Enabled) return null;
        return new SharePointFaxLog(config, delivery.Sender.GetAccessTokenAsync, logger);
    }

    public string ServicesSectionTitle => "Microsoft 365 Services";

    public IReadOnlyList<ServiceToggle> ServiceToggles { get; } = new ServiceToggle[]
    {
        new("Exchange Online email relay  (Mail.Send / Mail.ReadWrite permissions)",
            "Send and relay email via Exchange Online mailboxes.",
            c => c.EnableEmailRelay, (c, v) => c.EnableEmailRelay = v),
        new("OneDrive for Business file storage  (Files.ReadWrite.All permission)",
            "Route email attachments to individual users' OneDrive. Available in all M365 plans.",
            c => c.EnableOneDrive, (c, v) => c.EnableOneDrive = v),
        new("SharePoint file storage  (Sites.ReadWrite.All permission)",
            "Route to SharePoint document libraries. Requires M365 Business Standard or higher.",
            c => c.EnableSharePoint, (c, v) => c.EnableSharePoint = v),
    };

    public string ServicesNote =>
        "Note: After changing services, re-open the rule editor and routing forms to see the updated options.\n" +
        "Existing rules pointing to a disabled destination are preserved but cannot be selected for new rules.";
}
