using System.Text.Json;
using MimeKit;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;

namespace OspreyRelay.Core.Smtp;

/// <summary>
/// Dispatches a received email based on the RoutingEngine decision.
/// Handles unrouted fallback (local folder, OneDrive redirect, email-as-attachment).
/// SmtpSession calls ProcessAsync() and translates the result to SMTP reply codes.
/// </summary>
public class MessageProcessor
{
    private readonly RoutingEngine _routing;
    private readonly IMailSender _mailSender;
    private readonly IFileStorer _fileStorer;
    private readonly Storage.LocalFileStorer _localStorer;
    private readonly ConfigManager _configManager;
    private readonly RelayLogger _logger;

    public MessageProcessor(
        RoutingEngine routing,
        IMailSender mailSender,
        IFileStorer fileStorer,
        ConfigManager configManager,
        RelayLogger logger)
    {
        _routing      = routing;
        _mailSender   = mailSender;
        _fileStorer   = fileStorer;
        _localStorer  = new Storage.LocalFileStorer(configManager, logger);
        _configManager = configManager;
        _logger       = logger;
    }

    public void RefreshCredentials() => _mailSender.RefreshClient();

    // ── Result ────────────────────────────────────────────────────────────────

    public record ProcessResult(bool Success, string SmtpCode, string SmtpMessage)
    {
        public static ProcessResult Ok(string msg = "Message accepted for delivery") =>
            new(true, "250", msg);

        public static ProcessResult TempFail(string msg) =>
            new(false, "421", msg);

        public static ProcessResult PermFail(string msg) =>
            new(false, "550", msg);
    }

    // ── Dispatch ──────────────────────────────────────────────────────────────

    /// <summary>Optional first handler (the fax module). Set once the relay starts.</summary>
    public IMessageInterceptor? Interceptor { get; set; }

    public async Task<ProcessResult> ProcessAsync(ReceivedEmail email, CancellationToken ct)
    {
        if (Interceptor is { } interceptor)
        {
            ProcessResult? handled;
            try { handled = await interceptor.InterceptAsync(email, ct); }
            catch (Exception ex)
            {
                // Never relay a fax request as ordinary mail by accident: fail it so the sender knows.
                _logger.Error($"Fax intake error for {email.EnvelopeFrom}: {ex.Message}");
                return ProcessResult.TempFail("Fax request could not be processed: " + ex.Message);
            }
            if (handled != null) return handled;
            if (email.EnvelopeTo.Count == 0) return ProcessResult.Ok();
        }

        RouteDecision decision;
        try
        {
            decision = _routing.Resolve(email);
            _logger.Info($"Route: [{decision.MatchSource}] from={email.EnvelopeFrom} " +
                         $"to={string.Join(",", email.EnvelopeTo)}");
        }
        catch (Exception ex)
        {
            _logger.Error($"Routing error: {ex.Message}");
            await HandleUnroutedAsync(email, $"Routing error: {ex.Message}", ct);
            return ProcessResult.Ok("Message accepted (routing error — saved to unrouted)");
        }

        if (decision.IsReject)
        {
            _logger.Warning(
                $"Rejected: no route for {string.Join(",", email.EnvelopeTo)}");
            return ProcessResult.PermFail(
                "No route configured for this recipient. Message not accepted.");
        }

        try
        {
            if (decision.IsUnrouted)
            {
                await HandleUnroutedAsync(email, "No matching rule", ct);
                return ProcessResult.Ok("Message accepted (unrouted — saved for recovery)");
            }

            switch (decision.Type)
            {
                case FileDestinationType.EmailRelay:
                    var smarthostCfg = _configManager.Config;
                    try
                    {
                        await _mailSender.SendAsync(email, decision, ct);
                    }
                    catch (TransientGraphException ex) when (smarthostCfg.SmarthostEnabled
                        && !string.IsNullOrWhiteSpace(smarthostCfg.SmarthostHost))
                    {
                        _logger.Warning($"Graph unavailable: {ex.Message} — attempting smarthost failover ({smarthostCfg.SmarthostHost})");
                        await new SmtpSmarthostSender(_configManager, _logger).SendAsync(email, ct);
                        _logger.Success($"Smarthost failover succeeded for {string.Join(",", email.EnvelopeTo)}");
                    }
                    break;

                case FileDestinationType.SmarthostRelay:
                    var globalCfg = _configManager.Config;
                    var shCfg = decision.SmarthostOverride ?? new SmarthostConfig(
                        globalCfg.SmarthostHost, globalCfg.SmarthostPort, globalCfg.SmarthostTls,
                        globalCfg.SmarthostUsername, globalCfg.SmarthostPassword,
                        globalCfg.SmarthostUseOriginalFrom, globalCfg.FallbackSenderEmail);

                    if (string.IsNullOrWhiteSpace(shCfg.Host))
                        throw new InvalidOperationException(
                            "Smarthost route matched but no host is configured. " +
                            "Set a host on the rule or configure the global smarthost in Settings.");

                    await new SmtpSmarthostSender(_configManager, _logger).SendAsync(
                        email, shCfg, ct,
                        deliveryToAddress: decision.DeliveryToAddress,
                        rewriteToHeader:   decision.RewriteToHeader);
                    var effectiveTo = decision.DeliveryToAddress ?? string.Join(",", email.EnvelopeTo);
                    _logger.Success($"Smarthost relay: {email.EnvelopeFrom} → {effectiveTo} via {shCfg.Host}:{shCfg.Port}");
                    break;

                case FileDestinationType.OneDrive:
                case FileDestinationType.SharePoint:
                case FileDestinationType.GoogleDrive:
                    await _fileStorer.StoreAsync(email, decision, ct);
                    break;

                case FileDestinationType.LocalFolder:
                    // Local and network folders work the same in every edition.
                    await _localStorer.StoreAsync(email, decision, ct);
                    break;

                default:
                    // Never accept a message and then drop it silently.
                    throw new InvalidOperationException($"Unsupported destination '{decision.Type}'.");
            }

            return ProcessResult.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error($"Processing failed ({decision.MatchSource}): {ex.Message}");
            await HandleUnroutedAsync(email, ex.Message, ct);
            return ProcessResult.Ok("Message accepted (processing failed — saved to unrouted)");
        }
    }

