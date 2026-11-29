using OspreyRelay.Core.Config;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Routing;

/// <summary>
/// Picks the inbound rule for a received fax. A rule may test the called number, the SIP user it
/// was sent to, the original destination of a forwarded call, and the gateway. Every criterion that
/// is not "*" must match; among matching rules the most specific wins (exact beats prefix beats
/// wildcard), and ties go to the rule listed first.
/// </summary>
public static class InboundFaxRouter
{
    public static InboundFaxRule? Match(InboundFax fax, IEnumerable<InboundFaxRule> rules)
    {
        InboundFaxRule? best = null;
        int bestScore = -1;

        foreach (var rule in rules.Where(r => r.Enabled))
        {
            int score = 0;
            // Who the fax is for outranks which gateway carried it.
            if (!Criterion(rule.CalledNumber, fax.CalledNumber, 3, ref score)) continue;
            if (!Criterion(rule.CalledUser,   fax.CalledUser,   3, ref score)) continue;
            if (!Criterion(rule.DivertedFrom, fax.DivertedFrom, 3, ref score)) continue;
            if (!Criterion(rule.Gateway,      fax.LineName,     1, ref score)) continue;

            if (score > bestScore) { best = rule; bestScore = score; }
        }
        return best;
    }

    /// <summary>"*" or empty matches anything (adds 0). "abc*" is a prefix: weight × 100, plus the
    /// prefix length so longer prefixes win among themselves. Anything else must match exactly,
    /// ignoring case: weight × 1000. Scores add up, so a rule testing more things beats one testing fewer.</summary>
    internal static bool Criterion(string pattern, string? value, int weight, ref int score)
    {
        var p = pattern?.Trim() ?? "";
        if (p.Length == 0 || p == "*") return true;
        if (string.IsNullOrEmpty(value)) return false;

        if (p.EndsWith('*'))
        {
            var prefix = p[..^1];
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            score += weight * 100 + Math.Min(prefix.Length, 99);
            return true;
        }

        if (!value.Equals(p, StringComparison.OrdinalIgnoreCase)) return false;
        score += weight * 1000;
        return true;
    }
}

/// <summary>The gateways and caller ID chosen for one outbound destination.</summary>
public sealed record OutboundChoice(IReadOnlyList<SipFaxGateway> Gateways, string? CallerId, string? RouteName);

/// <summary>
/// Chooses gateways for an outbound fax from the routes. The route with the longest matching
/// destination prefix wins; a sender match (exact address over @domain) breaks ties, then list order.
/// </summary>
public static class OutboundFaxRouter
{
    public static OutboundChoice? Choose(string e164, string? sender, FaxConfig cfg)
    {
        OutboundFaxRoute? best = null;
        int bestScore = -1;

        foreach (var route in cfg.OutboundRoutes.Where(r => r.Enabled))
        {
            var prefix = route.DestinationPrefix?.Trim() ?? "*";
            int score;
            if (prefix is "" or "*") score = 0;
            else if (e164.StartsWith(prefix, StringComparison.Ordinal)) score = prefix.Length * 10;
            else continue;

            var s = route.Sender?.Trim() ?? "*";
            var from = sender?.Trim().Trim('<', '>') ?? "";
            if (s is not ("" or "*"))
            {
                if (s.StartsWith('@'))
                {
                    if (!from.EndsWith(s, StringComparison.OrdinalIgnoreCase)) continue;
                    score += 1;
                }
                else
                {
                    if (!from.Equals(s, StringComparison.OrdinalIgnoreCase)) continue;
                    score += 2;
                }
            }

            if (score > bestScore) { best = route; bestScore = score; }
        }

        if (best == null) return null;

        var gateways = best.Gateways
            .Select(name => cfg.Gateways.FirstOrDefault(g => g.Enabled &&
                g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .OfType<SipFaxGateway>()
            .Distinct()
            .ToList();
        if (gateways.Count == 0) return null;

        var callerId = !string.IsNullOrWhiteSpace(best.CallerId) ? best.CallerId.Trim() : null;
        return new OutboundChoice(gateways, callerId, best.Name);
    }

    /// <summary>The digits sent to a gateway for an E.164 number.</summary>
    public static string DialString(string e164, SipFaxGateway gw, FaxConfig cfg)
    {
        var digits = e164.TrimStart('+');
        var number = gw.DialFormat switch
        {
            DialFormat.E164NoPlus => digits,
            DialFormat.National when digits.StartsWith(cfg.DefaultCountryCode) => digits[cfg.DefaultCountryCode.Length..],
            DialFormat.National => cfg.InternationalPrefix + digits,
            _ => e164
        };
        return gw.DialPrefix.Trim() + number;
    }
}

/// <summary>
/// Tracks calls in progress per gateway so many gateways can run calls at once without exceeding
/// any one gateway's channel limit. Thread-safe.
/// </summary>
public sealed class GatewayCapacity
{
    private readonly Dictionary<string, int> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>Takes a channel on the first gateway (in order) that has one free; null if all are busy.
    /// Dispose the returned lease when the call ends.</summary>
    public Lease? TryAcquire(IEnumerable<SipFaxGateway> gateways)
    {
        lock (_gate)
        {
            foreach (var gw in gateways)
            {
                var n = _active.GetValueOrDefault(gw.Name);
                if (n >= Math.Max(1, gw.MaxConcurrentCalls)) continue;
                _active[gw.Name] = n + 1;
                return new Lease(this, gw);
            }
            return null;
        }
    }

    public int ActiveCalls(string gateway)
    {
        lock (_gate) return _active.GetValueOrDefault(gateway);
    }

    private void Release(string gateway)
    {
        lock (_gate)
        {
            var n = _active.GetValueOrDefault(gateway) - 1;
            if (n <= 0) _active.Remove(gateway); else _active[gateway] = n;
        }
    }

    public sealed class Lease : IDisposable
    {
        private GatewayCapacity? _owner;
        public SipFaxGateway Gateway { get; }

        internal Lease(GatewayCapacity owner, SipFaxGateway gateway) { _owner = owner; Gateway = gateway; }

        public void Dispose()
        {
            var o = Interlocked.Exchange(ref _owner, null);
            o?.Release(Gateway.Name);
        }
    }
}
