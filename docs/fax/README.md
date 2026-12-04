# Fax module — working notes

Branch: `feature/fax`. Project: `src/OspreyRelay.Fax` (references Core only, so both products can use it).
Native fax engine (SpanDSP x64 build + .NET wrapper): https://github.com/thezigpc/FaxRouter

## What it does

- **Inbound:** a SIP/T.38 gateway delivers a fax → `InboundFax` → PDF → routed by called number,
  SIP user, forwarded-from address or gateway (`FaxConfig.InboundRules`) to email, OneDrive,
  SharePoint, Google Drive, a folder or a printer. Optionally logged to a SharePoint library.
- **Outbound:** an email to `<number>@fax.local`, `fax+<number>@<intake mailbox>`, or a trigger
  address with `[FAX:<number>, ...]` in the subject → sender and number checked by `FaxDialPolicy`
  → attachments rendered to TIFF → one `FaxJob` per destination, queued → sent through the gateway
  chosen by `OutboundRoutes`, with retries and failover → receipt to the sender, row in the log.

### Outbound pieces (built)

- `Core/Smtp/IMessageInterceptor` — `MessageProcessor.Interceptor` sees every email before the
  routing rules. `FaxService` implements it: fax recipients are handled, any ordinary recipients
  on the same message are left in `EnvelopeTo` and relayed as usual. While fax is enabled but not
  running, fax mail gets `421` (try later) — it is never relayed as email by accident.
- `Outbound/FaxEmailIntake` — sender policy (SMTP AUTH, allowed senders; refused quietly with
  `550`), number policy, attachment rendering, page limit, one job per number. Refusals after the
  sender check also email the sender a "Fax NOT sent" notice (devices usually show only the code).
- `Rendering/FaxRenderer` — PDF via Windows.Data.Pdf (built into Windows 10/11, Server 2019+),
  TIFF/PNG/JPEG/GIF/BMP via GDI+, text pages, optional cover page. Output 1728 px wide,
  204×196 dpi, CCITT G4. Fax-format TIFFs (copier I-Fax) keep their pixels. Photos use a
  clustered-dot halftone: error diffusion produced 4× larger pages that took minutes to send.
  Office files are refused ("save it as PDF").
- `Queue/FaxQueue` — jobs on disk (`fax\queue`, then `fax\sent\yyyy\MM`), survive restarts; per-
  gateway channel limits; busy = wait (no attempt used); `SendInSequence`; `ChosenGateway` +
  `AllowFallback`; after a failure a job waits for a line it hasn't failed on; retries up to
  `MaxAttempts`. `BatchCompleted` fires once per email → `Outbound/FaxReceipts`.
- Outbound log rows (SharePoint, M365 edition) are written through `IFaxLog.LogOutboundAsync` on
  every state change; `IRelayEdition.CreateFaxLog` supplies the log.

Tested end to end on localhost (two receiving FaxRouter endpoints as gateways): policy refusals,
mixed recipients, two numbers in parallel on two lines, dial format/prefix, receipts with page 1,
chosen-line fallback after a failed line, queue reload after a restart.

## Portal: sending and the sent log

The LAN portal (`Web/FaxWebPortal*.cs`, Windows sign-in) has these pages besides the received log:

- **Send a fax** (`/send`): one or more numbers, files (PDF, TIFF, PNG, JPEG, GIF, BMP, text) and/or
  a message, subject, optional cover page, automatic line or a chosen one (optionally with fallback),
  optional receipt email (remembered in a cookie). Same number policy, rendering, page limit and
  queue as email → fax, but all or nothing: if any number or file is refused, nothing is queued.
  The sender is the Windows account; the email intake's SMTP AUTH and allowed-sender settings do not
  apply. Portal faxes only use outbound routes open to any sender (`*`): the receipt address is typed
  by the user and not verified, so it never selects a sender-restricted route.
- **Sent** (`/sent`): faxes in progress (with Cancel for those not being dialled) and finished ones
  from every source, with search, detail and PDF view/download.

Permissions (`FaxConfig.Portal`):

- `AllowedGroups` / `AllowedSources` decide who can use the portal at all. **Every portal user can
  see every fax**, received and sent.
- `AllowSend` (default on) offers sending and cancelling; `SendGroups`, if not empty, limits both to
  members of those Windows groups.
