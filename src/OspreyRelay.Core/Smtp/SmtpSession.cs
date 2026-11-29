using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OspreyRelay.Core.Logging;

namespace OspreyRelay.Core.Smtp;

public class SmtpSession
{
    private static readonly Encoding Latin1 = Encoding.GetEncoding("iso-8859-1");

    // A device that goes silent mid-session would otherwise hold its connection open forever
    // (socket ReceiveTimeout does not apply to async reads).
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private const int MaxAuthFailures = 3;

    private readonly TcpClient _client;
    private readonly MessageProcessor _processor;
    private readonly RelayLogger _logger;
    private readonly long _maxMessageBytes;
    private readonly SmtpAuthOptions? _auth;
    private readonly string _remote;

    private string _envelopeFrom = "";
    private List<string> _envelopeTo = new();
    private bool _authenticated;
    private int _authFailures;

    /// <param name="auth">When non-null, clients must authenticate before sending mail.</param>
    public SmtpSession(TcpClient client, MessageProcessor processor, RelayLogger logger,
        long maxMessageBytes = 26_214_400 /* 25 MB */, SmtpAuthOptions? auth = null)
    {
        _client = client;
        _processor = processor;
        _logger = logger;
        _maxMessageBytes = maxMessageBytes;
        _auth = auth;
        _remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
    }

    public async Task RunAsync(CancellationToken serverCt)
    {
        _client.SendTimeout = 30_000;

        // Cancelled either by server shutdown or by the idle timer, which is re-armed before every read.
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);

