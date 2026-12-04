using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Fax.Addressing;
using OspreyRelay.Fax.Model;
using OspreyRelay.Fax.Queue;
using OspreyRelay.Fax.Rendering;
using OspreyRelay.Fax.Routing;

namespace OspreyRelay.Fax.Outbound;

/// <summary>A fax someone asked for directly (web portal; later the SharePoint outbox).</summary>
/// <param name="User">Who asked, for the log (e.g. CONTOSO\jsmith).</param>
/// <param name="ReceiptEmail">Where the receipt goes; null = no receipt.</param>
/// <param name="Numbers">One or more numbers as typed, separated by commas, semicolons or new lines.</param>
/// <param name="Gateway">The line to send from, or null/empty for automatic.</param>
/// <param name="AllowFallback">With a chosen line: may another line be used if it is busy or fails?</param>
public sealed record FaxSubmitRequest(string User, string? ReceiptEmail, string Numbers, string? Subject, string? Note,
    string? Gateway, bool AllowFallback, bool Cover, IReadOnlyList<FaxInput> Files, string Source);

public sealed record FaxSubmitResult(bool Ok, IReadOnlyList<string> Problems, IReadOnlyList<FaxJob> Jobs);

/// <summary>
/// Checks and queues a directly submitted fax. All or nothing: if any number or file is refused
/// nothing is queued, so the person can correct it on the spot (unlike email, where the good
/// numbers go ahead and the receipt lists the rest).
/// </summary>
public sealed class FaxSubmitter
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;
    private readonly FaxRenderer _renderer;
    private readonly FaxQueue _queue;

    public FaxSubmitter(ConfigManager config, RelayLogger logger, FaxRenderer renderer, FaxQueue queue)
    {
        _config = config;
        _logger = logger;
        _renderer = renderer;
        _queue = queue;
    }

    public async Task<FaxSubmitResult> SubmitAsync(FaxSubmitRequest req, CancellationToken ct)
    {
        var cfg = _config.Config.Fax;
        var problems = new List<string>();

        // Numbers
        var typed = req.Numbers.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var numbers = new List<string>();
        foreach (var raw in typed)
        {
            var e164 = FaxAddressParser.Normalize(raw, cfg, out var reason);
            if (e164 == null) { problems.Add(reason!); continue; }
            if (FaxDialPolicy.CheckDestination(e164, cfg) is { } why) { problems.Add(why); continue; }
            if (!numbers.Contains(e164)) numbers.Add(e164);
        }
        if (typed.Length == 0) problems.Add("Enter a fax number.");
        int max = Math.Max(1, cfg.MaxNumbersPerMessage);
        if (numbers.Count > max) problems.Add($"At most {max} numbers per fax.");

        // Line
        SipFaxGateway? chosen = null;
        if (!string.IsNullOrWhiteSpace(req.Gateway))
        {
            chosen = cfg.Gateways.FirstOrDefault(g => g.Enabled && g.Name.Equals(req.Gateway.Trim(), StringComparison.OrdinalIgnoreCase));
            if (chosen == null) problems.Add($"The line '{req.Gateway}' is not available.");
        }

        // Routes (also needed with a chosen line: they are the fallback lines)
        var allGateways = cfg.Gateways.Where(g => g.Enabled).Select(g => g.Name).ToList();
        var routed = new List<(string number, OutboundChoice? choice)>();
        foreach (var n in numbers)
        {
            // No sender: the receipt address is typed by the user and unverified, so it must not
            // unlock routes (lines, caller IDs) reserved for particular senders.
            var choice = OutboundFaxRouter.Choose(n, null, cfg);
            if (choice == null && chosen == null && cfg.OutboundRoutes.Any(r => r.Enabled))
                problems.Add($"{n}: no outbound line covers this number.");
            routed.Add((n, choice));
        }
        if (allGateways.Count == 0) problems.Add("No fax line is set up.");

        // Content
        var inputs = new List<FaxInput>();
        foreach (var f in req.Files)
        {
            if (f.Data.Length == 0) continue;
            if (!_renderer.CanRender(f.ContentType, f.FileName))
                problems.Add($"{f.FileName}: this file type can't be faxed. Use PDF, TIFF, PNG, JPEG or text (save Word/Excel files as PDF).");
            else inputs.Add(f);
        }
        var note = req.Note?.Trim();
        bool cover = req.Cover && inputs.Count > 0;
        if (inputs.Count == 0 && !string.IsNullOrWhiteSpace(note))
            inputs.Add(new FaxInput("message.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(note)));
        if (inputs.Count == 0 && !problems.Any(p => p.Contains("file type")))
            problems.Add("Choose a file to fax, or type a message.");

        if (problems.Count > 0) return new(false, problems, Array.Empty<FaxJob>());

        FaxDocument doc;
        try
        {
            var coverPage = cover
                ? new FaxCover(string.Join(", ", numbers), req.ReceiptEmail ?? req.User, req.Subject, note, 0, DateTime.Now, cfg.StationId)
                : null;
            doc = await _renderer.RenderAsync(inputs, coverPage, ct);
        }
        catch (FaxRenderException ex) { return new(false, new[] { ex.Message }, Array.Empty<FaxJob>()); }

        if (cfg.MaxPagesPerJob > 0 && doc.PageCount > cfg.MaxPagesPerJob)
            return new(false, new[] { $"The fax has {doc.PageCount} pages; the limit is {cfg.MaxPagesPerJob}." }, Array.Empty<FaxJob>());

        var batch = Guid.NewGuid().ToString("N")[..12];
        var jobs = routed.Select((t, i) => new FaxJob
        {
            BatchId = batch,
            Destination = t.number,
            Document = doc,
            Order = i,
            RequestedBy = string.IsNullOrWhiteSpace(req.ReceiptEmail) ? null : req.ReceiptEmail.Trim(),
            RequestedByUser = req.User,
            Subject = string.IsNullOrWhiteSpace(req.Subject) ? null : req.Subject.Trim(),
            CoverText = note,
            Source = req.Source,
            Gateways = t.choice?.Gateways.Select(g => g.Name).ToList() ?? allGateways,
            ChosenGateway = chosen?.Name,
            AllowFallback = chosen != null && req.AllowFallback,
            // A chosen line presents its own caller ID; automatic uses the route's, if it sets one.
            CallerId = chosen != null ? null : t.choice?.CallerId,
        }).ToList();
        await _queue.EnqueueAsync(jobs);

        _logger.Info($"Fax queued by {req.User} ({req.Source}): {doc.PageCount} page(s) to {string.Join(", ", numbers)}" +
                     $"{(chosen != null ? $" from line {chosen.Name}{(req.AllowFallback ? " (other lines allowed)" : "")}" : "")}");
        return new(true, Array.Empty<string>(), jobs);
    }
}
