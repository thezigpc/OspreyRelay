using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Fax.Logging;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.M365.Graph;

/// <summary>
/// Keeps the fax logs in SharePoint document libraries: each fax is a file (PDF, or the fax TIFF)
/// with columns for caller ID, pages, status and so on. Missing columns are created on first use
/// unless the library maps the fields onto existing columns.
///
/// Needs Sites.ReadWrite.All (already granted by the setup wizard), or Sites.Selected with write
/// access to the log site.
/// </summary>
public sealed class SharePointFaxLog : IFaxLog
{
    private const string GraphBase = "https://graph.microsoft.com/v1.0";
    private const int SimpleUploadMaxBytes = 4 * 1024 * 1024;
    private const int ChunkSize = 5 * 1024 * 1024;   // multiple of 320 KiB, as Graph requires

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    private readonly ConfigManager _config;
    private readonly Func<CancellationToken, Task<string>> _token;
    private readonly RelayLogger _logger;
    private readonly HashSet<string> _columnsChecked = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <param name="token">Returns a Graph access token (e.g. GraphMailSender.GetAccessTokenAsync).</param>
    public SharePointFaxLog(ConfigManager config, Func<CancellationToken, Task<string>> token, RelayLogger logger)
    {
        _config = config;
        _token = token;
        _logger = logger;
    }

    public async Task LogInboundAsync(InboundFax fax, byte[]? pdf, CancellationToken ct)
    {
        var log = _config.Config.Fax.InboundLog;
        if (!log.Enabled || string.IsNullOrWhiteSpace(log.DriveId)) return;

        await EnsureColumnsAsync(log, FaxLogFields.InboundColumns, ct);

        var (data, ext) = pdf != null ? (pdf, ".pdf") : (fax.Document.Tiff, ".tif");
        var itemId = await UploadAsync(log, FaxLogFields.InboundFileName(fax, ext), data, ct);
        await SetFieldsAsync(log, itemId, FaxLogFields.Inbound(fax), ct);

        _logger.Info($"Fax log: inbound fax from {fax.CallerNumber ?? "unknown"} added to SharePoint");
    }

    public async Task LogOutboundAsync(FaxJob job, byte[]? sentPdf, CancellationToken ct)
    {
        var log = _config.Config.Fax.OutboundLog;
        if (!log.Enabled || string.IsNullOrWhiteSpace(log.DriveId)) return;

        await EnsureColumnsAsync(log, FaxLogFields.OutboundColumns, ct);

        if (job.LogItemId == null)
        {
            var (data, ext) = sentPdf != null ? (sentPdf, ".pdf") : (job.Document.Tiff, ".tif");
            job.LogItemId = await UploadAsync(log, FaxLogFields.OutboundFileName(job, ext), data, ct);
        }

        await SetFieldsAsync(log, job.LogItemId, FaxLogFields.Outbound(job), ct);
    }

    // ── Columns ──────────────────────────────────────────────────────────────

