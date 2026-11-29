using System.Text.RegularExpressions;
using OspreyRelay.Core.Config;

namespace OspreyRelay.Fax.Addressing;

/// <summary>A fax destination found in an email, before policy checks.
/// <paramref name="Order"/> is the position the user wrote it in (0-based); sequential sending follows it.</summary>
public sealed record FaxTarget(string E164, string Source, int Order);

/// <summary>Why a fax request was refused. Becomes the bounce/receipt text.</summary>
public sealed record FaxRefusal(string Input, string Reason);

/// <summary>Everything the parser found in one email.</summary>
/// <param name="CleanSubject">The subject with the fax tags removed — for the receipt and cover page.</param>
public sealed record FaxParseResult(List<FaxTarget> Targets, List<FaxRefusal> Refused, string CleanSubject);

/// <summary>
/// Finds fax numbers in an email. Three ways to address a fax, all normalised to E.164:
///   1. Recipient at the fax domain:        15551234567@fax.local
///   2. Plus-address on an intake mailbox:  fax+15551234567@contoso.com
///   3. Subject, for mail to a trigger address (or the bare intake mailbox), when enabled:
///        "[FAX:555-123-4567, 555-987-6543] Invoice"   or   "FAX: 5551234567 Invoice FAX: 5559876543"
/// Destinations keep the order they were written in: recipients first, then subject numbers left to right.
/// </summary>
public static partial class FaxAddressParser
{
    /// <summary>Returns true if any recipient is a fax address of any of the three kinds.</summary>
    public static bool IsFaxRequest(IEnumerable<string> envelopeTo, FaxConfig cfg) =>
        envelopeTo.Any(r => IsFaxDomain(r, cfg) || IsTrigger(r, cfg) || PlusNumber(r, cfg) != null);

    public static FaxParseResult Parse(IEnumerable<string> envelopeTo, string? subject, FaxConfig cfg)
    {
        var targets = new List<FaxTarget>();
        var refused = new List<FaxRefusal>();
        var cleanSubject = subject?.Trim() ?? "";
        bool subjectRead = false;

        foreach (var rcpt in envelopeTo)
        {
            if (PlusNumber(rcpt, cfg) is { } plus)
            {
                AddNormalized(plus, rcpt, cfg, targets, refused);
                continue;
            }

            if (IsTrigger(rcpt, cfg))
            {
                if (subjectRead) continue;          // two trigger recipients: read the subject once
                subjectRead = true;

                if (!cfg.AllowSubjectNumber)
                {
                    refused.Add(new(rcpt, "Numbers in the subject are not enabled. Put the number in the " +
                                          "address instead, e.g. <number>@" + cfg.FaxDomain + "."));
                    continue;
                }

                var (numbers, cleaned) = ExtractFromSubject(subject, cfg);
                cleanSubject = cleaned;
                if (numbers.Count == 0)
                    refused.Add(new(subject ?? "", $"No fax number found after '{cfg.SubjectTag}' in the subject."));
                foreach (var raw in numbers)
                    AddNormalized(raw, "subject", cfg, targets, refused);
                continue;
            }

            if (IsFaxDomain(rcpt, cfg))
                AddNormalized(LocalPart(rcpt), rcpt, cfg, targets, refused);
        }

        // The same number twice is one fax; keep its first position.
        targets = targets.DistinctBy(t => t.E164).ToList();

        int max = Math.Max(1, cfg.MaxNumbersPerMessage);
        if (targets.Count > max)
        {
            foreach (var extra in targets.Skip(max))
                refused.Add(new(extra.E164, $"More than {max} fax numbers in one message; this one was not sent."));
            targets = targets.Take(max).ToList();
        }

        targets = targets.Select((t, i) => t with { Order = i }).ToList();
        return new FaxParseResult(targets, refused, cleanSubject);
    }

    /// <summary>
    /// Converts what a user typed into E.164 (+15551234567), or null with a reason.
    /// Accepts +E.164, international-prefix form (011...), national form, and
    /// national form with a leading trunk "1" for NANP. Separators ( ) - . space are ignored.
    /// </summary>
    public static string? Normalize(string input, FaxConfig cfg, out string? reason)
    {
        reason = null;
        var s = input.Trim();
        bool plus = s.StartsWith('+');
        var digits = new string(s.Where(char.IsAsciiDigit).ToArray());

        // Anything that isn't a digit or a usual separator means this isn't a phone number.
        if (Separators().Replace(plus ? s[1..] : s, "").Any(c => !char.IsAsciiDigit(c)))
        {
            reason = $"'{input}' is not a phone number.";
            return null;
        }

        string e164;
        if (plus)
            e164 = "+" + digits;
        else if (cfg.InternationalPrefix.Length > 0 && digits.StartsWith(cfg.InternationalPrefix)
                 && digits.Length > cfg.InternationalPrefix.Length + 6)
            e164 = "+" + digits[cfg.InternationalPrefix.Length..];
        else if (digits.Length == cfg.NationalNumberLength)
            e164 = "+" + cfg.DefaultCountryCode + digits;
        else if (digits.Length == cfg.NationalNumberLength + cfg.DefaultCountryCode.Length
                 && digits.StartsWith(cfg.DefaultCountryCode))
            e164 = "+" + digits;
        else
        {
            reason = $"'{input}' is not a complete number (expected {cfg.NationalNumberLength} digits, " +
                     $"or + and the country code).";
            return null;
        }

        // E.164 allows at most 15 digits; fewer than 8 is not a real international number.
        if (e164.Length - 1 is < 8 or > 15)
        {
            reason = $"'{input}' has the wrong number of digits.";
            return null;
        }
        return e164;
    }