- `MaxUploadMb` (default 50, config file only) limits the upload of one fax.

Sends, cancellations, views and downloads are written to the relay log with the user's name.
Sent-fax records are deleted at start-up after `RetentionDays` (0 = keep forever).

## Layout

| Path | Contents | Status |
|---|---|---|
| `Core/Config/FaxConfigModels.cs` | `FaxConfig`, gateways, routes, rules, log settings (`RelayConfig.Fax`) | Done |
| `Core/Smtp/ReceivedEmail.cs` | `Authenticated` flag, set by `SmtpSession` | Done |
| `Fax/Model/FaxModels.cs` | `FaxDocument`, `FaxJob`, `FaxResult`, `InboundFax` | Done |
| `Fax/Addressing/FaxAddressing.cs` | `FaxAddressParser` (three address forms, E.164), `FaxDialPolicy` | Done, tested |
| `Fax/Routing/FaxRouting.cs` | `InboundFaxRouter`, `OutboundFaxRouter`, `GatewayCapacity` | Done, tested |
| `Fax/Logging/FaxLog.cs` + `M365/Graph/SharePointFaxLog.cs` | SharePoint library log | Done, not run against a tenant |
| `Fax/Transport/IFaxTransport.cs` | Transport contract | Interface only |
| `Fax/Rendering/IFaxRenderer.cs` | Attachment → TIFF, TIFF → PDF | Interface only |
| Queue (persisted jobs, retries, sequential/parallel per email) | | Not started |
| Receipts (success/failure email, first-page thumbnail) | | Not started |
| Hook into `MessageProcessor` (fax requests bypass normal routing) | | Not started |
| Inbound delivery (rule → destination, folder, printer) | | Not started |
| Settings UI in both apps | | Not started |
| SIP + UDPTL transport (T.38, G.711 fallback) | | Not started |

## Decisions (2026-11-29)

- **First release: T.38 only.** Modems come later, via our own driver or an open-source one —
  not the Windows Fax Service.
- **Fax engine: SpanDSP**, built as an x64 `libspandsp.dll` shipped beside the exe (LGPL-2.1:
  separate, replaceable DLL, licence and source offer included; never inside the single-file
  bundle). Called by P/Invoke: `t38_terminal` for T.38, `fax` for G.711 audio.
- **SIP: our own minimal implementation** (approved). Gateways such as the HT813 need only static
  peering: INVITE, re-INVITE to T.38, ACK, BYE, CANCEL, OPTIONS, over UDP — no registration, NAT or
  TLS. SIPSorcery was ruled out by a non-OSI use-restriction clause in its licence; OPAL/PTLib is a
  large C++ build under MPL-1.0. UDPTL framing is ours either way.
- **The whole T.38 transport (SIP, UDPTL, SpanDSP wrapper) lives in FaxRouter** (MIT licence),
  consumed here as a library; Osprey adds a thin `IFaxTransport` adapter and keeps routing, queue,
  receipts and logging.
- **Changes to upstream projects** go in a fork, offered upstream only where the project accepts
  AI-assisted contributions.

## Rules for anyone working on this

- **Change the contracts on purpose.** `IFaxTransport`, `IFaxRenderer` and the model types are
  shared between work streams. If one has to change, change it in its own commit with the reason.
- **Transports only move pages.** Rendering, routing, retries and receipts stay outside them.
  See the contract comments in `IFaxTransport.cs`.
- **Licences.** The products ship as closed single-file executables. Permissive (MIT/BSD/Apache)
  libraries are fine. LGPL is fine as a separate, replaceable DLL with its notice included.
  GPL and AGPL code cannot be linked or bundled (that rules out Ghostscript, HylaFAX, iaxmodem,
  and most of Asterisk as libraries).
- **No third-party product internals.** Use open-source projects from their own upstream sources.
  Don't copy code, configuration or extracted strings from commercial fax software.
- **No environment details in this repo:** no IP or MAC addresses, phone numbers, hostnames or
  people's names. Use placeholders.
- **App mirroring.** UI and service wiring is duplicated in `OspreyRelay.App` and
  `OspreyRelay.WorkspaceApp`. Change both.
- **Outbound is off and restrictive by default:** SMTP AUTH required, home country only,
  premium-rate prefixes blocked. Don't loosen defaults; this dials billable numbers.