    // ── Unrouted handling ─────────────────────────────────────────────────────

    private async Task HandleUnroutedAsync(
        ReceivedEmail email, string reason, CancellationToken ct)
    {
        var cfg = _configManager.Config;

        // Always save locally first — safety net
        var localPath = SaveLocalUnrouted(email, reason);

        // Optional additional action
        if (cfg.UnroutedAction == UnroutedAction.OneDriveRedirect
            && !string.IsNullOrWhiteSpace(cfg.UnroutedOneDriveUser))
        {
            try
            {
                var decision = new RouteDecision
                {
                    Type                 = FileDestinationType.OneDrive,
                    OneDriveUser         = cfg.UnroutedOneDriveUser,
                    FolderPath           = cfg.UnroutedOneDrivePath,
                    SaveWhat             = SaveWhat.FullEml,
                    NoAttachmentBehavior = NoAttachmentBehavior.SaveAsEml,
                    SubjectDelimiter     = cfg.DefaultSubjectDelimiter,
                    MatchSource          = "UnroutedRedirect:OneDrive"
                };
                await _fileStorer.StoreAsync(email, decision, ct);
                _logger.Info($"Unrouted email also uploaded to OneDrive: {cfg.UnroutedOneDriveUser}");
            }
            catch (Exception ex)
            {
                _logger.Warning($"Unrouted OneDrive redirect failed (local copy kept): {ex.Message}");
            }
        }
        else if (cfg.UnroutedAction == UnroutedAction.SharePointRedirect
            && !string.IsNullOrWhiteSpace(cfg.UnroutedSharePointDriveId))
        {
            try
            {
                var decision = new RouteDecision
                {
                    Type                 = FileDestinationType.SharePoint,
                    DriveId              = cfg.UnroutedSharePointDriveId,
                    FolderPath           = cfg.UnroutedSharePointFolderPath,
                    SaveWhat             = SaveWhat.FullEml,
                    NoAttachmentBehavior = NoAttachmentBehavior.SaveAsEml,
                    SubjectDelimiter     = cfg.DefaultSubjectDelimiter,
                    MatchSource          = "UnroutedRedirect:SharePoint"
                };
                await _fileStorer.StoreAsync(email, decision, ct);
                _logger.Info($"Unrouted email also uploaded to SharePoint: {cfg.UnroutedSharePointSiteUrl}");
            }
            catch (Exception ex)
            {
                _logger.Warning($"Unrouted SharePoint redirect failed (local copy kept): {ex.Message}");
            }
        }
        else if (cfg.UnroutedAction == UnroutedAction.EmailAsAttachment
            && !string.IsNullOrWhiteSpace(cfg.UnroutedAlertEmail))
        {
            try
            {
                await SendUnroutedEmailAsync(email, cfg.UnroutedAlertEmail, reason, ct);
                _logger.Info($"Unrouted email forwarded as attachment to {cfg.UnroutedAlertEmail}");
            }
            catch (Exception ex)
            {
                _logger.Warning($"Unrouted email forward failed (local copy kept): {ex.Message}");
            }
        }

        // Alert email (independent of action)
        if (!string.IsNullOrWhiteSpace(cfg.UnroutedAlertEmail)
            && cfg.UnroutedAction != UnroutedAction.EmailAsAttachment)
        {
            try { await SendAlertEmailAsync(email, cfg.UnroutedAlertEmail, reason, localPath, ct); }
            catch (Exception ex)
            {
                _logger.Warning($"Alert email failed: {ex.Message}");
            }
        }
    }

