namespace OspreyRelay.Core.Config;

/// <summary>
/// Fax module settings, stored under RelayConfig.Fax. Data only — behaviour lives in OspreyRelay.Fax.
/// Lives in Core so config.json stays one document that both products read and write.
/// </summary>
public class FaxConfig
{
    public bool Enabled { get; set; } = false;

    // ── Email → fax addressing ───────────────────────────────────────────────

    /// <summary>Recipients at this domain are faxes: 15551234567@fax.local.</summary>
    public string FaxDomain { get; set; } = "fax.local";

    /// <summary>
    /// Mailboxes that accept plus-addressing: fax+5551234567@contoso.com is a fax to that number
    /// when "fax@contoso.com" is listed. Used with mailbox intake (staff sending from Outlook).
    /// Mail to the bare address (fax@contoso.com) is read for subject numbers instead.
    /// </summary>
    public List<string> PlusAddressMailboxes { get; set; } = new();

    /// <summary>Accept numbers in the subject, e.g. "[FAX:555-123-4567, 555-987-6543] Invoice".
    /// Only checked for mail sent to a trigger address or the bare form of a plus-address mailbox.</summary>
    public bool AllowSubjectNumber { get; set; } = false;

    /// <summary>Addresses that trigger subject parsing, e.g. "fax@fax.local".</summary>
    public List<string> SubjectTriggerAddresses { get; set; } = new() { "fax@fax.local" };

    /// <summary>Tag that marks numbers in the subject. Matched case-insensitively; may appear more
    /// than once. Several numbers after one tag are separated by , ; or /.</summary>
    public string SubjectTag { get; set; } = "FAX:";

    /// <summary>Most destinations one email may fax to. Extra numbers are refused, not truncated silently.</summary>
    public int MaxNumbersPerMessage { get; set; } = 10;

    /// <summary>
    /// With several destinations, send to one number at a time in the order written (true), or
    /// queue them all at once and let free lines take them in parallel (false). One number failing
    /// never stops the rest; the receipt lists each outcome.
    /// </summary>
    public bool SendInSequence { get; set; } = true;

    // ── Number normalisation ──────────────────────────────────────────────────

    /// <summary>Country calling code assumed for national-format numbers. 1 = NANP.</summary>
    public string DefaultCountryCode { get; set; } = "1";

    /// <summary>Length of a national number without the country code (10 for NANP).</summary>
    public int NationalNumberLength { get; set; } = 10;

    /// <summary>International dialling prefix users may type instead of "+" (011 in NANP, 00 elsewhere).</summary>
    public string InternationalPrefix { get; set; } = "011";

    // ── Outbound policy (abuse protection: this dials real, billable numbers) ───

    /// <summary>When true, only senders that authenticated with SMTP AUTH may send faxes.</summary>
    public bool RequireSmtpAuth { get; set; } = true;

    /// <summary>If non-empty, only these envelope senders (or @domain entries) may send faxes.</summary>
    public List<string> AllowedSenders { get; set; } = new();

    /// <summary>Country codes that may be dialled. Empty = only <see cref="DefaultCountryCode"/>.</summary>
    public List<string> AllowedCountryCodes { get; set; } = new();

    /// <summary>E.164 prefixes that are never dialled (premium-rate etc.).</summary>
    public List<string> BlockedPrefixes { get; set; } = new() { "+1900", "+1976" };

    public int MaxPagesPerJob { get; set; } = 50;

    // ── Queue / retries ──────────────────────────────────────────────────────

    public int MaxAttempts { get; set; } = 3;
    public int RetryDelayMinutes { get; set; } = 5;

    // ── Receipts ─────────────────────────────────────────────────────────────

    public bool SendReceiptOnSuccess { get; set; } = true;
    public bool SendReceiptOnFailure { get; set; } = true;
    public bool AttachFirstPageToReceipt { get; set; } = true;
    public bool UseCoverSheet { get; set; } = false;

    // ── Web portal (local network) ───────────────────────────────────────────
    public FaxPortalConfig Portal { get; set; } = new();

    // ── Logs (SharePoint document library: one row per fax, file + columns) ──

