using System.Text.Json;
using System.Text.RegularExpressions;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Logging;

/// <summary>One delivery attempt for a fax: where it went and whether that worked.</summary>
public sealed record FaxDelivery(string Kind, string Target, bool Ok, string? Error = null);

/// <summary>What the archive keeps about a received fax (the PDF is stored beside it).</summary>
public sealed class FaxRecord
{
    public string Id { get; set; } = "";
    public DateTime ReceivedUtc { get; set; }
    public string? CallerNumber { get; set; }
    public string? CallerName { get; set; }
    public string? CalledUser { get; set; }
    public string? CalledNumber { get; set; }
    public string? DivertedFrom { get; set; }
    public string? Gateway { get; set; }
    public string? StationId { get; set; }
    public int Pages { get; set; }
    public bool Partial { get; set; }
    public double DurationSeconds { get; set; }
    public string? Rule { get; set; }
    public List<FaxDelivery> Deliveries { get; set; } = new();
}

/// <summary>
/// Local history of received faxes for the web portal: ProgramData\&lt;product&gt;\fax\archive\yyyy\MM\
/// &lt;id&gt;.json + &lt;id&gt;.pdf. Kept for <c>RetentionDays</c>; the PDF is the same one that was delivered.
/// </summary>
public sealed partial class FaxArchive
{
    private readonly string _root;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public FaxArchive(string root) => _root = root;

    public string Root => _root;

    public FaxRecord Add(InboundFax fax, byte[] pdf, string? rule, List<FaxDelivery> deliveries)
    {
        var r = new FaxRecord
        {
            Id = $"{fax.ReceivedUtc:yyyyMMddHHmmss}-{fax.Id[..8]}",
            ReceivedUtc = fax.ReceivedUtc, CallerNumber = fax.CallerNumber, CallerName = fax.CallerName,
            CalledUser = fax.CalledUser, CalledNumber = fax.CalledNumber, DivertedFrom = fax.DivertedFrom,
            Gateway = fax.LineName, StationId = fax.RemoteStationId, Pages = fax.Document.PageCount,
            Partial = fax.Partial, DurationSeconds = Math.Round(fax.Duration.TotalSeconds), Rule = rule,
            Deliveries = deliveries,
        };
        var dir = Path.Combine(_root, fax.ReceivedUtc.ToString("yyyy"), fax.ReceivedUtc.ToString("MM"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, r.Id + ".pdf"), pdf);
        File.WriteAllBytes(Path.Combine(dir, r.Id + ".tif"), fax.Document.Tiff);   // for reprinting
        File.WriteAllText(Path.Combine(dir, r.Id + ".json"), JsonSerializer.Serialize(r, Json));
        return r;
    }

    /// <summary>Newest first. <paramref name="search"/> matches caller, name, called user/number, station ID or gateway.</summary>
    public List<FaxRecord> List(string? search = null, int max = 500)
    {
        if (!Directory.Exists(_root)) return new();
        var result = new List<FaxRecord>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories)
                     .OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            FaxRecord? r;
            try { r = JsonSerializer.Deserialize<FaxRecord>(File.ReadAllText(file)); } catch { continue; }
            if (r == null) continue;
            if (!string.IsNullOrWhiteSpace(search) && !Matches(r, search.Trim())) continue;
            result.Add(r);
            if (result.Count >= max) break;
        }
        return result;
    }

    public FaxRecord? Get(string id) => Find(id, ".json") is { } f ? JsonSerializer.Deserialize<FaxRecord>(File.ReadAllText(f)) : null;

    public byte[]? GetPdf(string id) => Find(id, ".pdf") is { } f ? File.ReadAllBytes(f) : null;
    public byte[]? GetTiff(string id) => Find(id, ".tif") is { } f ? File.ReadAllBytes(f) : null;

    /// <summary>Deletes faxes older than <paramref name="days"/> (0 = keep forever).</summary>
    public int Prune(int days)
    {
        if (days <= 0 || !Directory.Exists(_root)) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-days).ToString("yyyyMMddHHmmss");
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(_root, "*.*", SearchOption.AllDirectories))
            if (string.CompareOrdinal(Path.GetFileName(f), cutoff) < 0) { try { File.Delete(f); n++; } catch { } }
        return n;
    }

    // Ids come from URLs: accept only our own format, then search by exact file name.
    private string? Find(string id, string ext)
    {
        if (!IdFormat().IsMatch(id) || !Directory.Exists(_root)) return null;
        var dir = Path.Combine(_root, id[..4], id[4..6]);
        var path = Path.Combine(dir, id + ext);
        return File.Exists(path) ? path : null;
    }

    private static bool Matches(FaxRecord r, string s) =>
        new[] { r.CallerNumber, r.CallerName, r.CalledUser, r.CalledNumber, r.StationId, r.Gateway, r.Rule }
            .Any(v => v?.Contains(s, StringComparison.OrdinalIgnoreCase) == true);

    [GeneratedRegex(@"^\d{14}-[0-9a-f]{8}$")]
    private static partial Regex IdFormat();
}
