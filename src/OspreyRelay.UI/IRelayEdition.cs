using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Smtp;

namespace OspreyRelay.UI;

/// <summary>Where an edition sends email and stores files.</summary>
public sealed record RelayDelivery(IMailSender Sender, IFileStorer Storer);

/// <summary>One on/off switch on the Settings → Services tab.</summary>
public sealed record ServiceToggle(string Label, string Help, Func<RelayConfig, bool> Get, Action<RelayConfig, bool> Set);

/// <summary>
/// Everything that differs between Osprey Relay editions (M365, Workspace, Edge). The shared
/// shell — main window, settings, Windows Service host, relay connections — asks the edition
/// instead of hard-coding a product. Each edition's exe passes its implementation to
/// <see cref="RelayAppHost.Run"/>.
/// </summary>
public interface IRelayEdition
{
    /// <summary>Shown in the title bar, tray and service display name, e.g. "Osprey Relay Edge".</summary>
    string ProductName { get; }

    /// <summary>Identity for the service name, %ProgramData% folder and single-instance mutex,
    /// e.g. "OspreyRelayEdge". Never change it for a released edition.</summary>
    string ProductId { get; }

    string ServiceDescription { get; }

    Color StatusBarColor { get; }
    Color StatusTextColor { get; }

    /// <summary>Toolbar label for the setup button, e.g. "Configure App".</summary>
    string ConfigureButtonText { get; }

    /// <summary>Status-bar hint while the edition is not configured.</summary>
    string NotConfiguredHint { get; }

    bool IsConfigured(RelayConfig cfg);

    /// <summary>Short account detail for the status line, e.g. "Tenant: contoso.onmicrosoft.com".</summary>
    string StatusDetail(RelayConfig cfg);

    RelayDelivery CreateDelivery(ConfigManager config, RelayLogger logger);

    /// <summary>Runs the edition's setup UI. Returns true if settings were saved.</summary>
    bool ShowSetup(IWin32Window owner, ConfigManager config, RelayLogger logger);

    /// <summary>Opens the routing rules editor. Returns true if rules changed.</summary>
    bool ShowRoutingRules(IWin32Window owner, ConfigManager config, RelayLogger logger);

    /// <summary>Edits (or creates, when <paramref name="rule"/> is null) an FTP routing rule.
    /// Returns the result, or null if cancelled.</summary>
    FtpRoutingRule? EditFtpRule(IWin32Window owner, FtpRoutingRule? rule, ConfigManager config, RelayLogger logger);

    /// <summary>Destination switches for the Settings → Services tab.</summary>
    string ServicesSectionTitle { get; }
    IReadOnlyList<ServiceToggle> ServiceToggles { get; }
    string ServicesNote { get; }

    /// <summary>Where fax logs go beyond the local archive (M365: SharePoint libraries). Null = none.</summary>
    OspreyRelay.Fax.Logging.IFaxLog? CreateFaxLog(ConfigManager config, RelayLogger logger, RelayDelivery delivery) => null;

    /// <summary>True when the edition can log faxes to SharePoint (shows those settings on the Fax screen).</summary>
    bool SupportsSharePointFaxLog => false;

    /// <summary>Lets the user pick a document library for a fax log. Returns its drive id and a
    /// display name, or null if cancelled / not supported.</summary>
    (string DriveId, string Name)? PickFaxLibrary(IWin32Window owner, ConfigManager config, RelayLogger logger) => null;
}

/// <summary>The edition the running exe was started with. Set once by <see cref="RelayAppHost"/>.</summary>
public static class Edition
{
    private static IRelayEdition? _current;

    public static IRelayEdition Current =>
        _current ?? throw new InvalidOperationException("No edition set. Start through RelayAppHost.Run.");

    internal static void Set(IRelayEdition edition) => _current = edition;
}
