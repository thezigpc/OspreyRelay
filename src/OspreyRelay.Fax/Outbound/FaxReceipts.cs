using System.Net;
using System.Text;
using MimeKit;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Rendering;

namespace OspreyRelay.Fax.Outbound;

/// <summary>
/// Emails the person who asked for a fax: one receipt per request once every number has finished
/// (sent, failed or cancelled), listing each outcome, optionally with page 1 attached. Also the
/// "your fax was refused" notice. Sent through the edition's normal mail path (Graph, Gmail or
/// smarthost) from the relay's sender address.
/// </summary>
public sealed class FaxReceipts
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly IMailSender _mail;
    private readonly string _productName;

    public FaxReceipts(ConfigManager config, RelayLogger logger, IMailSender mail, string productName)
    {
        _config = config;
        _logger = logger;
        _mail = mail;
        _productName = productName;
    }

    public async Task SendBatchAsync(IReadOnlyList<FaxJob> batch)
    {
        var cfg = _config.Config.Fax;
        var first = batch[0];
        if (!IsAddress(first.RequestedBy)) return;

        int ok = batch.Count(j => j.State == FaxJobState.Succeeded);
        bool anyProblem = ok < batch.Count || first.BatchNotes.Count > 0;
        if (anyProblem ? !cfg.SendReceiptOnFailure : !cfg.SendReceiptOnSuccess) return;

        var subjectText = string.IsNullOrWhiteSpace(first.Subject) ? "" : $": {first.Subject}";
        var status = ok == batch.Count && first.BatchNotes.Count == 0 ? "Fax sent"
                   : ok == 0 ? "Fax FAILED" : "Fax partly sent";
        var to = string.Join(", ", batch.Select(j => j.Destination));

        var text = new StringBuilder();
        var html = new StringBuilder();
        text.AppendLine($"{status} — {first.Pages} page(s){(first.Subject is { Length: > 0 } s ? $", \"{s}\"" : "")}").AppendLine();
        html.Append($"<p><b>{E(status)}</b> — {first.Pages} page(s){(first.Subject is { Length: > 0 } s2 ? $", “{E(s2)}”" : "")}</p>");
        html.Append("<table cellpadding=\"5\" style=\"border-collapse:collapse;font-family:Segoe UI,Arial,sans-serif;font-size:10pt\">" +
                    "<tr style=\"background:#eee\"><th align=left>Number</th><th align=left>Result</th><th align=left>Pages</th>" +
                    "<th align=left>Attempts</th><th align=left>Line</th><th align=left>Details</th></tr>");
        foreach (var j in batch)
        {
            var result = j.State switch
            {
                FaxJobState.Succeeded => "Sent",
                FaxJobState.Cancelled => "Cancelled",
                _ => "Failed",
            };
            var details = j.State == FaxJobState.Succeeded
                ? (j.LastResult?.RemoteStationId is { Length: > 0 } r ? $"Remote fax ID {r}" : "")
                : j.LastResult?.Error ?? "";
            var when = j.CompletedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
            text.AppendLine($"  {j.Destination,-16} {result,-9} {j.LastResult?.PagesSent ?? 0}/{j.Pages} pages, " +
                            $"{j.Attempts} attempt(s), line {j.UsedGateway ?? "-"}, {when}  {details}");
            html.Append($"<tr style=\"border-top:1px solid #ddd\"><td>{E(j.Destination)}</td>" +
                        $"<td style=\"color:{(j.State == FaxJobState.Succeeded ? "#1a7f37" : "#b42318")}\"><b>{result}</b></td>" +
                        $"<td>{j.LastResult?.PagesSent ?? 0}/{j.Pages}</td><td>{j.Attempts}</td><td>{E(j.UsedGateway ?? "-")}</td>" +
                        $"<td>{E(when)} {E(details)}</td></tr>");
        }
        html.Append("</table>");

        if (first.BatchNotes.Count > 0)
        {
            text.AppendLine().AppendLine("Not sent:");
            html.Append("<p><b>Not sent:</b></p><ul>");
            foreach (var n in first.BatchNotes) { text.AppendLine("  " + n); html.Append($"<li>{E(n)}</li>"); }
            html.Append("</ul>");
        }
        text.AppendLine().Append($"— {_productName}");
        html.Append($"<p style=\"color:#888;font-size:9pt\">{E(_productName)}</p>");

        byte[]? firstPage = null;
        if (cfg.AttachFirstPageToReceipt && first.Document?.Tiff is { Length: > 0 } tiff)
        {
            try { firstPage = FaxImaging.TiffToPdf(tiff, "Fax page 1", maxPages: 1); }
            catch (Exception ex) { _logger.Warning($"Fax receipt: page 1 preview failed: {ex.Message}"); }
        }

        await SendAsync(first.RequestedBy!, $"{status} to {to}{subjectText}", text.ToString(), html.ToString(),
            firstPage, "Fax page 1.pdf");
    }

    public async Task SendRefusalAsync(string requestedBy, string? subject, IReadOnlyList<string> reasons)
    {
        if (!IsAddress(requestedBy) || !_config.Config.Fax.SendReceiptOnFailure) return;
        var text = "Your fax was not sent:\n\n" + string.Join("\n", reasons.Select(r => "  " + r)) + $"\n\n— {_productName}";
        var html = "<p><b>Your fax was not sent:</b></p><ul>" + string.Join("", reasons.Select(r => $"<li>{E(r)}</li>")) +
                   $"</ul><p style=\"color:#888;font-size:9pt\">{E(_productName)}</p>";
        try
        {
            await SendAsync(requestedBy, $"Fax NOT sent{(string.IsNullOrWhiteSpace(subject) ? "" : $": {subject}")}", text, html, null, null);
        }
        catch (Exception ex) { _logger.Warning($"Fax refusal notice to {requestedBy} failed: {ex.Message}"); }
    }

    private async Task SendAsync(string to, string subject, string text, string html, byte[]? pdf, string? pdfName)
    {
        var cfg = _config.Config;
        var sender = string.IsNullOrWhiteSpace(cfg.FallbackSenderEmail) ? "fax@osprey-relay.local" : cfg.FallbackSenderEmail;
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress("Fax", sender));
        msg.To.Add(MailboxAddress.Parse(to));
        msg.Subject = subject;
        var body = new BodyBuilder { TextBody = text, HtmlBody = html };
        if (pdf != null) body.Attachments.Add(pdfName!, pdf, new ContentType("application", "pdf"));
        msg.Body = body.ToMessageBody();

        using var ms = new MemoryStream();
        await msg.WriteToAsync(ms);
        var email = new ReceivedEmail { EnvelopeFrom = sender, EnvelopeTo = new() { to }, RawData = ms.ToArray() };
        await _mail.SendAsync(email, new RouteDecision { Type = FileDestinationType.EmailRelay, MatchSource = "fax-receipt" }, CancellationToken.None);
        _logger.Info($"Fax receipt sent to {to}: {subject}");
    }

    private static bool IsAddress(string? s) => !string.IsNullOrWhiteSpace(s) && MailboxAddress.TryParse(s, out var m) && m.Address.Contains('@');

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
