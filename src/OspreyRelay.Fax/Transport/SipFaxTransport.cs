using System.Net;
using System.Net.Sockets;
using FaxRouter.Sip;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Transport;

/// <summary>
/// T.38 / G.711 fax over SIP, using FaxRouter's endpoint. One instance serves every configured
/// gateway: one SIP socket, calls accepted only from the gateways' addresses, outbound calls sent
/// to the gateway the queue chose (<see cref="FaxJob.AttemptGateway"/>).
/// </summary>
public sealed class SipFaxTransport : IFaxTransport
{
    private readonly FaxConfig _cfg;
    private readonly RelayLogger _logger;
    private readonly string _workDir;
    private FaxEndpoint? _endpoint;

    public SipFaxTransport(FaxConfig cfg, RelayLogger logger, string workDir)
    {
        _cfg = cfg;
        _logger = logger;
        _workDir = workDir;
    }

    public string Name => "SIP / T.38";
    public int MaxConcurrentCalls => _cfg.Gateways.Where(g => g.Enabled).Sum(g => Math.Max(1, g.MaxConcurrentCalls));
    public bool CanSend => true;
    public bool CanReceive => true;

    public event Func<InboundFax, Task>? FaxReceived;

    public async Task StartAsync(CancellationToken ct)
    {
        var peers = new List<FaxPeer>();
        foreach (var gw in _cfg.Gateways.Where(g => g.Enabled))
            peers.AddRange(await ResolvePeersAsync(gw, ct));
        if (peers.Count == 0)
            throw new InvalidOperationException("Fax is enabled but no gateway is configured. Add a gateway under Fax settings.");

        var listen = IPAddress.Parse(_cfg.SipBindAddress);
        // Listening on every address: tell gateways the address this machine reaches them from.
        IPAddress? advertised = null;
        if (listen.Equals(IPAddress.Any))
        {
            advertised = LocalAddressTowards(peers[0].Address)
                ?? throw new InvalidOperationException(
                    $"Can't work out which of this computer's addresses reaches the gateway at {peers[0].Address}. " +
                    "Enter this computer's IP address under Fax → General → Listen on address.");
            _logger.Info($"Fax: gateways will be told to send media to {advertised}");
        }

        var options = new FaxEndpointOptions
        {
            Listen = new IPEndPoint(listen, _cfg.SipPort),
            AdvertisedAddress = advertised,
            T38ReinviteAfter = _cfg.T38ReinviteSeconds > 0 ? TimeSpan.FromSeconds(_cfg.T38ReinviteSeconds) : null,
            Peers = peers,
            ReceiveDirectory = Path.Combine(_workDir, "rx"),
            LocalIdent = string.IsNullOrWhiteSpace(_cfg.StationId) ? "Osprey Relay" : _cfg.StationId,
            Log = msg => _logger.Debug("SIP: " + msg),
            Ecm = _cfg.Ecm,
            T38MaxBitRate = _cfg.MaxBitRate <= 9600 ? 9600 : 14400,
            // The fax engine's own trace (each T.30 message sent and received). It only reaches the
            // log while Debug is on; the lines are few, so it is always produced.
            SpanDspLogLevel = SpanDsp.Interop.SpanLog.Flow | SpanDsp.Interop.SpanLog.ShowProtocol | SpanDsp.Interop.SpanLog.ShowTag,
        };
        SpanDsp.Interop.SpanLog.SetSink(line => _logger.Debug("FAX: " + line));
        _logger.Info($"Fax: error correction {(_cfg.Ecm ? "on" : "off")}, up to {options.T38MaxBitRate} bps, " +
                     (options.T38ReinviteAfter is { } after ? $"asks for T.38 after {after.TotalSeconds:0}s" : "waits for the gateway to switch to T.38"));
        Directory.CreateDirectory(options.ReceiveDirectory);

        _endpoint = new FaxEndpoint(options);
        // The endpoint raises this on its media thread; hand off so the line is free at once.
        _endpoint.IncomingFaxCompleted += (call, result) => _ = Task.Run(() => OnIncomingSafe(call, result));
        try
        {
            await _endpoint.StartAsync(ct);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new InvalidOperationException(
                $"SIP port {_cfg.SipPort} is already in use (another PBX, softphone or fax program?). Change it in Fax settings.", ex);
        }
        _logger.Info($"Fax: listening for SIP on {_cfg.SipBindAddress}:{_cfg.SipPort} " +
                     $"({string.Join(", ", _cfg.Gateways.Where(g => g.Enabled).Select(g => g.Name))})");
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_endpoint == null) return;
        await _endpoint.StopAsync(ct);
        await _endpoint.DisposeAsync();
        _endpoint = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    public async Task<FaxResult> SendAsync(FaxJob job, CancellationToken ct)
    {
        if (_endpoint == null) throw new InvalidOperationException("The fax transport is not started.");
        var gw = _cfg.Gateways.FirstOrDefault(g => g.Name.Equals(job.AttemptGateway, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException($"Gateway '{job.AttemptGateway}' is not configured.");

        // The SIP stack sends from a file; keep one per attempt and remove it afterwards.
        var tiff = Path.Combine(_workDir, "tx", $"{job.Id}-{job.Attempts}.tif");
        Directory.CreateDirectory(Path.GetDirectoryName(tiff)!);
        await File.WriteAllBytesAsync(tiff, job.Document.Tiff, ct);
        try
        {
            var callerId = job.CallerId ?? (string.IsNullOrWhiteSpace(gw.CallerId) ? null : gw.CallerId);
            var r = await _endpoint.SendFaxAsync(gw.Name, job.DialString ?? job.Destination, tiff, callerId,
                string.IsNullOrWhiteSpace(_cfg.StationId) ? null : _cfg.StationId, ct);
            return new FaxResult(r.Success, r.Pages, r.Duration, r.RemoteIdent, r.Retryable,
                r.Success ? null : Describe(r));
        }
        finally
        {
            try { File.Delete(tiff); } catch { }
        }
    }

    /// <summary>A failure in words someone can act on, with the raw reason kept for support.</summary>
    private static string Describe(SendResult r)
    {
        var raw = $"{r.Reason}{(r.SipStatus is { } s ? $" (SIP {s})" : "")}";
        // The gateway answered, but no fax machine was ever heard.
        if (r.SipStatus == 200 && r.Pages == 0 && r.Reason.Contains("initial communication", StringComparison.OrdinalIgnoreCase))
            return "The gateway answered but no fax machine was heard. The number may not have been dialled " +
                   "(check the gateway's dial format and that it dials in one stage), nobody answered, or it isn't a fax line. " +
                   $"[{raw}; {(r.UsedT38 ? "T.38" : "audio, never switched to T.38")}; {r.Duration.TotalSeconds:0}s]";
        return $"{raw} [{(r.UsedT38 ? "T.38" : "audio")}, {r.Duration.TotalSeconds:0}s]";
    }

    /// <summary>The local address the OS would use to reach <paramref name="remote"/> (no packet is sent).</summary>
    private static IPAddress? LocalAddressTowards(IPAddress remote)
    {
        try
        {
            using var probe = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(remote, 5060);
            var local = (probe.LocalEndPoint as IPEndPoint)?.Address;
            return local == null || local.Equals(IPAddress.Any) ? null : local;
        }
        catch (SocketException) { return null; }
    }

    private async Task OnIncomingSafe(InboundCallInfo call, ReceiveResult result)
    {
        try { await OnIncoming(call, result); }
        catch (Exception ex) { _logger.Error($"Fax from {call.CallerNumber ?? call.From}: delivery failed: {ex.Message}"); }
    }

    private async Task OnIncoming(InboundCallInfo call, ReceiveResult result)
    {
        if (FaxReceived == null) return;
        byte[] data;
        try { data = await File.ReadAllBytesAsync(result.TiffPath); }
        catch (Exception ex)
        {
            _logger.Error($"Fax from {call.CallerNumber ?? call.From}: received but the file can't be read: {ex.Message}");
            return;
        }

        var fax = new InboundFax
        {
            Document       = new FaxDocument { Tiff = data, PageCount = result.Pages },
            CalledNumber   = call.ToUser ?? call.DialedUser,
            CalledUser     = call.DialedUser,
            CallerNumber   = call.CallerNumber,
            // Many gateways repeat the number as the display name; keep only a real name.
            CallerName     = call.CallerName == call.CallerNumber ? null : call.CallerName,
            DivertedFrom   = call.OriginalTarget,
            RemoteStationId = result.RemoteIdent,
            LineName       = GatewayName(call.PeerName),
            Duration       = result.Duration,
            Partial        = result.Partial || !result.Success,
        };
        try { await FaxReceived(fax); }
        finally { try { File.Delete(result.TiffPath); } catch { } }
    }

    // A gateway with several allowed source ranges becomes several peers: "Name", "Name#2", ...
    private static string GatewayName(string peer) => peer.Split('#')[0];

    private static async Task<List<FaxPeer>> ResolvePeersAsync(SipFaxGateway gw, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(gw.Host, out var ip)
            ? new[] { ip }
            : (await Dns.GetHostAddressesAsync(gw.Host, ct)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (addresses.Length == 0)
            throw new InvalidOperationException($"Gateway '{gw.Name}': can't resolve '{gw.Host}'.");

        var peers = new List<FaxPeer> { new(gw.Name, addresses[0], gw.Port) { Host = IPAddress.TryParse(gw.Host, out _) ? null : gw.Host } };
        int n = 2;
        foreach (var src in gw.AllowedSources.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var parts = src.Trim().Split('/');
            if (!IPAddress.TryParse(parts[0], out var a))
                throw new InvalidOperationException($"Gateway '{gw.Name}': '{src}' is not an IP address or CIDR range.");
            int prefix = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : -1;
            peers.Add(new FaxPeer($"{gw.Name}#{n++}", a, gw.Port, prefix));
        }
        return peers;
    }
}
