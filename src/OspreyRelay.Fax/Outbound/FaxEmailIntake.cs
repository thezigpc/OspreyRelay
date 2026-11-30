using MimeKit;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Smtp;
using OspreyRelay.Fax.Addressing;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Queue;
using OspreyRelay.Fax.Rendering;
using OspreyRelay.Fax.Routing;
using static OspreyRelay.Core.Smtp.MessageProcessor;

namespace OspreyRelay.Fax.Outbound;

/// <summary>
/// Email → fax. Recognises fax recipients (number@fax-domain, fax+number@mailbox, subject
/// numbers), checks the sender and every number against the dial policy, renders the attachments
/// (or the body, if there are none) to fax pages and queues one job per number.
///
/// SMTP replies tell the sending device what happened: 250 when queued, 550 with the reason when
/// refused (not allowed, bad number, file type that can't be faxed). Recipients that aren't fax
/// addresses are left on the message and relayed as usual.
/// </summary>
public sealed class FaxEmailIntake
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly FaxRenderer _renderer;
    private readonly FaxQueue _queue;
    private readonly FaxReceipts _receipts;

    // Parts that come with mail but are not content: signatures, Outlook's winmail.dat, cards.
    private static readonly string[] IgnoredTypes =
    {
        "application/pkcs7-signature", "application/x-pkcs7-signature", "application/ms-tnef",
        "application/vnd.ms-tnef", "text/x-vcard", "text/vcard", "text/calendar",
    };

    public FaxEmailIntake(ConfigManager config, RelayLogger logger, FaxRenderer renderer, FaxQueue queue, FaxReceipts receipts)
    {
        _config = config;
        _logger = logger;
        _renderer = renderer;
        _queue = queue;
        _receipts = receipts;
    }

    public static bool IsFaxRecipient(string rcpt, FaxConfig cfg) => FaxAddressParser.IsFaxRequest(new[] { rcpt }, cfg);

    /// <summary>Handles the fax recipients of <paramref name="email"/>. Returns null when there are
    /// none, or when ordinary recipients remain (they are left in EnvelopeTo for normal relaying).</summary>
    public async Task<ProcessResult?> HandleAsync(ReceivedEmail email, CancellationToken ct)
    {
        var cfg = _config.Config.Fax;
        var faxRcpts = email.EnvelopeTo.Where(r => IsFaxRecipient(r, cfg)).ToList();
        if (faxRcpts.Count == 0) return null;
        var others = email.EnvelopeTo.Except(faxRcpts).ToList();

        var result = await QueueAsync(email, faxRcpts, cfg, ct);

        if (others.Count == 0) return result;
        // Mixed message: the fax part is done (or refused and reported); relay the rest normally.
        if (!result.Success) _logger.Warning($"Fax part of a message from {email.EnvelopeFrom} refused: {result.SmtpMessage}");
        email.EnvelopeTo = others;
        return null;
    }

    private async Task<ProcessResult> QueueAsync(ReceivedEmail email, List<string> faxRcpts, FaxConfig cfg, CancellationToken ct)
    {
        var from = email.EnvelopeFrom.Trim().Trim('<', '>');

        // 1. Sender. Refuse quietly (no receipt): an unknown sender must not get us to send mail.
        if (FaxDialPolicy.CheckSender(from, email.Authenticated, cfg) is { } senderProblem)
        {
            _logger.Warning($"Fax refused from {from}: {senderProblem}");
            return ProcessResult.PermFail(senderProblem);
        }

        MimeMessage msg;
        try { msg = MimeMessage.Load(new MemoryStream(email.RawData)); }
        catch (Exception ex) { return ProcessResult.PermFail("The message could not be read: " + ex.Message); }

        // 2. Numbers.
        var parsed = FaxAddressParser.Parse(faxRcpts, msg.Subject, cfg);
        var refused = parsed.Refused.Select(r => $"{r.Input}: {r.Reason}").ToList();
        var targets = new List<(FaxTarget target, OutboundChoice? choice)>();
        foreach (var t in parsed.Targets)
        {
            if (FaxDialPolicy.CheckDestination(t.E164, cfg) is { } why) { refused.Add($"{t.E164}: {why}"); continue; }
            var choice = OutboundFaxRouter.Choose(t.E164, from, cfg);
            if (choice == null && cfg.OutboundRoutes.Any(r => r.Enabled))
            {
                refused.Add($"{t.E164}: no outbound fax route covers this number.");
                continue;
            }
            targets.Add((t, choice));
        }
        if (targets.Count == 0)
            return await Refuse(from, msg.Subject, refused.Count > 0 ? refused : new() { "No fax number was found." });

        // 3. Content: attachments in order; the body only when there are none.
        var inputs = new List<FaxInput>();
        var unsupported = new List<string>();
        foreach (var part in msg.BodyParts.OfType<MimePart>())
        {
            var type = part.ContentType.MimeType.ToLowerInvariant();
            if (IgnoredTypes.Contains(type)) continue;
            if (part is TextPart && !part.IsAttachment) continue;              // the body itself
            var name = part.FileName ?? "attachment" + (MimeTypes.TryGetExtension(type, out var e) ? e : "");
            bool contentType = type is "application/pdf" or "image/tiff" or "image/tif";
            // Inline images without a file role are signatures/logos in HTML mail: skip them.
            if (!part.IsAttachment && !contentType) continue;

            if (!_renderer.CanRender(type, name)) { unsupported.Add(name); continue; }
            using var ms = new MemoryStream();
            if (part.Content == null) continue;
            await part.Content.DecodeToAsync(ms, ct);
            inputs.Add(new FaxInput(name, type, ms.ToArray()));
        }
        if (unsupported.Count > 0)
            return await Refuse(from, msg.Subject, unsupported.Select(n =>
                $"{n}: this file type can't be faxed. Save it as PDF and send again.").Concat(refused).ToList());

        var body = msg.TextBody?.Trim();
        if (inputs.Count == 0 && !string.IsNullOrWhiteSpace(body))
            inputs.Add(new FaxInput("message.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(body)));
        if (inputs.Count == 0)
            return await Refuse(from, msg.Subject, new() { "The message has no attachment or text to fax." });

        // 4. Render once for every destination.
        FaxDocument doc;
        try
        {
            var cover = cfg.UseCoverSheet
                ? new FaxCover(string.Join(", ", targets.Select(t => t.target.E164)),
                               msg.From.Mailboxes.FirstOrDefault()?.ToString() ?? from,
                               parsed.CleanSubject, body, 0, DateTime.Now, cfg.StationId)
                : null;
            doc = await _renderer.RenderAsync(inputs, cover, ct);
        }
        catch (FaxRenderException ex) { return await Refuse(from, msg.Subject, new() { ex.Message }); }

        if (cfg.MaxPagesPerJob > 0 && doc.PageCount > cfg.MaxPagesPerJob)
            return await Refuse(from, msg.Subject, new() { $"The fax has {doc.PageCount} pages; the limit is {cfg.MaxPagesPerJob}." });

        // 5. Queue one job per number.
        var batch = Guid.NewGuid().ToString("N")[..12];
        var allGateways = cfg.Gateways.Where(g => g.Enabled).Select(g => g.Name).ToList();
        var jobs = targets.Select((t, i) => new FaxJob
        {
            BatchId = batch,
            Destination = t.target.E164,
            Document = doc,
            Order = i,
            RequestedBy = from,
            Subject = parsed.CleanSubject,
            CoverText = body,
            Source = "email",
            Gateways = t.choice?.Gateways.Select(g => g.Name).ToList() ?? allGateways,
            CallerId = t.choice?.CallerId,
            BatchNotes = i == 0 ? refused : new(),
        }).ToList();
        await _queue.EnqueueAsync(jobs);

        var numbers = string.Join(", ", jobs.Select(j => j.Destination));
        _logger.Info($"Fax queued from {from}: {doc.PageCount} page(s) to {numbers}" +
                     $"{(refused.Count > 0 ? $"; refused {refused.Count}: {string.Join("; ", refused)}" : "")}");
        return ProcessResult.Ok($"Fax queued to {numbers}");
    }

    private async Task<ProcessResult> Refuse(string from, string? subject, List<string> reasons)
    {
        _logger.Warning($"Fax refused from {from}: {string.Join("; ", reasons)}");
        // The device usually shows only the SMTP error code, so tell the person by email too.
        await _receipts.SendRefusalAsync(from, subject, reasons);
        var text = "Fax not sent: " + string.Join(" ", reasons).ReplaceLineEndings(" ");
        return ProcessResult.PermFail(text.Length > 400 ? text[..400] + "…" : text);
    }
}
