using Microsoft.Extensions.Hosting;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Ftp;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;

namespace OspreyRelay.UI.Service;

public class RelayHostedService : IHostedService
{
    private readonly ConfigManager _configManager;
    private readonly RelayLogger _logger;
    private readonly SmtpRelayServer _server;
    private readonly FtpRelayServer _ftpServer;
    private readonly MessageProcessor _processor;
    private readonly OspreyRelay.Fax.FaxService _fax;

    public RelayHostedService(ConfigManager configManager, RelayLogger logger)
    {
        _configManager = configManager;
        _logger = logger;

        // Load before building the senders: the Workspace sender reads its credentials in its
        // constructor, so an unloaded (blank) config would make the service fail on every start.
        _configManager.Load();

        var delivery    = Edition.Current.CreateDelivery(configManager, logger);
        var mailSender  = delivery.Sender;
        var fileStorer  = delivery.Storer;
        var routing     = new RoutingEngine(configManager);
        _processor      = new MessageProcessor(routing, mailSender, fileStorer, configManager, logger);
        _server         = new SmtpRelayServer(_processor, logger);
        _ftpServer      = new FtpRelayServer(configManager, fileStorer, logger);
        _fax            = new OspreyRelay.Fax.FaxService(configManager, logger, mailSender, fileStorer,
                              Edition.Current.CreateFaxLog(configManager, logger, delivery), Edition.Current.ProductName);
        _processor.Interceptor = _fax;   // email → fax (does nothing while fax is off)
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            return StartCore();
        }
        catch (Exception ex)
        {
            // Without this the reason only reaches the Windows event log, and the desktop app
            // (which reads relay.log) can show nothing but a service that will not stay up.
            _logger.Error("Service failed to start: " + DescribeStartupFailure(ex));
            throw;
        }
    }

    private string DescribeStartupFailure(Exception ex)
    {
        if (ex is System.Net.Sockets.SocketException socket)
        {
            var port = _configManager.Config.RelayPort;
            if (socket.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
                return $"SMTP port {port} is already in use by another program. Close the Osprey Relay desktop " +
                       "relay if it is running, or stop the other mail service, or change the port in Settings.";
            if (socket.SocketErrorCode == System.Net.Sockets.SocketError.AccessDenied)
                return $"Windows refused access to SMTP port {port} (it may be reserved or blocked). " +
                       "Choose a different port in Settings.";
        }
        return ex.Message;
    }

    private Task StartCore()
    {
        _processor.RefreshCredentials();

        var cfg = _configManager.Config;
        _logger.DebugMode = cfg.DebugMode;

        if (_configManager.RestoredFromBackup != null)
            _logger.Warning("config.json was damaged — restored the last good backup. " +
                            $"Damaged copy kept at {_configManager.RestoredFromBackup}");

        if (!Edition.Current.IsConfigured(cfg))
            throw new InvalidOperationException(
                $"{Edition.Current.ProductName} is not configured. Run the desktop app to complete setup first.");

        _server.Start(cfg.RelayPort, cfg.BindAddress, (long)cfg.MaxMessageSizeMb * 1024 * 1024,
            SmtpAuthOptions.FromConfig(cfg));

        if (cfg.FtpEnabled)
        {
            // A bad FTP setting (port in use, etc.) should not take the email relay down with it.
            try { _ftpServer.Start(cfg.FtpPort, cfg.FtpBindAddress); }
            catch (Exception ex) { _logger.Error($"FTP bridge failed to start: {ex.Message}"); }
        }

        // Same rule for fax: a SIP or gateway problem must not stop the email relay.
        if (cfg.Fax.Enabled)
        {
            try { _fax.StartAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger.Error($"Fax failed to start: {ex.Message}"); }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _server.Stop();
        _ftpServer.Stop();
        await _fax.StopAsync();
    }
}
