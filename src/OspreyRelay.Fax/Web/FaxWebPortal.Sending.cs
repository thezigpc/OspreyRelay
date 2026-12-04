using System.Net;
using System.Text;
using MimeKit;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Outbound;
using OspreyRelay.Fax.Queue;
using OspreyRelay.Fax.Rendering;

namespace OspreyRelay.Fax.Web;

/// <summary>The portal's send page, sent-fax log and cancelling.</summary>
public sealed partial class FaxWebPortal
{
    private const string ReceiptCookie = "faxReceipt";

    /// <summary>The text fields of the send form, kept when the form is shown again.</summary>
    private sealed record SendForm(string Numbers, string Subject, string Note, string Gateway,
        bool Fallback, bool Cover, string Email);

    private SendForm NewForm(HttpListenerRequest req) =>
        new("", "", "", "", false, _config.Config.Fax.UseCoverSheet,
            Uri.UnescapeDataString(req.Cookies[ReceiptCookie]?.Value ?? ""));

    // ── Sending ──────────────────────────────────────────────────────────────

    private async Task SendNotAllowed(HttpListenerContext ctx)
    {
        await Discard(ctx.Request);
        await Send(ctx.Response, 403, Page("Not allowed",
            "<p>You are not allowed to send or cancel faxes from this portal.</p>", false));
    }

    private string SendPage(string user, SendForm f, IReadOnlyList<string>? problems)
    {
        var lines = new StringBuilder("<option value=\"\">Automatic</option>");
        foreach (var g in _config.Config.Fax.Gateways.Where(g => g.Enabled))
            lines.Append($"<option value=\"{H(g.Name)}\"{(g.Name.Equals(f.Gateway, StringComparison.OrdinalIgnoreCase) ? " selected" : "")}>" +
                         $"{H(g.Name)}{(string.IsNullOrWhiteSpace(g.CallerId) ? "" : $" (caller ID {H(g.CallerId)})")}</option>");

        var refused = problems == null ? "" :
            $"<div class=problems><p><b>The fax was not sent:</b></p><ul>{string.Join("", problems.Select(p => $"<li>{H(p)}</li>"))}</ul>" +
            "<p>Your text has been kept. Any files must be chosen again.</p></div>";
        static string Checked(bool on) => on ? " checked" : "";

        return Page("Send a fax",
            refused +
            $"<form class=send method=post action=\"/send\" enctype=\"multipart/form-data\"><input type=hidden name=token value=\"{Token(user)}\">" +
            "<label for=numbers>Fax number(s), separated by commas or new lines</label>" +
            // The newline after the tag is dropped by the browser; without it a leading newline in the value would be.
            $"<textarea id=numbers name=numbers rows=3 required>\n{H(f.Numbers)}</textarea>" +
            "<label for=files>Files (PDF, TIFF, PNG, JPEG, GIF, BMP or text)</label>" +
            "<input id=files type=file name=files multiple accept=\".pdf,.tif,.tiff,.png,.jpg,.jpeg,.gif,.bmp,.txt\">" +
            $"<label for=subject>Subject</label><input id=subject type=text name=subject value=\"{H(f.Subject)}\">" +
            "<label for=note>Message (sent as the fax if no file is attached, or shown on the cover page)</label>" +
            $"<textarea id=note name=note rows=6>\n{H(f.Note)}</textarea>" +
            $"<label class=check><input type=checkbox name=cover value=1{Checked(f.Cover)}> Add a cover page</label>" +
            $"<label for=gateway>Send from</label><select id=gateway name=gateway>{lines}</select>" +
            $"<label class=check><input type=checkbox name=fallback value=1{Checked(f.Fallback)}> If that line is busy or fails, use another line</label>" +
            $"<label for=email>Email the receipt to (optional)</label><input id=email type=text name=email value=\"{H(f.Email)}\">" +
            "<button>Send fax</button></form>",
            true);
    }

    private async Task Submit(HttpListenerContext ctx, string user)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        int maxMb = Math.Clamp(_cfg.MaxUploadMb, 1, 1024);
        long cap = maxMb * 1024L * 1024L;