    /// <summary>One row per received fax: the PDF plus caller ID and call details as columns.</summary>
    public FaxLibraryLog InboundLog { get; set; } = new() { FolderPath = "/Inbound" };

    /// <summary>One row per destination of each sent fax, updated as its status changes.</summary>
    public FaxLibraryLog OutboundLog { get; set; } = new() { FolderPath = "/Outbound" };

    // ── Inbound routing ──────────────────────────────────────────────────────

    // ── SIP / T.38 gateways ──────────────────────────────────────────────────

    /// <summary>SIP peers that may send and receive T.38 faxes (PBXs, ATAs, carrier trunks).
    /// Calls are only accepted from a configured gateway's addresses.</summary>
    public List<SipFaxGateway> Gateways { get; set; } = new();

    /// <summary>Port the relay listens on for SIP (UDP and TCP).</summary>
    public int SipPort { get; set; } = 5060;
    public string SipBindAddress { get; set; } = "0.0.0.0";

    /// <summary>Seconds after a call is answered before the relay itself asks to switch to T.38, if the
    /// gateway has not done so. 0 = never ask; wait for the gateway (it switches when it hears fax tones).</summary>
    public int T38ReinviteSeconds { get; set; } = 4;

    /// <summary>Error correction mode (T.30 ECM). Some gateways and lines only work with it off.</summary>
    public bool Ecm { get; set; } = true;

    /// <summary>Fastest page speed offered, in bps: 14400 (V.17) or 9600 (V.29).</summary>
    public int MaxBitRate { get; set; } = 14400;

    /// <summary>Which gateway(s) an outbound fax uses. Most specific match wins.</summary>
    public List<OutboundFaxRoute> OutboundRoutes { get; set; } = new();

    /// <summary>Routes received faxes. The most specific match wins; see InboundFaxRule.
    /// A fax no rule matches is never silently filed under another line: it goes to the unrouted
    /// destination (as for email) and a warning is logged naming the called user/number.</summary>
    public List<InboundFaxRule> InboundRules { get; set; } = new();

    /// <summary>Station ID sent to remote machines (max 20 chars, digits/space/+ per T.30).</summary>
    public string StationId { get; set; } = "";
    public string HeaderText { get; set; } = "";
}

public enum SipTransport { Udp, Tcp }

/// <summary>Dial-string format sent to a gateway.</summary>
public enum DialFormat { E164, E164NoPlus, National }

/// <summary>A SIP peer the relay exchanges T.38 faxes with.</summary>
public class SipFaxGateway
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Host or IP the relay sends INVITEs to.</summary>
    public string Host { get; set; } = "";

    /// <summary>SIP port for outbound calls. Grandstream HT813: 5062 (its FXO/line side, P740).</summary>
    public int Port { get; set; } = 5060;
    public SipTransport Transport { get; set; } = SipTransport.Udp;

    /// <summary>
    /// Addresses (IPs or CIDR ranges) calls may come from. Empty = only the resolved Host.
    /// SIP ports on the internet are scanned constantly; never accept calls from anywhere.
    /// </summary>
    public List<string> AllowedSources { get; set; } = new();

    /// <summary>Register with the gateway (carrier trunks) instead of static peering (PBXs).</summary>
    public bool Register { get; set; } = false;
    public string Username { get; set; } = "";
    public string PasswordEncrypted { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string Password { get; set; } = "";

    /// <summary>Simultaneous calls this gateway allows (channel limit). 1 for an analog gateway
    /// such as an HT813 (one line); higher for a PBX or carrier trunk.</summary>
    public int MaxConcurrentCalls { get; set; } = 1;

    public DialFormat DialFormat { get; set; } = DialFormat.E164NoPlus;

    /// <summary>Digits put in front of every dialled number (e.g. "9" for an outside line).</summary>
    public string DialPrefix { get; set; } = "";

    /// <summary>Caller ID presented on outbound calls through this gateway, unless a route overrides it.</summary>
    public string CallerId { get; set; } = "";
}

