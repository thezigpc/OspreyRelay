using System.Text;
using MimeKit;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;

namespace OspreyRelay.Core.Storage;

/// <summary>One file to write: its name and bytes.</summary>
public sealed record PlannedFile(string Name, byte[] Data, string Kind);

/// <summary>
/// Decides which files an email becomes under a routing decision — attachments, body text, or the
/// whole .eml — and what they and their folder are called. Storage-neutral: the folder path uses
/// "/" separators and each storer maps it onto its own target (local disk, OneDrive, Drive...).
/// Mirrors the long-standing behaviour of the cloud storers.
/// </summary>
public sealed class EmailFilePlan
{
    /// <summary>Folder path with variables resolved, "/"-separated, as written in the rule.</summary>
    public required string FolderPath { get; init; }
    public required List<PlannedFile> Files { get; init; }

    /// <summary>True when the rule says to skip emails without attachments and this one had none.</summary>
    public bool Skipped { get; init; }

    public required string From { get; init; }
    public required PathVariableContext Variables { get; init; }
    public string SubjectDelimiter { get; init; } = " ";

    /// <summary>Per-email and per-sender subfolders added after the rule's folder (already safe names).</summary>
    public List<string> ExtraSubfolders { get; init; } = new();

    public static async Task<EmailFilePlan> BuildAsync(
        ReceivedEmail received, RouteDecision decision, RelayConfig cfg, string defaultFolder, CancellationToken ct)
    {
        MimeMessage mime;
        using (var ms = new MemoryStream(received.RawData))
            mime = await MimeMessage.LoadAsync(ms, ct);

        var mimeFrom  = mime.From.Mailboxes.FirstOrDefault()?.Address ?? received.EnvelopeFrom;
        var matchedTo = !string.IsNullOrWhiteSpace(decision.DeliveryToAddress)
            ? decision.DeliveryToAddress
            : string.IsNullOrWhiteSpace(decision.MatchedToAddress)
                ? (received.EnvelopeTo.FirstOrDefault() ?? "")
                : decision.MatchedToAddress;
        var atFrom = mimeFrom.IndexOf('@');
        var atTo   = matchedTo.IndexOf('@');
        var at     = received.ReceivedAt;

        var vars = new PathVariableContext
        {
            From          = mimeFrom,
            FromUpn       = atFrom > 0 ? mimeFrom[..atFrom] : mimeFrom,
            FromDomain    = atFrom > 0 ? mimeFrom[(atFrom + 1)..] : "",
            To            = matchedTo,
            ToUpn         = atTo > 0 ? matchedTo[..atTo] : matchedTo,
            ToDomain      = atTo > 0 ? matchedTo[(atTo + 1)..] : "",
            ToBaseDomain  = decision.ToBaseDomain,
            Suffix        = decision.CapturedSuffix,
            Subject       = mime.Subject ?? "",
            Date          = at.ToString("yyyy-MM-dd"),
            DateTime      = at.ToString("yyyy-MM-dd_HHmmss"),
            RegexCaptures = decision.RegexCaptures
        };

        var delim     = string.IsNullOrEmpty(decision.SubjectDelimiter) ? cfg.DefaultSubjectDelimiter : decision.SubjectDelimiter;
        var replStr   = decision.FilenameSpaceReplacement ?? cfg.FilenameSpaceReplacement;
        char? repl    = replStr.Length > 0 ? replStr[0] : null;
        var template  = decision.FilenameTemplate;
        bool hasTmpl  = !string.IsNullOrWhiteSpace(template);
        string Name(string original) => hasTmpl
            ? PathVariableResolver.ResolveFilename(template, vars, original, delim, repl)
            : SafeName(original);

        var raw  = string.IsNullOrWhiteSpace(decision.FolderPath) ? defaultFolder : decision.FolderPath;
        var path = PathVariableResolver.ResolvePath(raw, vars, delim);

        var extra = new List<string>();
        if (decision.UsePerEmailSubfolder)
            extra.Add(SafeName($"{at:yyyy-MM-dd_HHmmss} {mime.Subject}"));
        if (decision.FromSenderHandling is FromSenderHandling.AsSubfolder or FromSenderHandling.Both
            && !string.IsNullOrWhiteSpace(mimeFrom))
            extra.Add(SafeName(mimeFrom));
        foreach (var e in extra) path = $"{path}/{e}";

        var files = new List<PlannedFile>();
        var attachments = mime.BodyParts.OfType<MimePart>()
            .Where(p => p.Content != null)
            .Where(p => p.IsAttachment
                        || (decision.SaveEmbeddedImages && !string.IsNullOrWhiteSpace(p.FileName)
                            && string.Equals(p.ContentType?.MediaType, "image", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (decision.SaveWhat != SaveWhat.FullEml)
        {
            foreach (var part in attachments)
            {
                using var buf = new MemoryStream();
                part.Content!.DecodeTo(buf);
                files.Add(new PlannedFile(Name(part.FileName ?? $"attachment_{files.Count + 1}.bin"), buf.ToArray(), "attachment"));
            }
        }

        if (decision.SaveWhat == SaveWhat.AttachmentsAndBody && !string.IsNullOrWhiteSpace(mime.TextBody))
            files.Add(new PlannedFile(Name($"body_{at:yyyyMMdd_HHmmss}.txt"), Encoding.UTF8.GetBytes(mime.TextBody), "body"));

        bool skipped = files.Count == 0 && attachments.Count == 0 && decision.NoAttachmentBehavior == NoAttachmentBehavior.Skip;

        if (!skipped && (decision.SaveWhat == SaveWhat.FullEml
                         || (files.Count == 0 && decision.NoAttachmentBehavior == NoAttachmentBehavior.SaveAsEml)))
            files.Add(new PlannedFile(Name($"{at:yyyyMMdd_HHmmss}_{mime.Subject}.eml"), received.RawData, "eml"));

        return new EmailFilePlan { FolderPath = path, Files = files, Skipped = skipped, From = mimeFrom, Variables = vars,
                                  SubjectDelimiter = delim, ExtraSubfolders = extra };
    }

    /// <summary>Removes characters that are invalid in file names on Windows and cloud drives.</summary>
    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '#', '%', '*', ':', '<', '>', '?', '/', '\\', '|', '"' }).ToHashSet();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(invalid.Contains(c) ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.');
        if (s.Length > 200) s = s[..200];
        return s.Length == 0 ? "unnamed" : s;
    }
}