        if (req.ContentLength64 < 0)
        {
            await Discard(req);
            await Send(res, 411, Page("Not sent", "<p>The upload did not say how large it is. Try again with a web browser.</p>", true));
            return;
        }
        var body = req.ContentLength64 > cap ? null : await ReadBody(req, cap);
        if (body == null)
        {
            await Discard(req);
            _logger.Info($"Fax portal: {user} tried to upload more than {maxMb} MB; refused");
            await Send(res, 413, Page("Too large", $"<p>The files are too large: one fax may upload at most {maxMb} MB.</p>", true));
            return;
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<FaxInput>();
        if (!TryReadMultipart(req.ContentType, body, fields, files))
        {
            await Send(res, 400, Page("Not sent", "<p>The form could not be read. Go back, reload and try again.</p>", true));
            return;
        }
        string Field(string name) => fields.GetValueOrDefault(name, "");

        // Checked after parsing: the token is one of the form's fields.
        if (!TokenValid(Field("token"), user))
        {
            await Send(res, 400, ExpiredPage(true));
            return;
        }

        var form = new SendForm(Field("numbers"), Field("subject"), Field("note"), Field("gateway"),
            fields.ContainsKey("fallback"), fields.ContainsKey("cover"), Field("email").Trim());

        string? email = null;
        if (form.Email.Length > 0)
        {
            if (MailboxAddress.TryParse(form.Email, out var mailbox) && mailbox.Address.Contains('@'))
                email = mailbox.Address;
            else
            {
                await Send(res, 400, SendPage(user, form, new[] { $"'{form.Email}' is not an email address." }));
                return;
            }
        }

        var result = await _submitter!.SubmitAsync(new FaxSubmitRequest(user, email, form.Numbers, form.Subject, form.Note,
            form.Gateway, form.Fallback, form.Cover, files, "portal"), _stopping.Token);
        if (!result.Ok)
        {
            await Send(res, 400, SendPage(user, form, result.Problems));
            return;
        }

        var to = string.Join(", ", result.Jobs.Select(j => j.Destination));
        _logger.Info($"Fax portal: {user} sent a fax to {to} (job {string.Join(", ", result.Jobs.Select(j => j.Id))})");
        res.Headers.Add("Set-Cookie", $"{ReceiptCookie}={Uri.EscapeDataString(email ?? "")}; HttpOnly; SameSite=Strict; Path=/; " +
                                      $"Max-Age={(email == null ? 0 : 365 * 24 * 60 * 60)}");
        Redirect(res, "/sent?msg=" + Uri.EscapeDataString($"Fax to {to} queued."));
    }