## Native engine status

- **SpanDSP x64 builds** from freeswitch/spandsp `8f1e1646` (3.1.1, unmodified) with libtiff 4.7.2
  and libjpeg-turbo 3.2.1 linked statically into one `libspandsp.dll` (2.0 MB; imports only
  KERNEL32 and WS2_32). libtiff can't be avoided (`spandsp.h` includes `tiffio.h`). The custom CMake
  build avoids the old libtiff 4.0.7 that upstream's MSVC solution pulls in.
- **Wrapper:** `SpanDsp.Interop` (net10.0, LibraryImport, AOT-compatible). `T38Terminal` is
  single-threaded: the transport owns one loop per call (Tick every 20 ms, UDPTL rx → ReceivePacket,
  PacketToSend → UDPTL tx).
- **Loopback is pixel-identical:** two terminals exchange a 3-page fax at 14,400 bps; ECM + 2D,
  G4 source, 1D without ECM and T.6 all pass.
- **Upstream MSVC bug found and worked around:** `spandsp/unaligned.h` sends `_MSC_VER` into its
  GCC branch, which tests `__BYTE_ORDER__ == __ORDER_BIG_ENDIAN__`; MSVC defines neither, so x64
  takes the big-endian path and image rows come back byte-reversed (an 8 px shift). Fixed in the
  build's generated `config.h`; upstream untouched. Candidate upstream patch: an `_MSC_VER` branch
  using `_byteswap_*`. SpanDSP has no published AI-contribution policy — ask before offering it.

## Gateway interop

See [ht813-interop.md](ht813-interop.md) for how Grandstream HT813 gateways address calls,
negotiate T.38 and pass caller ID, and what that means for the relay.

## Planned: web portal (after the queue and inbound delivery)

- **Pages:** send a fax (upload PDF/TIFF, one or more numbers or a contact, optional cover note;
  same queue, dial policy and routes as email); inbound log with every destination's result (UNC
  folder, SharePoint link, printer, email) plus view/download/reprint/forward; outbound log per
  destination; filters. Backed by a local database; the SharePoint log is an optional mirror.
- **Two listeners, never mixed:**
  - *LAN listener:* Windows Integrated Authentication on domain networks (no login prompt, still
    identifies the user), or a local password; optional allowed address ranges.
  - *External listener:* Microsoft 365 (Entra ID, single-tenant, app roles Viewer/Sender, MFA and
    Conditional Access apply) or Google (Workspace domain enforced) sign-in only. No setting
    disables sign-in here. Forwarded headers are trusted only from configured proxies.
  - Tunnels and port forwards must target the external listener only: a tunnel on the same host
    makes every request look local.
- **External access options:** Cloudflare Tunnel (optionally with Cloudflare Access), Microsoft
  Entra Application Proxy (needs Entra ID P1), or port forward with HTTPS (Let's Encrypt or own
  certificate). Recommended in that order of exposure: tunnel/app proxy first, port forward last.
- **Hardening:** secure cookies, CSRF protection, login rate limiting, audit log of view/download/send.
- **Guided setup:** the app walks the admin through each external access option (tunnel, app proxy,
  port forward), including the app registration / Google client and a reachability test.
- **Send from a chosen line:** the send page offers the lines the user may use ("Send from"), or
  Automatic (normal outbound routes and failover). Per-line permissions by Entra/Google/AD group also
  scope the inbound log. A chosen line that is busy or fails retries on the same line by default;
  the sender can tick "allow another line if busy" (FaxJob.AllowFallback), and the fax then goes out
  on the next free line they may use, with that line's caller ID. The receipt says which line sent it.

## Planned: internet T.38 providers (after HT813 support)

SIP trunks from fax-capable providers, configured like gateways with credentials
(`SipFaxGateway.Register`, `Username`, `PasswordEncrypted`). Needs in the SIP layer: REGISTER with
refresh, digest auth on REGISTER and INVITE, NAT handling (rport, public address for
Contact/Via/SDP, keepalives, STUN later), inbound identification by registration or provider
address ranges, the called number from the To header or Request-URI, optional TLS and DNS SRV,
and the provider's channel limit. T.38 quality varies by provider: ship a known-good list and a
built-in test fax (e.g. to a fax-back service).