    private async Task EnsureColumnsAsync(FaxLibraryLog log, IReadOnlyList<FaxColumn> columns, CancellationToken ct)
    {
        if (!log.CreateColumns) return;

        await _lock.WaitAsync(ct);
        try
        {
            var key = log.DriveId + "|" + string.Join(",", columns.Select(c => c.Name));
            if (_columnsChecked.Contains(key)) return;

            // The library's list id and its site id.
            var list = await SendAsync(HttpMethod.Get, $"/drives/{log.DriveId}/list?$select=id,parentReference", null, ct);
            var listId = list?["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Library not found.");
            var siteId = list?["parentReference"]?["siteId"]?.GetValue<string>()
                         ?? throw new InvalidOperationException("Could not find the library's site.");

            var existing = await SendAsync(HttpMethod.Get, $"/sites/{siteId}/lists/{listId}/columns?$select=name", null, ct);
            var names = (existing?["value"]?.AsArray() ?? new JsonArray())
                .Select(c => c?["name"]?.GetValue<string>() ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var col in columns)
            {
                var name = log.ColumnNames.TryGetValue(col.Name, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
                    ? mapped.Trim() : col.Name;
                if (names.Contains(name)) continue;

                var body = new JsonObject { ["name"] = name, ["displayName"] = col.DisplayName };
                body[col.Type switch
                {
                    FaxColumnType.Number   => "number",
                    FaxColumnType.DateTime => "dateTime",
                    _                      => "text"
                }] = new JsonObject();

                await SendAsync(HttpMethod.Post, $"/sites/{siteId}/lists/{listId}/columns", body, ct);
                _logger.Info($"Fax log: created column '{col.DisplayName}' ({name})");
            }

            _columnsChecked.Add(key);
        }
        finally { _lock.Release(); }
    }

    // ── Files and fields ─────────────────────────────────────────────────────

    private async Task<string> UploadAsync(FaxLibraryLog log, string fileName, byte[] data, CancellationToken ct)
    {
        var folder = log.FolderPath.Trim().Trim('/');
        var path = string.Join('/', (folder.Length > 0 ? folder + "/" + fileName : fileName)
            .Split('/').Select(Uri.EscapeDataString));

        JsonNode? item;
        if (data.Length <= SimpleUploadMaxBytes)
        {
            // Uploading by path creates any missing folders.
            item = await SendAsync(HttpMethod.Put,
                $"/drives/{log.DriveId}/root:/{path}:/content?@microsoft.graph.conflictBehavior=rename",
                new ByteArrayContent(data), ct);
        }
        else
        {
            var session = await SendAsync(HttpMethod.Post,
                $"/drives/{log.DriveId}/root:/{path}:/createUploadSession",
                new JsonObject { ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "rename" } }, ct);
            var uploadUrl = session?["uploadUrl"]?.GetValue<string>()
                            ?? throw new InvalidOperationException("Upload session was not created.");
            item = await UploadChunksAsync(uploadUrl, data, ct);
        }

        return item?["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Upload returned no item id.");
    }

    private static async Task<JsonNode?> UploadChunksAsync(string uploadUrl, byte[] data, CancellationToken ct)
    {
        JsonNode? last = null;
        for (int offset = 0; offset < data.Length; offset += ChunkSize)
        {
            int len = Math.Min(ChunkSize, data.Length - offset);
            // The upload URL is pre-authorised; sending a bearer token to it is not allowed.
            using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ByteArrayContent(data, offset, len)
            };
            req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + len - 1, data.Length);

            using var resp = await Http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Upload failed: HTTP {(int)resp.StatusCode} — {GraphMailSender.TryParseGraphError(text) ?? text}");
            last = text.Length > 0 ? JsonNode.Parse(text) : null;
        }
        return last;
    }

    private async Task SetFieldsAsync(FaxLibraryLog log, string itemId, Dictionary<string, object?> fields, CancellationToken ct)
    {
        var columns = FaxLogFields.ToColumns(fields, log.ColumnNames);
        var body = JsonSerializer.SerializeToNode(columns)!;
        await SendAsync(HttpMethod.Patch, $"/drives/{log.DriveId}/items/{itemId}/listItem/fields", body, ct);
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string relativeUrl, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, GraphBase + relativeUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(ct));
        req.Content = body switch
        {
            null => null,
            HttpContent c => c,
            JsonNode n => new StringContent(n.ToJsonString(), Encoding.UTF8, "application/json"),
            _ => throw new ArgumentException("Unsupported body type", nameof(body))
        };
        if (body is ByteArrayContent bytes)
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var reason = GraphMailSender.TryParseGraphError(text) ?? text;
            if ((int)resp.StatusCode == 403)
                reason += " — the app needs write access to this SharePoint site.";
            throw new InvalidOperationException($"SharePoint {method} failed: HTTP {(int)resp.StatusCode} — {reason}");
        }
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }
}