    /// <summary>Splits a multipart/form-data body into text fields and files. False if it can't be read.</summary>
    private static bool TryReadMultipart(string? contentType, byte[] body,
        Dictionary<string, string> fields, List<FaxInput> files)
    {
        if (contentType?.TrimStart().StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true) return false;
        try
        {
            using var stream = new MemoryStream();
            stream.Write(Encoding.UTF8.GetBytes($"Content-Type: {contentType}\r\n\r\n"));
            stream.Write(body);
            stream.Position = 0;
            if (MimeEntity.Load(stream) is not Multipart multipart) return false;

            foreach (var entity in multipart)
            {
                var name = entity.ContentDisposition?.Parameters["name"];
                if (name == null) continue;
                var fileName = entity.ContentDisposition!.FileName;
                using var data = new MemoryStream();
                (entity as MimePart)?.Content?.DecodeTo(data);

                if (fileName == null)
                    fields[name] = Encoding.UTF8.GetString(data.ToArray());
                else if (name == "files" && (fileName.Length > 0 || data.Length > 0))
                {
                    // The name is only a label and tells the file type; nothing is written under it.
                    var label = fileName[(fileName.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
                    // A part MimeKit doesn't hand over as plain content (an attached email) can't be faxed.
                    files.Add(entity is MimePart
                        ? new FaxInput(label, entity.ContentType.MimeType, data.ToArray())
                        : new FaxInput(label, "application/octet-stream", new byte[1]));
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is FormatException or IOException) { return false; }
    }

    /// <summary>The request body, or null if it is longer than <paramref name="cap"/>.</summary>
    private static async Task<byte[]?> ReadBody(HttpListenerRequest req, long cap)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await req.InputStream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + n > cap) return null;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Reads and throws away the rest of a refused upload, so the browser gets to see the answer
    /// instead of a dropped connection. Gives up on absurdly large ones.
    /// </summary>
    private static async Task Discard(HttpListenerRequest req)
    {
        const long limit = 256L * 1024 * 1024;
        if (!req.HasEntityBody) return;
        var buffer = new byte[81920];
        long total = 0;
        int n;
        try { while (total < limit && (n = await req.InputStream.ReadAsync(buffer)) > 0) total += n; }
        catch (Exception ex) when (ex is IOException or HttpListenerException) { }
    }

    // ── Sent log ─────────────────────────────────────────────────────────────

    private string SentPage(string? q, string? msg, string user, bool maySend)
    {
        var pending = new StringBuilder();
        var finished = new StringBuilder();
        if (_queue != null)
        {
            foreach (var j in _queue.Pending().Where(j => !FaxQueue.IsFinal(j.State)))
            {
                var cancel = maySend && j.State == FaxJobState.Queued
                    ? $"<form method=post action=\"/sent/{H(j.Id)}/cancel\"><input type=hidden name=token value=\"{Token(user)}\"><button>Cancel</button></form>"
                    : "";
                pending.Append($"<tr><td>{Time(j.CreatedUtc)}</td><td>{H(j.Destination)}</td><td>{H(By(j))}</td><td>{j.Pages}</td>" +
                               $"<td>{H(Line(j))}</td><td>{H(Status(j))}</td><td><a href=\"/sent/{H(j.Id)}\">Open</a></td><td>{cancel}</td></tr>");
            }
            foreach (var j in _queue.Sent(q))
                finished.Append($"<tr><td>{Time(j.CompletedUtc)}</td><td>{H(j.Destination)}</td><td>{H(By(j))}</td>" +
                                $"<td>{j.LastResult?.PagesSent ?? 0}/{j.Pages}</td><td>{H(j.UsedGateway ?? "-")}</td>" +
                                $"<td>{Result(j)}</td><td><a href=\"/sent/{H(j.Id)}\">Open</a></td></tr>");
        }

        var progress = pending.Length == 0
            ? "<p class=dim>No faxes waiting.</p>"
            : $"<table><tr><th>Queued</th><th>To</th><th>By</th><th>Pages</th><th>Line</th><th>Status</th><th></th><th></th></tr>{pending}</table>";
        var done = finished.Length == 0
            ? "<p class=dim>No faxes yet.</p>"
            : $"<table><tr><th>Completed</th><th>To</th><th>By</th><th>Pages sent</th><th>Line</th><th>Result</th><th></th></tr>{finished}</table>";

        return Page("Sent faxes",
            (msg is { Length: > 0 } ? $"<p class=msg>{H(msg)}</p>" : "") +
            $"<h2>In progress</h2>{progress}<h2>Finished</h2>" +
            $"<form method=get class=search><input name=q value=\"{H(q ?? "")}\" placeholder=\"Search number, name, subject, line…\"> <button>Search</button></form>{done}",
            maySend);
    }

    private async Task SentDetail(HttpListenerResponse res, string id, string user, bool maySend)
    {
        var j = _queue?.Find(id);
        if (j == null) { await Send(res, 404, Page("Not found", "<p>That fax was not found.</p>", maySend)); return; }
        _logger.Info($"Fax portal: {user} opened sent fax {j.Id}");

        bool final = FaxQueue.IsFinal(j.State);
        string Row(string name, string? value) => $"<dt>{H(name)}</dt><dd>{H(value is { Length: > 0 } ? value : "-")}</dd>";
        var info = "<dl>" +
            Row("To", j.Destination) +
            Row("By", By(j)) +
            Row("Receipt to", j.RequestedBy) +
            Row("Subject", j.Subject) +
            Row("Source", j.Source) +
            Row("Queued", Time(j.CreatedUtc)) +
            Row("Completed", Time(j.CompletedUtc)) +
            (final ? $"<dt>Result</dt><dd>{Result(j)}</dd>" : Row("Status", Status(j))) +
            Row("Pages", final ? $"{j.LastResult?.PagesSent ?? 0} of {j.Pages} sent" : j.Pages.ToString()) +
            Row("Line", final ? j.UsedGateway : Line(j)) +
            Row("Line asked for", j.ChosenGateway == null ? "Automatic" : j.ChosenGateway + (j.AllowFallback ? " (other lines allowed)" : "")) +
            Row("Attempts", j.Attempts.ToString()) +
            Row("Remote station ID", j.LastResult?.RemoteStationId) +
            "</dl>";

        var pdf = $"/sent/{H(j.Id)}.pdf";
        await Send(res, 200, Page($"Fax to {j.Destination}",
            $"<p><a href=\"/sent\">← Sent faxes</a></p><div class=detail><div>{info}<p><a class=btn href=\"{pdf}?download=1\">Download PDF</a></p></div>" +
            $"<object data=\"{pdf}\" type=\"application/pdf\"><a href=\"{pdf}\">Open the PDF</a></object></div>",
            maySend));
    }

    private async Task SentPdf(HttpListenerContext ctx, string id, string user, bool maySend)
    {
        var tiff = _queue?.GetTiff(id);
        if (tiff == null) { await Send(ctx.Response, 404, Page("Not found", "<p>That fax was not found.</p>", maySend)); return; }
        var pdf = FaxImaging.TiffToPdf(tiff, $"Sent fax {id}");
        bool download = ctx.Request.QueryString["download"] == "1";
        _logger.Info($"Fax portal: {user} {(download ? "downloaded" : "viewed")} sent fax {id}");
        await SendPdf(ctx.Response, pdf, $"fax-{id}.pdf", download);
    }

    private async Task Cancel(HttpListenerContext ctx, string id, string user)
    {
        var body = await ReadBody(ctx.Request, 16 * 1024);
        var token = body == null ? null : System.Web.HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body))["token"];
        if (!TokenValid(token, user))
        {
            await Discard(ctx.Request);
            await Send(ctx.Response, 400, ExpiredPage(true));
            return;
        }
        var job = _queue!.Find(id);
        if (job == null) { await Send(ctx.Response, 404, Page("Not found", "<p>That fax was not found.</p>", true)); return; }

        string msg;
        if (await _queue.CancelAsync(job.Id))
        {
            _logger.Info($"Fax portal: {user} cancelled the fax to {job.Destination} (job {job.Id})");
            msg = $"Fax to {job.Destination} cancelled.";
        }
        else msg = $"The fax to {job.Destination} can't be cancelled: it is being dialled or has already finished.";
        Redirect(ctx.Response, "/sent?msg=" + Uri.EscapeDataString(msg));
    }

    private static string Time(DateTime? utc) => utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";

    private static string By(FaxJob j) => j.RequestedByUser ?? j.RequestedBy ?? "";

    /// <summary>The line a waiting or dialling fax is on, or will use.</summary>
    private static string Line(FaxJob j) =>
        j.State is FaxJobState.Dialing or FaxJobState.Sending ? j.AttemptGateway ?? "-" : j.ChosenGateway ?? "Automatic";

    /// <summary>Where an unfinished fax stands, as plain text.</summary>
    private string Status(FaxJob j)
    {
        if (j.State is FaxJobState.Dialing or FaxJobState.Sending) return $"Dialling (attempt {j.Attempts})";
        if (j.Attempts > 0 && j.NextAttemptUtc is { } next && next > DateTime.UtcNow)
            return $"Retry at {next.ToLocalTime():HH:mm} (attempt {j.Attempts + 1} of {Math.Max(1, _config.Config.Fax.MaxAttempts)})" +
                   $" — {j.LastResult?.Error}";
        return "Waiting";
    }

    /// <summary>The outcome of a finished fax, as HTML.</summary>
    private static string Result(FaxJob j) => j.State switch
    {
        FaxJobState.Succeeded => "<span class=ok>Sent</span>",
        FaxJobState.Cancelled => "<span class=warn>Cancelled</span>",
        _ => $"<span class=bad>Failed</span>{(j.LastResult?.Error is { Length: > 0 } e ? $"<br><span class=dim>{H(e)}</span>" : "")}",
    };
}
