using OspreyRelay.Core.Config;
using OspreyRelay.Core.Ftp;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;

namespace OspreyRelay.UI.Relay;

/// <summary>
/// Runs the SMTP relay server (and optionally the FTP bridge) inside the GUI process.
/// Used when no Windows Service is installed.
/// </summary>
public sealed class InProcessRelayConnection : IRelayConnection
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private SmtpRelayServer? _server;
    private FtpRelayServer?  _ftpServer;
    private OspreyRelay.Fax.FaxService? _fax;

    public bool IsRunning => _server?.IsRunning == true;

    // Log events are raised directly by the shared RelayLogger instance
    public event EventHandler<LogEntry> LogReceived
    {
        add    => _logger.LogReceived += value;
        remove => _logger.LogReceived -= value;
    }

    public InProcessRelayConnection(ConfigManager config, RelayLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    // Nothing to wire up for in-process mode — the logger is already shared
    public void Open()  { }
    public void Close() { }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_server?.IsRunning == true) return Task.CompletedTask;

        var cfg        = _config.Config;
        var delivery   = Edition.Current.CreateDelivery(_config, _logger);
        var mailSender = delivery.Sender;
        var fileStorer = delivery.Storer;
        var routing    = new RoutingEngine(_config);
        var processor  = new MessageProcessor(routing, mailSender, fileStorer, _config, _logger);

        _server = new SmtpRelayServer(processor, _logger);
        _server.Start(cfg.RelayPort, cfg.BindAddress, (long)cfg.MaxMessageSizeMb * 1024 * 1024,
            SmtpAuthOptions.FromConfig(cfg));

        if (cfg.FtpEnabled)
        {
            _ftpServer = new FtpRelayServer(_config, fileStorer, _logger);
            _ftpServer.Start(cfg.FtpPort, cfg.FtpBindAddress);
        }

        if (cfg.Fax.Enabled)
        {
            _fax = new OspreyRelay.Fax.FaxService(_config, _logger, mailSender, fileStorer,
                Edition.Current.CreateFaxLog(_config, _logger, delivery), Edition.Current.ProductName);
            // Set even if fax fails to start: fax mail then gets "try again later", never relayed as email.
            processor.Interceptor = _fax;
            try { _fax.StartAsync(ct).GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger.Error($"Fax failed to start: {ex.Message}"); }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _server?.Stop();
        _server = null;
        _ftpServer?.Stop();
        _ftpServer = null;
        if (_fax != null) await _fax.StopAsync();
        _fax = null;
    }

    public void Dispose()
    {
        _server?.Stop();
        _ftpServer?.Stop();
        // Off the UI thread, and never wait forever: closing the window must not hang.
        var fax = _fax;
        if (fax != null) try { Task.Run(() => fax.StopAsync()).Wait(TimeSpan.FromSeconds(15)); } catch { }
    }
}