        try
        {
            await RunCoreAsync(idleCts, idleCts.Token);
        }
        catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
        {
            _logger.Warning(
                $"Closed idle SMTP connection from {_remote} (no data for {IdleTimeout.TotalMinutes:F0} min).");
        }
    }

    private async Task RunCoreAsync(CancellationTokenSource idleCts, CancellationToken ct)
    {
        await using var stream = _client.GetStream();
        using var reader = new StreamReader(stream, Latin1,
            detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Latin1,
            bufferSize: 4096, leaveOpen: true)
        { NewLine = "\r\n", AutoFlush = true };

        await writer.WriteLineAsync("220 relay.local ESMTP Osprey Relay");

        while (!ct.IsCancellationRequested)
        {
            string? line;
            idleCts.CancelAfter(IdleTimeout);
            try { line = await reader.ReadLineAsync(ct); }
            catch (OperationCanceledException) { throw; }
            catch { break; }
            if (line == null) break;

            var spaceIdx = line.IndexOf(' ');
            var verb = (spaceIdx < 0 ? line : line[..spaceIdx]).ToUpperInvariant().Trim();
            var arg  = spaceIdx < 0 ? "" : line[(spaceIdx + 1)..].Trim();

            switch (verb)
            {
                case "EHLO":
                case "HELO":
                    _envelopeFrom = "";
                    _envelopeTo.Clear();
                    await writer.WriteLineAsync($"250-relay.local Hello {arg}");
                    await writer.WriteLineAsync($"250-SIZE {_maxMessageBytes}");
                    await writer.WriteLineAsync("250-8BITMIME");
                    if (_auth != null)
                        await writer.WriteLineAsync("250-AUTH PLAIN LOGIN");
                    await writer.WriteLineAsync("250 PIPELINING");
                    break;

                case "AUTH":
                    if (!await HandleAuthAsync(arg, reader, writer, idleCts, ct))
                        return; // too many failures — drop the connection
                    break;

                case "MAIL":
                    if (!await RequireAuthAsync(writer)) break;
                    _envelopeFrom = ExtractAddress(arg);
                    _envelopeTo.Clear();
                    await writer.WriteLineAsync("250 OK");
                    break;

                case "RCPT":
                    if (!await RequireAuthAsync(writer)) break;
                    _envelopeTo.Add(ExtractAddress(arg));
                    await writer.WriteLineAsync("250 OK");
                    break;

                case "DATA":
                    if (!await RequireAuthAsync(writer)) break;
                    if (_envelopeTo.Count == 0)
                    {
                        await writer.WriteLineAsync("503 Need RCPT before DATA");
                        break;
                    }
                    await writer.WriteLineAsync("354 End data with <CRLF>.<CRLF>");
                    var (raw, tooLarge, receivedBytes) = await ReadDataAsync(reader, idleCts, ct);
                    // Delivery can legitimately outlast the idle window (large uploads, throttling).
                    idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    await ProcessEmailAsync(raw, tooLarge, receivedBytes, writer, ct);
                    break;

                case "RSET":
                    _envelopeFrom = "";
                    _envelopeTo.Clear();
                    await writer.WriteLineAsync("250 OK");
                    break;

                case "NOOP":
                    await writer.WriteLineAsync("250 OK");
                    break;

                case "QUIT":
                    await writer.WriteLineAsync("221 Bye");
                    return;

                default:
                    await writer.WriteLineAsync($"500 Command '{Sanitize(verb)}' not recognized");
                    break;
            }
        }
    }

    // ── AUTH ──────────────────────────────────────────────────────────────────

    private async Task<bool> RequireAuthAsync(StreamWriter writer)
    {
        if (_auth == null || _authenticated) return true;
        await writer.WriteLineAsync("530 5.7.0 Authentication required");
        return false;
    }

    /// <summary>
    /// Handles AUTH PLAIN and AUTH LOGIN. Returns false when the connection should be dropped.
    /// </summary>
    private async Task<bool> HandleAuthAsync(
        string arg, StreamReader reader, StreamWriter writer,
        CancellationTokenSource idleCts, CancellationToken ct)
    {
        if (_auth == null)
        {
            await writer.WriteLineAsync("503 5.5.1 Authentication not enabled");
            return true;
        }
        if (_authenticated)
        {
            await writer.WriteLineAsync("503 5.5.1 Already authenticated");
            return true;
        }

        var parts     = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var mechanism = parts.Length > 0 ? parts[0].ToUpperInvariant() : "";
        var initial   = parts.Length > 1 ? parts[1].Trim() : null;

        async Task<string?> PromptAsync(string challenge)
        {
            await writer.WriteLineAsync($"334 {challenge}");
            idleCts.CancelAfter(IdleTimeout);
            return await reader.ReadLineAsync(ct);
        }

        const string Cancelled = "501 5.7.0 Authentication cancelled";
        string? user, pass;

        switch (mechanism)
        {
            case "PLAIN":
            {
                var response = initial ?? await PromptAsync("");
                if (response is null or "*") { await writer.WriteLineAsync(Cancelled); return true; }

                // RFC 4616: [authzid] NUL authcid NUL passwd
                var fields = DecodeBase64(response)?.Split('\0');
                if (fields is not { Length: 3 })
                {
                    await writer.WriteLineAsync("501 5.5.2 Malformed AUTH PLAIN response");
                    return true;
                }
                user = fields[1];
                pass = fields[2];
                break;
            }

            case "LOGIN":
            {
                var u = initial ?? await PromptAsync("VXNlcm5hbWU6"); // base64 "Username:"
                if (u is null or "*") { await writer.WriteLineAsync(Cancelled); return true; }
                var p = await PromptAsync("UGFzc3dvcmQ6");            // base64 "Password:"
                if (p is null or "*") { await writer.WriteLineAsync(Cancelled); return true; }

                user = DecodeBase64(u);
                pass = DecodeBase64(p);
                if (user == null || pass == null)
                {
                    await writer.WriteLineAsync("501 5.5.2 Malformed AUTH LOGIN response");
                    return true;
                }
                break;
            }

            default:
                await writer.WriteLineAsync("504 5.5.4 Unsupported authentication mechanism");
                return true;
        }

        if (CredentialsMatch(user, pass))
        {
            _authenticated = true;
            await writer.WriteLineAsync("235 2.7.0 Authentication successful");
            return true;
        }

        _authFailures++;
        _logger.Warning($"SMTP authentication failed for '{Sanitize(user)}' from {_remote}");
        if (_authFailures >= MaxAuthFailures)
        {
            await writer.WriteLineAsync("421 4.7.0 Too many failed authentication attempts");
            return false;
        }
        await writer.WriteLineAsync("535 5.7.8 Authentication credentials invalid");
        return true;
    }

    private bool CredentialsMatch(string user, string pass)
    {
        // Authentication switched on with a blank username or password must never match anything.
        if (string.IsNullOrEmpty(_auth!.Username) || string.IsNullOrEmpty(_auth.Password)) return false;

        var userOk = string.Equals(user, _auth.Username, StringComparison.OrdinalIgnoreCase);
        var passOk = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(pass), Encoding.UTF8.GetBytes(_auth.Password));
        return userOk & passOk;
    }

    private static string? DecodeBase64(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value.Trim())); }
        catch (FormatException) { return null; }
    }

    // ── DATA ──────────────────────────────────────────────────────────────────

    private async Task<(byte[] data, bool tooLarge, long bytesReceived)>
        ReadDataAsync(StreamReader reader, CancellationTokenSource idleCts, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        bool tooLarge = false;
        long totalReceived = 0;

        while (true)
        {
            idleCts.CancelAfter(IdleTimeout);
            var line = await reader.ReadLineAsync(ct)
                ?? throw new EndOfStreamException("Client closed during DATA");

            if (line == ".") break;
            if (line.StartsWith("..")) line = line[1..];

            var bytes = Latin1.GetBytes(line + "\r\n");
            totalReceived += bytes.Length;

            if (!tooLarge)
            {
                await ms.WriteAsync(bytes, ct);
                if (ms.Length > _maxMessageBytes)
                {
                    tooLarge = true;
                    ms.SetLength(0);
                }
            }
        }

        return (tooLarge ? Array.Empty<byte>() : ms.ToArray(), tooLarge, totalReceived);
    }

    private async Task ProcessEmailAsync(
        byte[] rawData, bool tooLarge, long receivedBytes,
        StreamWriter writer, CancellationToken ct)
    {
        if (tooLarge)
        {
            var sizeMb  = receivedBytes / 1024.0 / 1024.0;
            var limitMb = _maxMessageBytes / 1024.0 / 1024.0;
            _logger.Warning(
                $"Rejected oversized message: {sizeMb:F1} MB (limit {limitMb:F0} MB) " +
                $"from {_envelopeFrom}");
            await writer.WriteLineAsync(
                $"552 5.3.4 Message too large ({sizeMb:F1} MB). " +
                $"Relay limit is {limitMb:F0} MB.");
            _envelopeFrom = "";
            _envelopeTo.Clear();
            return;
        }

        try
        {
            var email = new ReceivedEmail
            {
                EnvelopeFrom = _envelopeFrom,
                EnvelopeTo   = new List<string>(_envelopeTo),
                RawData      = rawData,
                Authenticated = _authenticated
            };

            var result = await _processor.ProcessAsync(email, ct);

            await writer.WriteLineAsync(
                $"{result.SmtpCode} {Sanitize(result.SmtpMessage)}");
        }
        catch (Exception ex)
        {
            _logger.Error($"Session error: {ex.Message}");
            await writer.WriteLineAsync($"421 Service temporarily unavailable: {Sanitize(ex.Message)}");
        }
        finally
        {
            _envelopeFrom = "";
            _envelopeTo.Clear();
        }
    }

    private static string ExtractAddress(string arg)
    {
        var lt = arg.IndexOf('<');
        var gt = arg.IndexOf('>');
        if (lt >= 0 && gt > lt) return arg[(lt + 1)..gt];
        var colon = arg.IndexOf(':');
        return (colon >= 0 ? arg[(colon + 1)..] : arg).Trim();
    }

    private static string Sanitize(string msg) =>
        new string(msg.Where(c => c >= 32 && c < 127).ToArray());
}