    /// <summary>
    /// Pulls every number that follows the tag, in order, and returns the subject with the tags
    /// (and their numbers, and any brackets around them) removed.
    /// </summary>
    public static (List<string> numbers, string cleanSubject) ExtractFromSubject(string? subject, FaxConfig cfg)
    {
        var tag = cfg.SubjectTag;
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(subject)) return (found, "");
        if (string.IsNullOrWhiteSpace(tag)) return (found, subject.Trim());

        // [ or ( optional, the tag, then one or more numbers separated by , ; or /, then ] or ) optional.
        const string num = @"\+?\d[\d\s().\-]{5,}\d";
        var pattern = @"[\[(]?\s*" + Regex.Escape(tag.Trim()) +
                      @"\s*(" + num + @"(?:\s*[,;/]\s*" + num + @")*)\s*[\])]?";

        var cleaned = Regex.Replace(subject, pattern, m =>
        {
            var leftover = "";
            foreach (var part in m.Groups[1].Value.Split(',', ';', '/'))
            {
                var (number, rest) = SplitTrailingText(part.Trim(), cfg);
                if (number.Length > 0) found.Add(number);
                if (rest.Length > 0) leftover += " " + rest;
            }
            return " " + leftover + " ";
        }, RegexOptions.IgnoreCase);

        return (found, MultiSpace().Replace(cleaned, " ").Trim(' ', '-', ':', '|'));
    }

    /// <summary>
    /// "555-123-4567 2024" → ("555-123-4567", "2024"): the longest run of leading space-separated
    /// pieces that is a valid number; the rest goes back into the subject. If no prefix is valid the
    /// whole part is returned as the number, so the user gets a clear "not a complete number" refusal.
    /// </summary>
    private static (string number, string rest) SplitTrailingText(string part, FaxConfig cfg)
    {
        var pieces = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int n = pieces.Length; n >= 1; n--)
        {
            var candidate = string.Join(' ', pieces.Take(n));
            if (Normalize(candidate, cfg, out _) != null)
                return (candidate, string.Join(' ', pieces.Skip(n)));
        }
        return (part, "");
    }

    /// <summary>The number in fax+15551234567@contoso.com, if the base mailbox is listed.</summary>
    private static string? PlusNumber(string address, FaxConfig cfg)
    {
        var a = Bare(address);
        var at = a.LastIndexOf('@');
        if (at <= 0) return null;
        var local = a[..at];
        var plus = local.IndexOf('+');
        if (plus <= 0 || plus == local.Length - 1) return null;

        var baseAddress = local[..plus] + a[at..];
        return cfg.PlusAddressMailboxes.Any(m => m.Trim().Equals(baseAddress, StringComparison.OrdinalIgnoreCase))
            ? local[(plus + 1)..]
            : null;
    }

    private static void AddNormalized(string raw, string source, FaxConfig cfg,
        List<FaxTarget> targets, List<FaxRefusal> refused)
    {
        var e164 = Normalize(raw, cfg, out var reason);
        if (e164 != null) targets.Add(new(e164, source, targets.Count));
        else refused.Add(new(raw, reason!));
    }

    private static string Bare(string address) => address.Trim().Trim('<', '>');

    private static string LocalPart(string address)
    {
        var a = Bare(address);
        var at = a.LastIndexOf('@');
        return at < 0 ? a : a[..at];
    }

    private static bool IsFaxDomain(string address, FaxConfig cfg)
    {
        var a = Bare(address);
        var at = a.LastIndexOf('@');
        return at > 0 && cfg.FaxDomain.Length > 0
            && a[(at + 1)..].Equals(cfg.FaxDomain, StringComparison.OrdinalIgnoreCase)
            && !IsTrigger(address, cfg);
    }

    /// <summary>A subject-trigger address, or the bare form of a plus-address mailbox.</summary>
    private static bool IsTrigger(string address, FaxConfig cfg)
    {
        var a = Bare(address);
        return cfg.SubjectTriggerAddresses.Concat(cfg.PlusAddressMailboxes)
            .Any(t => t.Trim().Length > 0 && a.Equals(t.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"[\s().\-]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();
}

/// <summary>
/// Decides whether a sender may fax a destination. Outbound fax dials real numbers and costs
/// money per page, so the defaults are restrictive: authenticated senders, home country only,
/// premium-rate prefixes blocked.
/// </summary>
public static class FaxDialPolicy
{
    public static string? CheckSender(string envelopeFrom, bool authenticated, FaxConfig cfg)
    {
        if (cfg.RequireSmtpAuth && !authenticated)
            return "Sending faxes requires SMTP authentication. Configure the device to log in to the relay.";

        if (cfg.AllowedSenders.Count == 0) return null;

        var from = envelopeFrom.Trim().Trim('<', '>');
        var domain = from.Contains('@') ? from[from.LastIndexOf('@')..] : "";
        bool allowed = cfg.AllowedSenders.Any(a =>
            a.Equals(from, StringComparison.OrdinalIgnoreCase) ||
            (a.StartsWith('@') && a.Equals(domain, StringComparison.OrdinalIgnoreCase)));

        return allowed ? null : $"{from} is not allowed to send faxes.";
    }

    public static string? CheckDestination(string e164, FaxConfig cfg)
    {
        foreach (var p in cfg.BlockedPrefixes)
            if (p.Length > 0 && e164.StartsWith(p, StringComparison.Ordinal))
                return $"{e164} is a blocked number range ({p}).";

        var allowed = cfg.AllowedCountryCodes.Count > 0
            ? cfg.AllowedCountryCodes
            : new List<string> { cfg.DefaultCountryCode };

        if (!allowed.Any(cc => e164.StartsWith("+" + cc.TrimStart('+'), StringComparison.Ordinal)))
            return $"{e164} is outside the countries this relay may dial.";

        return null;
    }
}
