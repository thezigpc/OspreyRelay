using System.Text.RegularExpressions;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Logging;

/// <summary>
/// A record of faxes kept somewhere people can browse and search, e.g. a SharePoint document
/// library where each row is the fax PDF plus columns. Logging must never break faxing: callers
/// catch and log failures from these methods and carry on.
/// </summary>
public interface IFaxLog
{
    /// <summary>Adds one row for a received fax. <paramref name="pdf"/> is the PDF if one was rendered;
    /// otherwise the fax's own TIFF is stored.</summary>
    Task LogInboundAsync(InboundFax fax, byte[]? pdf, CancellationToken ct);

    /// <summary>
    /// Creates the row for an outbound job on first call (with the sent PDF, or else the TIFF) and
    /// updates its columns on later calls. Uses and sets <see cref="FaxJob.LogItemId"/>.
    /// </summary>
    Task LogOutboundAsync(FaxJob job, byte[]? sentPdf, CancellationToken ct);
}

public enum FaxColumnType { Text, Number, DateTime }

public sealed record FaxColumn(string Name, string DisplayName, FaxColumnType Type);

/// <summary>Which columns each log has, and how a fax maps onto them. Provider-neutral.</summary>
public static partial class FaxLogFields
{
    public static readonly IReadOnlyList<FaxColumn> InboundColumns = new FaxColumn[]
    {
        new("FaxDirection",    "Direction",        FaxColumnType.Text),
        new("CallerNumber",    "Caller number",    FaxColumnType.Text),
        new("CallerName",      "Caller name",      FaxColumnType.Text),
        new("CalledNumber",    "Called number",    FaxColumnType.Text),
        new("StationId",       "Station ID",       FaxColumnType.Text),
        new("Pages",           "Pages",            FaxColumnType.Number),
        new("ReceivedAt",      "Received",         FaxColumnType.DateTime),
        new("DurationSeconds", "Duration (s)",     FaxColumnType.Number),
        new("FaxStatus",       "Status",           FaxColumnType.Text),
        new("LineName",        "Line",             FaxColumnType.Text),
    };

    public static readonly IReadOnlyList<FaxColumn> OutboundColumns = new FaxColumn[]
    {
        new("FaxDirection",    "Direction",        FaxColumnType.Text),
        new("Destination",     "Destination",      FaxColumnType.Text),
        new("RequestedBy",     "Requested by",     FaxColumnType.Text),
        new("FaxSubject",      "Subject",          FaxColumnType.Text),
        new("Pages",           "Pages",            FaxColumnType.Number),
        new("PagesSent",       "Pages sent",       FaxColumnType.Number),
        new("Attempts",        "Attempts",         FaxColumnType.Number),
        new("FaxStatus",       "Status",           FaxColumnType.Text),
        new("LastError",       "Last error",       FaxColumnType.Text),
        new("RemoteStationId", "Remote station",   FaxColumnType.Text),
        new("QueuedAt",        "Queued",           FaxColumnType.DateTime),
        new("CompletedAt",     "Completed",        FaxColumnType.DateTime),
        new("JobId",           "Job ID",           FaxColumnType.Text),
    };

    public static Dictionary<string, object?> Inbound(InboundFax f) => new()
    {
        ["FaxDirection"]    = "Inbound",
        ["CallerNumber"]    = f.CallerNumber,
        ["CallerName"]      = f.CallerName,
        ["CalledNumber"]    = f.CalledNumber,
        ["StationId"]       = f.RemoteStationId,
        ["Pages"]           = f.Document.PageCount,
        ["ReceivedAt"]      = f.ReceivedUtc,
        ["DurationSeconds"] = Math.Round(f.Duration.TotalSeconds),
        ["FaxStatus"]       = f.Partial ? "Partial" : "Received",
        ["LineName"]        = f.LineName,
    };

    public static Dictionary<string, object?> Outbound(FaxJob j) => new()
    {
        ["FaxDirection"]    = "Outbound",
        ["Destination"]     = j.Destination,
        ["RequestedBy"]     = j.RequestedBy ?? j.RequestedByUser,
        ["FaxSubject"]      = j.Subject,
        ["Pages"]           = j.Pages,
        ["PagesSent"]       = j.LastResult?.PagesSent,
        ["Attempts"]        = j.Attempts,
        ["FaxStatus"]       = j.State switch
        {
            FaxJobState.Succeeded => "Sent",
            FaxJobState.Dialing or FaxJobState.Sending => "Sending",
            var s => s.ToString()
        },
        ["LastError"]       = j.State == FaxJobState.Succeeded ? null : j.LastResult?.Error,
        ["RemoteStationId"] = j.LastResult?.RemoteStationId,
        ["QueuedAt"]        = j.CreatedUtc,
        ["CompletedAt"]     = j.CompletedUtc,
        ["JobId"]           = j.Id,
    };

    /// <summary>Applies the user's column-name mapping and drops empty values.</summary>
    public static Dictionary<string, object> ToColumns(
        Dictionary<string, object?> fields, IReadOnlyDictionary<string, string> columnNames)
    {
        var result = new Dictionary<string, object>();
        foreach (var (key, value) in fields)
        {
            if (value is null || value is string { Length: 0 }) continue;
            var column = columnNames.TryGetValue(key, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
                ? mapped.Trim() : key;
            result[column] = value is DateTime dt ? dt.ToUniversalTime().ToString("o") : value;
        }
        return result;
    }

    public static string InboundFileName(InboundFax f, string ext) =>
        Safe($"{f.ReceivedUtc.ToLocalTime():yyyy-MM-dd HHmmss} from {f.CallerNumber ?? f.RemoteStationId ?? "unknown"} " +
             $"({f.Document.PageCount}p){ext}");

    public static string OutboundFileName(FaxJob j, string ext) =>
        Safe($"{j.CreatedUtc.ToLocalTime():yyyy-MM-dd HHmmss} to {j.Destination} {j.Id[..6]}{ext}");

    /// <summary>Removes characters SharePoint does not allow in file names.</summary>
    public static string Safe(string name) => BadChars().Replace(name, "_").Trim().TrimEnd('.');

    [GeneratedRegex("[\"*:<>?/\\\\|#%~&{}]")]
    private static partial Regex BadChars();
}