    private string SaveLocalUnrouted(ReceivedEmail email, string reason)
    {
        try
        {
            var dir = _configManager.GetUnroutedDir(_configManager.Config.UnroutedLocalPath);
            Directory.CreateDirectory(dir);

            // The random suffix keeps two messages received in the same millisecond from overwriting each other.
            var stamp = $"{email.ReceivedAt:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}";
            var emlPath = Path.Combine(dir, $"{stamp}.eml");
            File.WriteAllBytes(emlPath, email.RawData);

            var meta = new
            {
                ReceivedAt = email.ReceivedAt,
                EnvelopeFrom = email.EnvelopeFrom,
                EnvelopeTo = email.EnvelopeTo,
                Reason = reason
            };
            File.WriteAllText(
                Path.Combine(dir, $"{stamp}.json"),
                JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

            _logger.Warning($"Unrouted email saved to: {emlPath} — reason: {reason}");

            PurgeExpiredUnrouted(dir);
            return emlPath;
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to save unrouted email locally: {ex.Message}");
            return "";
        }
    }

    private void PurgeExpiredUnrouted(string dir)
    {
        var cfg = _configManager.Config;
        if (cfg.UnroutedLocalRetentionDays <= 0) return;

        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-cfg.UnroutedLocalRetentionDays);
            int deleted = 0;

            foreach (var eml in Directory.GetFiles(dir, "*.eml"))
            {
                if (File.GetCreationTimeUtc(eml) < cutoff)
                {
                    File.Delete(eml);
                    var json = Path.ChangeExtension(eml, ".json");
                    if (File.Exists(json)) File.Delete(json);
                    deleted++;
                }
            }

            if (deleted > 0)
                _logger.Info($"Auto-purged {deleted} unrouted file(s) older than {cfg.UnroutedLocalRetentionDays} days.");
        }
        catch (Exception ex)
        {
            _logger.Warning($"Unrouted auto-purge failed: {ex.Message}");
        }
    }

    // ── Notification emails ───────────────────────────────────────────────────
    // Both go out through the product's own IMailSender, so they work the same way for
    // Microsoft 365 (Graph) and Google Workspace (Gmail).

    private Task SendAlertEmailAsync(
        ReceivedEmail email, string alertAddress, string reason, string localPath,
        CancellationToken ct)
    {
        var text = "An email could not be routed.\n\n" +
                   $"From: {email.EnvelopeFrom}\n" +
                   $"To: {string.Join(", ", email.EnvelopeTo)}\n" +
                   $"Received: {email.ReceivedAt:u}\n" +
                   $"Reason: {reason}\n\n" +
                   $"Local copy saved to: {localPath}";

        return SendNotificationAsync(email, alertAddress, text, attachOriginal: false, ct);
    }

    private Task SendUnroutedEmailAsync(
        ReceivedEmail email, string toAddress, string reason, CancellationToken ct)
    {
        var text = "Unrouted email attached.\n" +
                   $"From: {email.EnvelopeFrom}\n" +
                   $"To: {string.Join(", ", email.EnvelopeTo)}\n" +
                   $"Reason: {reason}";

        return SendNotificationAsync(email, toAddress, text, attachOriginal: true, ct);
    }

    private async Task SendNotificationAsync(
        ReceivedEmail original, string toAddress, string text, bool attachOriginal,
        CancellationToken ct)
    {
        var cfg = _configManager.Config;

        // M365 sends from the fallback mailbox; Workspace falls back to the impersonated mailbox.
        var sender = !string.IsNullOrWhiteSpace(cfg.FallbackSenderEmail)
            ? cfg.FallbackSenderEmail
            : cfg.ImpersonationEmail;

        if (string.IsNullOrWhiteSpace(sender))
        {
            _logger.Warning("Unrouted notification not sent — no fallback sender address is configured in Settings.");
            return;
        }

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(sender));
        message.To.Add(MailboxAddress.Parse(toAddress));
        message.Subject = $"Osprey Relay: Unrouted email from {original.EnvelopeFrom}";

        var builder = new BodyBuilder { TextBody = text };
        if (attachOriginal)
        {
            // Sent as a plain file attachment so the original bytes arrive untouched.
            builder.Attachments.Add(
                $"unrouted_{original.ReceivedAt:yyyyMMdd_HHmmss}.eml",
                original.RawData,
                new ContentType("application", "octet-stream"));
        }
        message.Body = builder.ToMessageBody();

        using var ms = new MemoryStream();
        await message.WriteToAsync(ms, ct);

        var notification = new ReceivedEmail
        {
            EnvelopeFrom = sender,
            EnvelopeTo   = new List<string> { toAddress },
            RawData      = ms.ToArray()
        };
        var decision = new RouteDecision
        {
            Type        = FileDestinationType.EmailRelay,
            RelayVia    = sender,
            MatchSource = "UnroutedNotification"
        };

        await _mailSender.SendAsync(notification, decision, ct);
    }
}
