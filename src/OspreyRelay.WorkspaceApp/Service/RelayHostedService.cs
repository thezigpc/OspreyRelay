using Microsoft.Extensions.Hosting;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Ftp;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;
using OspreyRelay.Workspace.Google;

namespace OspreyRelay.WorkspaceApp.Service;

public class RelayHostedService : IHostedService
{
    private readonly ConfigManager _configManager;
    private readonly RelayLogger _logger;
    private readonly SmtpRelayServer _server;
    private readonly FtpRelayServer _ftpServer;
    private readonly MessageProcessor _processor;

    public RelayHostedService(ConfigManager configManager, RelayLogger logger)
    {
        _configManager = configManager;
        _logger = logger;

        // Load before building the senders: the Workspace sender reads its credentials in its
        // constructor, so an unloaded (blank) config would make the service fail on every start.
        _configManager.Load();

        var mailSender = new GmailMailSender(configManager, logger);
        var fileStorer = new GoogleDriveFileStorer(configManager, logger);
        var routing    = new RoutingEngine(configManager);
        _processor     = new MessageProcessor(routing, mailSender, fileStorer, configManager, logger);
        _server        = new SmtpRelayServer(_processor, logger);
        _ftpServer     = new FtpRelayServer(configManager, fileStorer, logger);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _processor.RefreshCredentials();

        var cfg = _configManager.Config;
        _logger.DebugMode = cfg.DebugMode;

        if (_configManager.RestoredFromBackup != null)
            _logger.Warning("config.json was damaged — restored the last good backup. " +
                            $"Damaged copy kept at {_configManager.RestoredFromBackup}");

        if (!cfg.IsWorkspaceConfigured)
            throw new InvalidOperationException(
                "Osprey Relay for Workspace is not configured. Run the desktop app to complete setup first.");

        _server.Start(cfg.RelayPort, cfg.BindAddress, (long)cfg.MaxMessageSizeMb * 1024 * 1024,
            SmtpAuthOptions.FromConfig(cfg));

        if (cfg.FtpEnabled)
        {
            // A bad FTP setting (port in use, etc.) should not take the email relay down with it.
            try { _ftpServer.Start(cfg.FtpPort, cfg.FtpBindAddress); }
            catch (Exception ex) { _logger.Error($"FTP bridge failed to start: {ex.Message}"); }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _server.Stop();
        _ftpServer.Stop();
        return Task.CompletedTask;
    }
}
