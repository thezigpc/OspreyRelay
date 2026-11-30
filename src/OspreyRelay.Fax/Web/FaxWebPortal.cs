using System.Drawing.Printing;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Fax.Logging;
using OspreyRelay.Fax.Rendering;

namespace OspreyRelay.Fax.Web;

/// <summary>
/// Local-network fax portal: received-fax log with search, fax detail with delivery results,
/// view/download PDF, reprint to an installed printer. Built on Windows' own HTTP server
/// (http.sys) so no extra runtime is needed, and users sign in with Windows (Kerberos/NTLM).
/// Every view, download and print is written to the relay log with the user's name.
/// </summary>
public sealed class FaxWebPortal : IAsyncDisposable
{
    private readonly FaxPortalConfig _cfg;
    private readonly FaxArchive _archive;
    private readonly RelayLogger _logger;
    private readonly string _product;
    private readonly byte[] _csrfKey = RandomNumberGenerator.GetBytes(32);
    private HttpListener? _listener;
    private Task? _loop;

    public FaxWebPortal(FaxPortalConfig cfg, FaxArchive archive, RelayLogger logger, string productName)
    {
        _cfg = cfg;
        _archive = archive;
        _logger = logger;
        _product = productName;
    }

    public string Url => $"http://{(_cfg.BindAddress is "+" or "*" ? Environment.MachineName.ToLowerInvariant() : _cfg.BindAddress)}:{_cfg.Port}/";

    public void Start()
    {
        var listener = new HttpListener { AuthenticationSchemes = AuthenticationSchemes.Negotiate };
        listener.Prefixes.Add($"http://{_cfg.BindAddress}:{_cfg.Port}/");
        try { listener.Start(); }
        catch (HttpListenerException ex) when (ex.ErrorCode == 5)
        {
            throw new InvalidOperationException(
                $"Windows refused to open the fax portal on port {_cfg.Port}. Run the relay as the Windows Service " +
                $"(or as administrator), or reserve the address: netsh http add urlacl url=http://{_cfg.BindAddress}:{_cfg.Port}/ user=Everyone");
        }
        catch (HttpListenerException ex) when (ex.ErrorCode is 32 or 183)
        {
            throw new InvalidOperationException($"Port {_cfg.Port} is already in use. Choose another port for the fax portal.");
        }
        _listener = listener;
        _loop = Task.Run(AcceptLoop);
        _logger.Info($"Fax portal: {Url}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_listener == null) return;
        try { _listener.Stop(); _listener.Close(); } catch { }
        if (_loop != null) try { await _loop; } catch { }
        _listener = null;
    }

    private async Task AcceptLoop()
    {
        while (_listener?.IsListening == true)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            res.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'unsafe-inline' 'self'; frame-ancestors 'self'; object-src 'self'";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers["Cache-Control"] = "no-store";

            if (!SourceAllowed(req.RemoteEndPoint?.Address))
            {
                await Send(res, 403, Page("Not allowed", "<p>This computer is not allowed to use the fax portal.</p>"));
                return;
            }
            if (ctx.User?.Identity is not WindowsIdentity { IsAuthenticated: true } id || !UserAllowed(ctx.User))
            {
                await Send(res, 403, Page("Not allowed", "<p>Your Windows account is not allowed to use the fax portal. Ask your administrator to add you to the fax group.</p>"));
                return;
            }
            var user = id.Name;
            var path = req.Url?.AbsolutePath ?? "/";

            if (req.HttpMethod == "GET" && path == "/")
                await Send(res, 200, ListPage(req.QueryString["q"]));
            else if (req.HttpMethod == "GET" && path.StartsWith("/fax/") && path.EndsWith(".pdf"))
            {
                var faxId = path[5..^4];
                var pdf = _archive.GetPdf(faxId);
                if (pdf == null) { await Send(res, 404, Page("Not found", "<p>That fax was not found.</p>")); return; }
                bool download = req.QueryString["download"] == "1";
                res.ContentType = "application/pdf";
                res.Headers["Content-Disposition"] = $"{(download ? "attachment" : "inline")}; filename=\"fax-{faxId}.pdf\"";
                _logger.Info($"Fax portal: {user} {(download ? "downloaded" : "viewed")} fax {faxId}");
                res.ContentLength64 = pdf.Length;
                await res.OutputStream.WriteAsync(pdf);
                res.Close();
            }
            else if (req.HttpMethod == "GET" && path.StartsWith("/fax/"))
            {
                var faxId = path[5..];
                await Send(res, _archive.Get(faxId) == null ? 404 : 200, DetailPage(faxId, user, req.QueryString["msg"]));
            }
            else if (req.HttpMethod == "POST" && path.StartsWith("/fax/") && path.EndsWith("/print"))
                await Print(ctx, path[5..^6], user);
            else
                await Send(res, 404, Page("Not found", "<p>Page not found.</p>"));
        }
        catch (Exception ex)
        {
            _logger.Error($"Fax portal: {ex.Message}");
            try { await Send(res, 500, Page("Error", "<p>Something went wrong. The details are in the relay log.</p>")); } catch { }
        }
    }

