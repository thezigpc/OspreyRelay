using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Transport;

/// <summary>
/// A way of putting faxes on, and taking them off, a phone line.
/// Implementations: Windows Fax Service (serial/USB modem), SIP with T.38 (+ G.711 fallback),
/// and possibly cloud fax APIs. The rest of the fax module only talks to this interface.
///
/// Contract:
///  - StartAsync must throw with a human-readable message if the transport cannot come up
///    (port in use, modem missing, SIP registration refused) — the service logs it as the
///    startup failure reason, same as the SMTP listener.
///  - SendAsync performs exactly one attempt. Retries and scheduling belong to the queue.
///    It must not throw for line-level failures (busy, no answer, training failed); it returns
///    a FaxResult with Retryable set appropriately. Throw only for programming/config errors.
///  - FaxReceived is raised once per completed inbound fax, including partial receptions
///    (with whatever pages arrived). Handlers may be slow; transports must not block a line on them.
/// </summary>
public interface IFaxTransport : IAsyncDisposable
{
    /// <summary>Name shown in the UI and logs, e.g. "Modem (COM3)" or "SIP trunk: Telnyx".</summary>
    string Name { get; }

    /// <summary>How many calls this transport can run at once (modem lines, SIP channel limit).</summary>
    int MaxConcurrentCalls { get; }

    bool CanSend { get; }
    bool CanReceive { get; }

    Task StartAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);

    Task<FaxResult> SendAsync(FaxJob job, CancellationToken ct);

    event Func<InboundFax, Task>? FaxReceived;
}
