using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Smtp;
using OspreyRelay.Core.Storage;
using OspreyRelay.EdgeApp.Forms;
using OspreyRelay.UI;
using OspreyRelay.UI.Forms;

namespace OspreyRelay.EdgeApp;

/// <summary>
/// Osprey Relay Edge: on-premises, no cloud account. Email and FTP uploads go to local or network
/// folders, or out through a smarthost. Fax (T.38) is part of every edition; Edge is the natural
/// choice for fax-only sites.
/// </summary>
public sealed class EdgeEdition : IRelayEdition
{
    public string ProductName => "Osprey Relay Edge";
    public string ProductId => "OspreyRelayEdge";
    public string ServiceDescription => "Routes SMTP email and FTP uploads from local devices to folders and a smarthost.";

    public Color StatusBarColor => Color.FromArgb(45, 35, 20);
    public Color StatusTextColor => Color.FromArgb(215, 200, 175);
    public string ConfigureButtonText => "Settings…";
    public string NotConfiguredHint => "Ready — add routing rules, and a smarthost in Settings if email should be relayed";

    // Edge needs no cloud account: it can start with folder rules only.
    public bool IsConfigured(RelayConfig cfg) => true;

    public string StatusDetail(RelayConfig cfg) =>
        string.IsNullOrWhiteSpace(cfg.SmarthostHost) ? "No smarthost (folders only)" : $"Smarthost: {cfg.SmarthostHost}:{cfg.SmarthostPort}";

    public RelayDelivery CreateDelivery(ConfigManager config, RelayLogger logger) =>
        new(new SmarthostMailSender(config, logger), new LocalFileStorer(config, logger));

    public bool ShowSetup(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var form = new RelaySettingsForm(config);
        return form.ShowDialog(owner) == DialogResult.OK;
    }

    public bool ShowRoutingRules(IWin32Window owner, ConfigManager config, RelayLogger logger)
    {
        using var form = new EdgeRulesForm(config);
        return form.ShowDialog(owner) == DialogResult.OK;
    }

    public FtpRoutingRule? EditFtpRule(IWin32Window owner, FtpRoutingRule? rule, ConfigManager config, RelayLogger logger)
    {
        using var dlg = new EdgeFtpRuleEditorForm(rule);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Result : null;
    }

    public string ServicesSectionTitle => "Edge";
    public IReadOnlyList<ServiceToggle> ServiceToggles { get; } = Array.Empty<ServiceToggle>();
    public string ServicesNote =>
        "Edge has no cloud services to switch. It saves to local and network folders, and relays email\n" +
        "through the smarthost on the General tab.";
}
