# Grandstream HT813 + T.38: interop notes

Background from hands-on testing (Nov 2026) of HT813 analog gateways against a SIP fax server, with
and without a PBX in between, over a real analog line. It describes gateway behaviour, not a
particular site: the relay will be tested in a different environment with a different HT813, so
treat every setting here as a starting point to confirm. "Verified" means seen working in a test;
"inferred" means not directly tested.

## How an HT813 hands a call to a fax server

- **Inbound (PSTN → server):** the FXO port answers the analog line and sends an INVITE to the
  *Unconditional Call Forward to VoIP* target: `UserID @ Server : Port` (P3305 @ P3306 : P3307).
  The **Request-URI user part is the configured User ID**, normally the line's fax number.
  *Verified.*
- **Outbound (server → PSTN):** the server sends an INVITE to the HT813's **FXO SIP port 5062**
  (P740) with the number to dial as the user part. With *Stage Method 1* the HT813 dials that number
  on its analog line. *Verified.*
- **No registration.** An HT813 is a static peer and answers REGISTER with **405 Method Not
  Allowed**. A server that tries to register sees a harmless failure; calls still work. *Verified.*
- **One call per HT813** (one analog line). Several HT813s give several simultaneous calls.
  *Verified (two simultaneous calls on two units).*

## Telling lines apart

- The server should pick the line by the **Request-URI user part** (the HT813's forward User ID).
  *Verified:* calls addressed to different user parts were kept apart with no registration and no
  PBX involved.
- **A server that falls back to a default line for unknown user parts misroutes silently:** a typo
  in one HT813's User ID files its faxes under another line with no error. *Verified behaviour of
  the server tested.* The relay must not do this.
- Using the fax number as the User ID is self-documenting. Letters (e.g. `line1`) should work as
  SIP user parts but were not tested; avoid spaces and keep case consistent.
- With an HT813 there is no SIP forwarding, so there is **no Diversion/History-Info header**; the
  User ID is the whole routing key. (Diversion matters when a PBX forwards a call.)

## Media and T.38

- HT813 settings that worked: **Fax Mode = T.38**, **Re-INVITE upon fax tone detected = Yes**,
  **Vocoders = PCMU, PCMA only**. *Verified.*
- Calls **start as G.711 (PCMU/PCMA) and the HT813 re-INVITEs to `image/t38`** when it hears fax
  tones. The server must accept that re-INVITE. *Verified inbound; outbound T.38 negotiated too.*
- PBX-side T.38 settings that matched the HT813: **UDPTL error correction = redundancy**,
  **max datagram = 400**, UDPTL NAT off, direct media off, ulaw/alaw only.
- Speeds seen: **14,400 bps (V.17)** both ways, ECM in use.
- **Never use compressed codecs (G.729, Opus) for fax;** they corrupt fax tones.

## Caller ID

- The HT813 sends the caller's number, and the carrier's caller name, in the
  **P-Asserted-Identity** header. A PBX in the path may ignore it unless told to trust it.
  *Verified.*
- **Number of Rings must be 2.** Caller ID arrives between the first and second ring; answering
  on ring 1 loses it. *Verified setting.*
- The sender's station ID (TSI) arrives separately in the fax session. *Verified.*

## Other HT813 settings

- **Allow Incoming SIP Messages from SIP Proxy Only = No**, or direct calls from the server are
  refused. *Verified.*
- Give each HT813 a DHCP reservation. Cloning a unit: use *Download Device Configuration* (plain
  P-value text), change P3305 (User ID) and check P8 (IP mode = DHCP) before uploading to the new
  unit. *Backup/Restore* is a full snapshot for the same unit, not for cloning.

## Problems seen

- **"Loss of media flow" mid-fax**, about 1 send in 3 while a PBX was in the path; the retry
  succeeded. Suspected T.38 parameter mismatch (max datagram, NAT). *Unresolved.*
- Registering the server to a PBX added failure modes (registrations lapsing, calls presented from
  the wrong account). Direct peering between gateway and server, with no registration, was simpler
  and more reliable.

## Open questions

- **Server down:** with a fax machine on the HT813's FXS port and *PSTN Ring Thru FXS = Yes*
  (ring-through delay 4 s), does an unanswered forward ring through to the fax machine, or does the
  HT813 answer and drop the caller? *Untested.*
- Can a fax machine on the FXS port dial out through the HT813 without a prefix? *Untested.*

## What this means for Osprey Relay

| Finding | Design consequence |
|---|---|
| Line = Request-URI user part | `InboundFaxRule.CalledUser` is the primary key for HT813 lines. |
| Default-line fallback misroutes silently | Unmatched calls go to the unrouted destination with a logged warning. |
| No REGISTER (405) | `SipFaxGateway.Register = false` for HT813s; never REGISTER to a static peer. |
| FXO port 5062 | HT813 gateways use port 5062 for outbound INVITEs. |
| One call per unit | `MaxConcurrentCalls = 1` per HT813 (the default). |
| G.711 first, gateway re-INVITEs to T.38 | Accept G.711 and switch on the gateway's re-INVITE; be able to re-INVITE ourselves if none arrives; G.711 fax (SpanDSP `fax`) as fallback. |
| Redundancy EC, max datagram 400 | Default T.38 SDP: `T38FaxUdpEC:t38UDPRedundancy`, `T38FaxMaxDatagram:400`. |
| Caller ID in P-Asserted-Identity | Read number and display name from P-Asserted-Identity first, then From. |
| Direct peering beat PBX registration | Peer with gateways directly by default; a PBX is optional. |
| Source addresses | Accept calls only from configured gateway addresses (`AllowedSources`). |