    private async Task Print(HttpListenerContext ctx, string faxId, string user)
    {
        string body;
        using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync();
        var form = System.Web.HttpUtility.ParseQueryString(body);

        // Cross-site protection: the form token is tied to this user and this run of the relay.
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(form["token"] ?? ""), Encoding.ASCII.GetBytes(Token(user))))
        {
            await Send(ctx.Response, 400, Page("Expired", "<p>The page expired. Go back, reload and try again.</p>"));
            return;
        }
        var printer = form["printer"] ?? "";
        var tiff = _archive.GetTiff(faxId);
        string msg;
        if (tiff == null) msg = "That fax was not found.";
        else if (!InstalledPrinters().Contains(printer)) msg = "Choose one of the listed printers.";
        else
        {
            try
            {
                FaxImaging.Print(tiff, printer, $"Fax {faxId}");
                _logger.Info($"Fax portal: {user} printed fax {faxId} on {printer}");
                msg = $"Sent to {printer}.";
            }
            catch (Exception ex) { msg = "Printing failed: " + ex.Message; }
        }
        ctx.Response.StatusCode = 303;
        ctx.Response.RedirectLocation = $"/fax/{Uri.EscapeDataString(faxId)}?msg={Uri.EscapeDataString(msg)}";
        ctx.Response.Close();
    }

    // ── Pages ────────────────────────────────────────────────────────────────

    private string ListPage(string? q)
    {
        var rows = new StringBuilder();
        foreach (var r in _archive.List(q))
        {
            var from = H(r.CallerNumber ?? r.StationId ?? "unknown") + (r.CallerName is { Length: > 0 } n ? $"<br><span class=dim>{H(n)}</span>" : "");
            var status = r.Partial ? "<span class=bad>Incomplete</span>"
                : r.Deliveries.Any(d => !d.Ok) ? "<span class=warn>Delivered with errors</span>"
                : r.Rule == null ? "<span class=warn>Unrouted</span>" : "<span class=ok>Delivered</span>";
            rows.Append($"<tr><td>{r.ReceivedUtc.ToLocalTime():yyyy-MM-dd HH:mm}</td><td>{from}</td>" +
                        $"<td>{H(r.CalledUser ?? r.CalledNumber ?? "")}</td><td>{H(r.Gateway ?? "")}</td><td>{r.Pages}</td>" +
                        $"<td>{status}</td><td><a href=\"/fax/{r.Id}\">Open</a> · <a href=\"/fax/{r.Id}.pdf?download=1\">PDF</a></td></tr>");
        }
        var table = rows.Length == 0
            ? "<p class=dim>No faxes yet.</p>"
            : $"<table><tr><th>Received</th><th>From</th><th>To</th><th>Line</th><th>Pages</th><th>Status</th><th></th></tr>{rows}</table>";
        return Page("Received faxes",
            $"<form method=get class=search><input name=q value=\"{H(q ?? "")}\" placeholder=\"Search number, name, line…\"> <button>Search</button></form>{table}");
    }

    private string DetailPage(string faxId, string user, string? msg)
    {
        var r = _archive.Get(faxId);
        if (r == null) return Page("Not found", "<p>That fax was not found.</p>");
        _logger.Info($"Fax portal: {user} opened fax {faxId}");

        var deliveries = string.Join("", r.Deliveries.Select(d =>
            $"<li>{(d.Ok ? "<span class=ok>✓</span>" : "<span class=bad>✗</span>")} {H(d.Kind)}: {H(d.Ok ? d.Target : d.Error ?? "")}</li>"));
        var printers = string.Join("", InstalledPrinters().Select(p => $"<option>{H(p)}</option>"));
        var info =
            $"<dl><dt>Received</dt><dd>{r.ReceivedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}</dd>" +
            $"<dt>From</dt><dd>{H(r.CallerNumber ?? "unknown")}{(r.CallerName is { Length: > 0 } n ? $" ({H(n)})" : "")}</dd>" +
            $"<dt>Station ID</dt><dd>{H(r.StationId ?? "-")}</dd>" +
            $"<dt>To</dt><dd>{H(r.CalledUser ?? r.CalledNumber ?? "-")}{(r.DivertedFrom is { Length: > 0 } dv ? $" (forwarded from {H(dv)})" : "")}</dd>" +
            $"<dt>Line</dt><dd>{H(r.Gateway ?? "-")}</dd>" +
            $"<dt>Pages</dt><dd>{r.Pages}{(r.Partial ? " <span class=bad>— incomplete, the call ended early</span>" : "")}</dd>" +
            $"<dt>Rule</dt><dd>{H(r.Rule ?? "none (unrouted)")}</dd></dl>" +
            $"<h3>Delivered to</h3><ul>{deliveries}</ul>";
        var actions =
            $"<p><a class=btn href=\"/fax/{r.Id}.pdf?download=1\">Download PDF</a></p>" +
            (printers.Length == 0 ? "" :
             $"<form method=post action=\"/fax/{r.Id}/print\"><input type=hidden name=token value=\"{Token(user)}\">" +
             $"<select name=printer>{printers}</select> <button>Print</button></form>") +
            (msg is { Length: > 0 } ? $"<p class=msg>{H(msg)}</p>" : "");
        return Page($"Fax from {r.CallerNumber ?? r.StationId ?? "unknown"}",
            $"<p><a href=\"/\">← All faxes</a></p><div class=detail><div>{info}{actions}</div>" +
            $"<object data=\"/fax/{r.Id}.pdf\" type=\"application/pdf\"><a href=\"/fax/{r.Id}.pdf\">Open the PDF</a></object></div>");
    }

    private string Page(string title, string body) =>
        $"<!doctype html><html lang=en><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
        $"<title>{H(title)} — {H(_product)}</title><style>{Css}</style></head><body>" +
        $"<header><b>{H(_product)}</b> · Fax</header><main><h1>{H(title)}</h1>{body}</main></body></html>";

    private const string Css =
        "body{font:15px/1.45 'Segoe UI',system-ui,sans-serif;margin:0;color:#1c1c1c;background:#f6f5f2}" +
        "header{background:#2d2314;color:#f0e6d2;padding:10px 20px}main{padding:16px 20px;max-width:1200px}" +
        "h1{font-size:22px;font-weight:600}table{border-collapse:collapse;width:100%;background:#fff}" +
        "th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #e4e0d8;vertical-align:top}th{background:#efebe3}" +
        ".dim{color:#6b6b6b}.ok{color:#1d6b35}.warn{color:#8a5a00}.bad{color:#a12020}.msg{background:#fff6dc;padding:8px}" +
        ".search input{width:280px;padding:6px}button,.btn{padding:6px 14px;background:#2d2314;color:#fff;border:0;text-decoration:none;cursor:pointer}" +
        ".detail{display:grid;grid-template-columns:340px 1fr;gap:20px}object{width:100%;height:80vh;background:#fff}" +
        "dt{color:#6b6b6b;font-size:13px}dd{margin:0 0 8px}" +
        "@media(max-width:800px){.detail{grid-template-columns:1fr}}@media(prefers-color-scheme:dark){body{background:#1b1a18;color:#e8e4dc}" +
        "table,object{background:#24221f}th{background:#2e2b27}th,td{border-color:#3a3631}.dim,dt{color:#a09a90}.msg{background:#3a3220}}";

    // ── Access ───────────────────────────────────────────────────────────────

    private bool UserAllowed(IPrincipal user) =>
        _cfg.AllowedGroups.Count == 0 || _cfg.AllowedGroups.Any(g => !string.IsNullOrWhiteSpace(g) && user.IsInRole(g.Trim()));

    private bool SourceAllowed(IPAddress? ip)
    {
        if (_cfg.AllowedSources.Count == 0 || ip == null) return _cfg.AllowedSources.Count == 0;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var s in _cfg.AllowedSources)
        {
            var parts = s.Trim().Split('/');
            if (!IPAddress.TryParse(parts[0], out var net)) continue;
            if (parts.Length == 1 ? net.Equals(ip) : new IPNetwork(net, int.Parse(parts[1])).Contains(ip)) return true;
        }
        return false;
    }

    private string Token(string user) =>
        Convert.ToHexString(HMACSHA256.HashData(_csrfKey, Encoding.UTF8.GetBytes(user)))[..32];

    private static List<string> InstalledPrinters()
    {
        try { return PrinterSettings.InstalledPrinters.Cast<string>().ToList(); } catch { return new(); }
    }

    private static string H(string s) => WebUtility.HtmlEncode(s);

    private static async Task Send(HttpListenerResponse res, int status, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        res.StatusCode = status;
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}