/// <summary>Chooses gateways for an outbound fax.</summary>
public class OutboundFaxRoute
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>E.164 prefix the destination must start with ("+1", "+1555"), or "*".</summary>
    public string DestinationPrefix { get; set; } = "*";

    /// <summary>Sender address, "@domain", or "*".</summary>
    public string Sender { get; set; } = "*";

    /// <summary>Gateways to try in order; the next is used when one is busy or the call fails.</summary>
    public List<string> Gateways { get; set; } = new();

    /// <summary>Caller ID override for this route (e.g. a department's fax number).</summary>
    public string CallerId { get; set; } = "";
}

/// <summary>
/// The fax web portal on the local network: received-fax log, view/download, reprint.
/// Signs users in with Windows (Kerberos/NTLM) — no separate passwords on a domain network.
/// </summary>
public class FaxPortalConfig
{
    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = 8085;

    /// <summary>Address to listen on: "+" = all addresses, or a specific LAN IP.</summary>
    public string BindAddress { get; set; } = "+";

    /// <summary>Windows/AD groups allowed in (e.g. "CONTOSO\Fax Users"). Empty = any authenticated Windows user.</summary>
    public List<string> AllowedGroups { get; set; } = new();

    /// <summary>Client addresses or CIDR ranges allowed to connect. Empty = any (the firewall decides).</summary>
    public List<string> AllowedSources { get; set; } = new();

    /// <summary>The portal offers the send page (and cancelling queued faxes).</summary>
    public bool AllowSend { get; set; } = true;

    /// <summary>Windows/AD groups that may send and cancel faxes. Empty = every portal user.</summary>
    public List<string> SendGroups { get; set; } = new();

    /// <summary>Largest upload (all files of one fax together) the send page accepts.</summary>
    public int MaxUploadMb { get; set; } = 50;

    /// <summary>Days to keep received faxes in the portal archive. 0 = keep forever.</summary>
    public int RetentionDays { get; set; } = 90;
}

/// <summary>A SharePoint document library used as a fax log.</summary>
public class FaxLibraryLog
{
    public bool Enabled { get; set; } = false;

    /// <summary>Drive id of the document library (picked in the UI, like other SharePoint targets).</summary>
    public string DriveId { get; set; } = "";

    /// <summary>"Site / Library", shown in settings.</summary>
    public string LibraryName { get; set; } = "";
    public string FolderPath { get; set; } = "/";

    /// <summary>Create any missing columns in the library on first use.</summary>
    public bool CreateColumns { get; set; } = true;

    /// <summary>
    /// Optional mapping from the relay's field names (CallerNumber, Pages, FaxStatus, ...) to existing
    /// column internal names in the library. Unmapped fields use the relay's name.
    /// </summary>
    public Dictionary<string, string> ColumnNames { get; set; } = new();
}

public class InboundFaxRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>E.164 called number, a trailing-* prefix ("+1555123*"), or "*" for any.</summary>
    public string CalledNumber { get; set; } = "*";

    /// <summary>SIP user the call was sent to (sip:<b>frontdesk</b>@relay), or "*". Trailing * allowed.</summary>
    public string CalledUser { get; set; } = "*";

    /// <summary>Original destination of a forwarded call (Diversion/History-Info), or "*".</summary>
    public string DivertedFrom { get; set; } = "*";

    /// <summary>Gateway the call came in on, or "*".</summary>
    public string Gateway { get; set; } = "*";

    /// <summary>Where the PDF goes: EmailRelay (to <see cref="EmailTo"/>), OneDrive, SharePoint, GoogleDrive.</summary>
    public FileDestinationType DestinationType { get; set; } = FileDestinationType.EmailRelay;

    public string EmailTo { get; set; } = "";
    public string OneDriveUser { get; set; } = "";
    public string LibraryDriveId { get; set; } = "";
    public string FolderPath { get; set; } = "/Faxes";

    /// <summary>Uses the existing path-variable syntax; fax adds {caller}, {called}, {tsi}, {pages}.</summary>
    public string FilenameTemplate { get; set; } = "";

    /// <summary>Also save the PDF to this local or UNC folder (e.g. \\server\Faxes\Line2). Optional.</summary>
    public string SaveFolder { get; set; } = "";

    /// <summary>Also print the fax on this Windows printer (by name). Optional.</summary>
    public string PrinterName { get; set; } = "";
}
