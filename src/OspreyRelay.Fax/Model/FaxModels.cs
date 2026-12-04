namespace OspreyRelay.Fax.Model;

/// <summary>
/// A fax document ready for transmission, or as received: one or more pages of
/// TIFF Class F (bilevel, CCITT G3/G4), which is what every transport speaks natively.
/// Rendering from PDF/images to this form happens before a job reaches a transport.
/// </summary>
public sealed class FaxDocument
{
    /// <summary>Multi-page TIFF Class F bytes.</summary>
    public required byte[] Tiff { get; init; }
    public required int PageCount { get; init; }
}

public enum FaxJobState { Queued, Dialing, Sending, Succeeded, Failed, Cancelled }

/// <summary>An outbound fax request. Created by the email→fax path, persisted by the queue
/// (as JSON beside the TIFF, which is why <see cref="Document"/> is not serialised).</summary>
public sealed class FaxJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Jobs created from the same email (one per destination) share a batch; the receipt
    /// is sent once every job in the batch has finished.</summary>
    public string BatchId { get; init; } = "";

    /// <summary>Destination in E.164 form (+15551234567) after dial rules were applied.</summary>
    public required string Destination { get; init; }

    /// <summary>Digits actually dialled, after the transport's dial plan (prefix, outside line, etc.).</summary>
    public string? DialString { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public FaxDocument Document { get; set; } = null!;

    /// <summary>Page count, stored so the job can be shown without loading its TIFF.</summary>
    public int Pages { get; set; }

    /// <summary>Who asked, when the request did not come by email (portal: the Windows account).</summary>
    public string? RequestedByUser { get; init; }

    /// <summary>Where the request came from: "email", "portal", "sharepoint"...</summary>
    public string Source { get; init; } = "email";

    /// <summary>Destinations of the same request that were refused (kept on the batch's first job
    /// so the receipt can list them).</summary>
    public List<string> BatchNotes { get; set; } = new();

    /// <summary>Gateways an attempt has already failed on (fallback tries the others first).</summary>
    public List<string> TriedGateways { get; set; } = new();

    /// <summary>Gateway that finally carried (or last attempted) the fax.</summary>
    public string? UsedGateway { get; set; }

    /// <summary>Envelope sender of the email that requested the fax; receives the receipt.</summary>
    public string? RequestedBy { get; init; }
    public string? Subject { get; init; }

    /// <summary>Optional cover-sheet text (email body). Rendered as page 1 when enabled.</summary>
    public string? CoverText { get; init; }

    public FaxJobState State { get; set; } = FaxJobState.Queued;
    public int Attempts { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime? NextAttemptUtc { get; set; }
    public FaxResult? LastResult { get; set; }
    public DateTime? CompletedUtc { get; set; }

    /// <summary>Position among the destinations of the same email (sequential sending follows it).</summary>
    public int Order { get; init; }

    /// <summary>Gateways to try, in order (failover), chosen by the outbound routes.</summary>
    public List<string> Gateways { get; set; } = new();

    /// <summary>Gateway used by the current attempt (set by the queue when it takes a channel).</summary>
    public string? AttemptGateway { get; set; }

    /// <summary>The line the user picked to send from, if any (null = Automatic).</summary>
    public string? ChosenGateway { get; set; }

    /// <summary>
    /// When a line was chosen and it is busy or the call fails, the sender allowed the fax to go out
    /// on another permitted line instead (the recipient then sees that line's caller ID).
    /// Off by default: the job waits and retries on the chosen line.
    /// </summary>
    public bool AllowFallback { get; set; }

    /// <summary>Caller ID to present, if the route sets one.</summary>
    public string? CallerId { get; set; }

    /// <summary>Id of this job's row in the outbound log (SharePoint item id), once created.</summary>
    public string? LogItemId { get; set; }
}

/// <summary>Outcome of one transmission attempt, reported by a transport.</summary>
public sealed record FaxResult(
    bool Success,
    int PagesSent,
    TimeSpan Duration,
    string? RemoteStationId,
    /// <summary>True when retrying could help (busy, no answer, line dropped).</summary>
    bool Retryable,
    string? Error);

/// <summary>A fax received by a transport, handed to the inbound router.</summary>
public sealed class InboundFax
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required FaxDocument Document { get; init; }

    /// <summary>Number that was dialled to reach us (DID / DNIS) — the primary routing key.</summary>
    public string? CalledNumber { get; init; }

    /// <summary>Caller ID, if the line provides it (SIP From / P-Asserted-Identity). Can be spoofed.</summary>
    public string? CallerNumber { get; init; }

    /// <summary>Caller name, if the provider sends one or a contact lookup found it.</summary>
    public string? CallerName { get; set; }

    public TimeSpan Duration { get; init; }

    /// <summary>True when the call ended before the sender finished (some pages may be missing).</summary>
    public bool Partial { get; init; }

    /// <summary>Sender's TSI (station ID programmed into the remote fax machine).</summary>
    public string? RemoteStationId { get; init; }

    /// <summary>Which configured line/channel received it (modem name, SIP gateway name).</summary>
    public string? LineName { get; init; }

    /// <summary>User part of the SIP Request-URI: "frontdesk" in sip:frontdesk@relay.local, or a DID.</summary>
    public string? CalledUser { get; init; }

    /// <summary>
    /// Original destination when the call was forwarded (SIP Diversion or History-Info), e.g. the
    /// extension or username that unconditionally forwards to the fax relay.
    /// </summary>
    public string? DivertedFrom { get; init; }

    public DateTime ReceivedUtc { get; init; } = DateTime.UtcNow;
}
