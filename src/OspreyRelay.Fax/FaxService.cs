using MimeKit;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;
using OspreyRelay.Core.Storage;
using OspreyRelay.Fax.Logging;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Outbound;
using OspreyRelay.Fax.Queue;
using OspreyRelay.Fax.Rendering;
using OspreyRelay.Fax.Routing;
using OspreyRelay.Fax.Transport;

namespace OspreyRelay.Fax;

/// <summary>
/// Runs the fax module inside the relay (service or in-app): starts the SIP/T.38 transport when
/// fax is enabled and delivers every received fax according to the inbound rules. A fax is never
/// dropped: if no rule matches, or every destination fails, it is saved to the unrouted folder.
/// </summary>
public sealed class FaxService : IAsyncDisposable, IMessageInterceptor
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly IMailSender _mail;
    private readonly IFileStorer _files;
    private readonly IFaxLog? _log;
    private IFaxTransport? _transport;
    private Web.FaxWebPortal? _portal;
    private readonly string _productName;

    /// <summary>Local history of received faxes (for the web portal).</summary>
    public FaxArchive Archive { get; }

    public FaxService(ConfigManager config, RelayLogger logger, IMailSender mail, IFileStorer files, IFaxLog? log = null,
                      string productName = "Osprey Relay")
    {
        _config = config;
        _logger = logger;
        _mail = mail;
        _files = files;
        _log = log;
        _productName = productName;
        Archive = new FaxArchive(Path.Combine(Path.GetDirectoryName(config.GetLogPath())!, "fax", "archive"));
    }

    public bool Running => _transport != null;

    /// <summary>The outbound queue (null until fax has started).</summary>
    public FaxQueue? Queue => _queue;
    private FaxQueue? _queue;
    private FaxEmailIntake? _intake;

    public async Task StartAsync(CancellationToken ct)
    {
        var fax = _config.Config.Fax;
        if (!fax.Enabled) return;

        var work = Path.Combine(Path.GetDirectoryName(_config.GetLogPath())!, "fax");
        var transport = new SipFaxTransport(fax, _logger, work);
        transport.FaxReceived += DeliverAsync;
        await transport.StartAsync(ct);
        _transport = transport;

        // Outbound: queue (persisted), email intake, receipts, outbound log.
        var receipts = new FaxReceipts(_config, _logger, _mail, _productName);
        var queue = new FaxQueue(_config, _logger, work, (job, token) => SendAttemptAsync(job, token));
        queue.JobChanged += LogOutboundAsync;
        queue.BatchCompleted += receipts.SendBatchAsync;
        queue.Start();
        queue.PruneSent(fax.Portal.RetentionDays);
        _queue = queue;
        var renderer = new FaxRenderer();
        _intake = new FaxEmailIntake(_config, _logger, renderer, queue, receipts);

        // The portal is optional; a problem with it is logged and never stops faxing.
        if (fax.Portal.Enabled)
        {
            try
            {
                var submitter = new FaxSubmitter(_config, _logger, renderer, queue);
                var portal = new Web.FaxWebPortal(fax.Portal, Archive, _logger, _productName, _config, queue, submitter);
                portal.Start();
                _portal = portal;
            }
            catch (Exception ex) { _logger.Error($"Fax portal failed to start: {ex.Message}"); }
        }
    }

    public async Task StopAsync()
    {
        if (_portal != null) { await _portal.DisposeAsync(); _portal = null; }
        _intake = null;
        if (_queue != null) { await _queue.StopAsync(); _queue = null; }
        if (_transport == null) return;
        await _transport.StopAsync(CancellationToken.None);
        await _transport.DisposeAsync();
        _transport = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    // ── Outbound ─────────────────────────────────────────────────────────────

    /// <summary>Email → fax: takes mail addressed to fax recipients before the routing rules.</summary>
    public async Task<MessageProcessor.ProcessResult?> InterceptAsync(ReceivedEmail email, CancellationToken ct)
    {
        var cfg = _config.Config.Fax;
        if (!cfg.Enabled || !email.EnvelopeTo.Any(r => FaxEmailIntake.IsFaxRecipient(r, cfg))) return null;
        if (_intake == null)
            return MessageProcessor.ProcessResult.TempFail("Fax is not running on this relay right now. Try again later.");
        return await _intake.HandleAsync(email, ct);
    }

    /// <summary>Queues a fax that is already rendered (web portal, SharePoint outbox, tests).</summary>
    public async Task EnqueueAsync(IReadOnlyList<FaxJob> jobs)
    {
        if (_queue == null) throw new InvalidOperationException("Fax is not running.");
        await _queue.EnqueueAsync(jobs);
    }

    private Task<FaxResult> SendAttemptAsync(FaxJob job, CancellationToken ct) =>
        _transport is { } t ? t.SendAsync(job, ct) : throw new InvalidOperationException("The fax line is not running.");

    // One log write at a time, so a job's first row is created once even if its call starts quickly.
    private readonly SemaphoreSlim _logLock = new(1, 1);

    private async Task LogOutboundAsync(FaxJob job)
    {
        if (_log == null) return;
        await _logLock.WaitAsync();
        try { await LogOutboundCoreAsync(job); }
        finally { _logLock.Release(); }
    }

    private async Task LogOutboundCoreAsync(FaxJob job)
    {
        var hadRow = job.LogItemId != null;
        byte[]? pdf = null;
        if (!hadRow)
        {
            try { pdf = FaxImaging.TiffToPdf(job.Document.Tiff, $"Fax to {job.Destination}"); } catch { }
        }
        await _log!.LogOutboundAsync(job, pdf, CancellationToken.None);
        if (!hadRow && job.LogItemId != null) _queue?.Save(job);
    }

    /// <summary>Delivers one received fax. Public so tests and a future "re-deliver" button can call it.</summary>
    public async Task<List<string>> DeliverAsync(InboundFax fax)
    {
        var cfg = _config.Config;
        var from = fax.CallerNumber ?? fax.RemoteStationId ?? "unknown";
        var results = new List<string>();
        var pdf = FaxImaging.TiffToPdf(fax.Document.Tiff, $"Fax from {from}");
        var fileName = FaxLogFields.InboundFileName(fax, ".pdf");

        _logger.Info($"Fax received: {fax.Document.PageCount} page(s) from {from}" +
                     $"{(fax.CallerName is { Length: > 0 } n ? $" ({n})" : "")} on {fax.LineName ?? "?"} " +
                     $"to {fax.CalledUser ?? fax.CalledNumber ?? "?"}{(fax.Partial ? " — INCOMPLETE" : "")}");

        var rule = InboundFaxRouter.Match(fax, cfg.Fax.InboundRules);
        if (rule == null)
        {
            _logger.Warning($"Fax: no inbound rule matches called user '{fax.CalledUser}' / number '{fax.CalledNumber}' " +
                            $"on gateway '{fax.LineName}'. Saved to the unrouted folder.");
            var unroutedPath = SaveUnrouted(fileName, pdf);
            results.Add("unrouted: " + unroutedPath);
            SafeArchive(fax, pdf, null, new() { new FaxDelivery("unrouted", unroutedPath, true) });
            await LogAsync(fax, pdf);
            return results;
        }

        int ok = 0;
        var deliveries = new List<FaxDelivery>();
        async Task Try(string what, Func<Task<string>> action)
        {
            try { var target = await action(); results.Add($"{what}: {target}"); deliveries.Add(new FaxDelivery(what, target, true)); ok++; }
            catch (Exception ex)
            {
                results.Add($"{what}: FAILED — {ex.Message}");
                deliveries.Add(new FaxDelivery(what, "", false, ex.Message));
                _logger.Error($"Fax from {from} → {what} failed: {ex.Message}");
            }
        }

        var vars = new PathVariableContext
        {
            Date = fax.ReceivedUtc.ToLocalTime().ToString("yyyy-MM-dd"),
            DateTime = fax.ReceivedUtc.ToLocalTime().ToString("yyyy-MM-dd_HHmmss"),
            From = from, To = fax.CalledUser ?? fax.CalledNumber ?? "", Subject = $"Fax from {from}",
        };

        if (!string.IsNullOrWhiteSpace(rule.SaveFolder))
            await Try("folder", () => SaveToFolder(rule.SaveFolder, vars, fileName, pdf));
        if (rule.DestinationType == FileDestinationType.LocalFolder && !string.IsNullOrWhiteSpace(rule.FolderPath))
            await Try("folder", () => SaveToFolder(rule.FolderPath, vars, fileName, pdf));
        if (!string.IsNullOrWhiteSpace(rule.PrinterName))
            await Try("printer", () => { FaxImaging.Print(fax.Document.Tiff, rule.PrinterName, fileName); return Task.FromResult(rule.PrinterName); });
        if (rule.DestinationType == FileDestinationType.EmailRelay && !string.IsNullOrWhiteSpace(rule.EmailTo))
            await Try("email", () => EmailAsync(fax, rule.EmailTo, from, fileName, pdf));
        if (rule.DestinationType is FileDestinationType.OneDrive or FileDestinationType.SharePoint or FileDestinationType.GoogleDrive)
            await Try(rule.DestinationType.ToString(), async () =>
            {
                var decision = new FtpRouteDecision
                {
                    DestinationType = rule.DestinationType,
                    OneDriveUser = string.IsNullOrWhiteSpace(rule.OneDriveUser) ? null : rule.OneDriveUser,
                    DriveId = string.IsNullOrWhiteSpace(rule.LibraryDriveId) ? null : rule.LibraryDriveId,
                    FolderPath = string.IsNullOrWhiteSpace(rule.FolderPath) ? "/Faxes" : rule.FolderPath,
                    FilenameTemplate = string.IsNullOrWhiteSpace(rule.FilenameTemplate) ? null : rule.FilenameTemplate,
                    MatchSource = $"fax:{rule.Name}",
                };
                await _files.StoreRawFileAsync(fileName, pdf, decision, vars, CancellationToken.None);
                return decision.FolderPath + "/" + fileName;
            });

        if (ok == 0)
        {
            var where = SaveUnrouted(fileName, pdf);
            results.Add("unrouted: " + where);
            deliveries.Add(new FaxDelivery("unrouted", where, true));
            _logger.Warning($"Fax from {from}: rule '{rule.Name}' delivered nowhere; saved to {where}.");
        }
        else
            _logger.Success($"Fax from {from} delivered by rule '{rule.Name}': {string.Join("; ", results)}");

        SafeArchive(fax, pdf, rule.Name, deliveries);
        await LogAsync(fax, pdf);
        return results;
    }

    private Task<string> SaveToFolder(string template, PathVariableContext vars, string fileName, byte[] pdf)
    {
        var folder = LocalFileStorer.ResolveFolder(template, LocalFileStorer.ResolveLocal(template, vars, " "));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, EmailFilePlan.SafeName(fileName));
        for (int i = 1; File.Exists(path); i++)
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(fileName)} ({i}).pdf");
        File.WriteAllBytes(path + ".partial", pdf);
        File.Move(path + ".partial", path);
        return Task.FromResult(path);
    }

    private async Task<string> EmailAsync(InboundFax fax, string to, string from, string fileName, byte[] pdf)
    {
        var cfg = _config.Config;
        var sender = string.IsNullOrWhiteSpace(cfg.FallbackSenderEmail) ? "fax@osprey-relay.local" : cfg.FallbackSenderEmail;
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress("Fax", sender));
        foreach (var addr in to.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            msg.To.Add(MailboxAddress.Parse(addr));
        msg.Subject = $"Fax from {(fax.CallerName is { Length: > 0 } n ? $"{n} " : "")}{from} ({fax.Document.PageCount} page{(fax.Document.PageCount == 1 ? "" : "s")})";
        var body = new BodyBuilder
        {
            TextBody = $"Fax received {fax.ReceivedUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n" +
                       $"From: {from}{(fax.CallerName is { Length: > 0 } c ? $" ({c})" : "")}\n" +
                       $"Station ID: {fax.RemoteStationId ?? "-"}\n" +
                       $"To: {fax.CalledUser ?? fax.CalledNumber ?? "-"} via {fax.LineName ?? "-"}\n" +
                       $"Pages: {fax.Document.PageCount}{(fax.Partial ? "  (INCOMPLETE — the call ended early)" : "")}\n"
        };
        body.Attachments.Add(fileName, pdf, new ContentType("application", "pdf"));
        msg.Body = body.ToMessageBody();

        using var ms = new MemoryStream();
        await msg.WriteToAsync(ms);
        var email = new ReceivedEmail { EnvelopeFrom = sender, EnvelopeTo = msg.To.Mailboxes.Select(m => m.Address).ToList(), RawData = ms.ToArray() };
        await _mail.SendAsync(email, new RouteDecision { Type = FileDestinationType.EmailRelay, MatchSource = "fax" }, CancellationToken.None);
        return to;
    }

    private string SaveUnrouted(string fileName, byte[] pdf)
    {
        var dir = Path.Combine(_config.GetUnroutedDir(_config.Config.UnroutedLocalPath), "Fax");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, EmailFilePlan.SafeName(fileName));
        for (int i = 1; File.Exists(path); i++) path = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(fileName)} ({i}).pdf");
        File.WriteAllBytes(path, pdf);
        return path;
    }

    private void SafeArchive(InboundFax fax, byte[] pdf, string? rule, List<FaxDelivery> deliveries)
    {
        try
        {
            Archive.Add(fax, pdf, rule, deliveries);
            Archive.Prune(_config.Config.Fax.Portal.RetentionDays);
        }
        catch (Exception ex) { _logger.Warning($"Fax archive: {ex.Message}"); }
    }

    private async Task LogAsync(InboundFax fax, byte[] pdf)
    {
        if (_log == null) return;
        try { await _log.LogInboundAsync(fax, pdf, CancellationToken.None); }
        catch (Exception ex) { _logger.Warning($"Fax log: {ex.Message}"); }
    }
}
