using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;
using OspreyRelay.Core.Smtp;

namespace OspreyRelay.Core.Storage;

/// <summary>
/// Stores routed email (and FTP uploads) in a local or network folder: D:\Scans\%date% or
/// \\server\share\Faxes. Used by Osprey Relay Edge, and by any edition for LocalFolder rules.
///
/// The service runs as LocalSystem, which reaches a UNC share as the computer account
/// (DOMAIN\SERVER$). Grant that account write access on the share, or run the service as a
/// domain user that has it.
/// </summary>
public sealed class LocalFileStorer : IFileStorer
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;

    public LocalFileStorer(ConfigManager config, RelayLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task StoreAsync(ReceivedEmail received, RouteDecision decision, CancellationToken ct)
    {
        var cfg = _config.Config;
        var plan = await EmailFilePlan.BuildAsync(received, decision, cfg, defaultFolder: "", ct);
        if (plan.Skipped)
        {
            _logger.Warning($"No attachments found — skipped per rule (from {plan.From})");
            return;
        }

        var folder = ResolveLocal(decision.FolderPath, plan.Variables, plan.SubjectDelimiter);
        foreach (var sub in plan.ExtraSubfolders) folder = Path.Combine(folder, sub);
        folder = ResolveFolder(decision.FolderPath, folder);
        if (cfg.CreateMissingFolders) Directory.CreateDirectory(folder);

        foreach (var file in plan.Files)
        {
            var path = await WriteAsync(folder, file.Name, file.Data, cfg.FileConflictBehavior, ct);
            _logger.Info($"Saved {file.Kind}: {path} ({file.Data.Length / 1024.0:F1} KB)");
        }
        _logger.Success($"Stored {plan.Files.Count} item(s) from {plan.From} → {folder}");
    }

    public async Task StoreRawFileAsync(string originalFilename, byte[] data, FtpRouteDecision decision,
        PathVariableContext varCtx, CancellationToken ct)
    {
        var cfg = _config.Config;
        var folder = ResolveFolder(decision.FolderPath, ResolveLocal(decision.FolderPath, varCtx, " "));
        if (cfg.CreateMissingFolders) Directory.CreateDirectory(folder);

        var name = !string.IsNullOrWhiteSpace(decision.FilenameTemplate)
            ? PathVariableResolver.ResolveFilename(decision.FilenameTemplate, varCtx, originalFilename)
            : EmailFilePlan.SafeName(originalFilename);
        var path = await WriteAsync(folder, name, data, cfg.FileConflictBehavior, ct);
        _logger.Success($"FTP stored: {path} ({data.Length / 1024.0:F1} KB)");
    }

    /// <summary>
    /// Resolves a local folder template one level at a time. The drive or \\server\share root and
    /// fixed levels are kept as typed; a level containing %variables% is resolved and then made a
    /// safe single name, so email content can never add separators or "..".
    /// </summary>
    public static string ResolveLocal(string template, PathVariableContext vars, string subjectDelimiter)
    {
        if (string.IsNullOrWhiteSpace(template))
            throw new InvalidOperationException("The rule has no folder path. Set a local or network folder, e.g. D:\\Scans or \\\\server\\share\\Scans.");

        var tpl = template.Trim().Replace('/', '\\');
        if (!Path.IsPathFullyQualified(tpl))
            throw new InvalidOperationException($"'{template}' is not a full path. Use a drive path (D:\\Scans) or a network path (\\\\server\\share\\Scans).");

        var parts = tpl.Split('\\');
        int rootCount = tpl.StartsWith(@"\\") ? 4 : 1;          // "", "", server, share  |  "C:"
        var result = string.Join('\\', parts.Take(rootCount)) + '\\';

        foreach (var part in parts.Skip(rootCount).Where(p => p.Length > 0))
        {
            string level;
            if (part.Contains('%'))
                level = EmailFilePlan.SafeName(PathVariableResolver.ResolveFilename(part, vars, part, subjectDelimiter));
            else if (part is "." or "..")
                throw new InvalidOperationException($"'{template}' contains '{part}'. Use a plain folder path.");
            else
                level = part;
            result = Path.Combine(result, level);
        }
        return result;
    }

    /// <summary>
    /// Turns the rule's folder template and its resolved form into a full Windows path, and checks
    /// the result stays inside the template's fixed part: variables come from email content, and
    /// must not be able to walk the path elsewhere ("..", rooted values).
    /// </summary>
    public static string ResolveFolder(string template, string resolved)
    {
        if (string.IsNullOrWhiteSpace(template))
            throw new InvalidOperationException("The rule has no folder path. Set a local or network folder, e.g. D:\\Scans or \\\\server\\share\\Scans.");

        var tpl  = template.Replace('/', '\\').Trim();
        var full = resolved.Replace('/', '\\').Trim();
        if (!Path.IsPathFullyQualified(tpl))
            throw new InvalidOperationException($"'{template}' is not a full path. Use a drive path (D:\\Scans) or a network path (\\\\server\\share\\Scans).");

        // The part before the first variable is fixed by the admin; the result must stay under it.
        var pct = tpl.IndexOf('%');
        var fixedPart = pct < 0 ? tpl : tpl[..pct];
        var cut = fixedPart.LastIndexOf('\\');
        var root = Path.GetFullPath(cut >= 2 ? fixedPart[..(cut + 1)] : fixedPart);
        var final = Path.GetFullPath(full);

        var rootWithSep = root.EndsWith('\\') ? root : root + "\\";
        if (!final.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
            !final.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Resolved folder '{final}' is outside '{root}'. Check the rule's variables.");

        return final;
    }

    private static async Task<string> WriteAsync(string folder, string name, byte[] data,
        FileConflictBehavior conflict, CancellationToken ct)
    {
        var path = Path.Combine(folder, EmailFilePlan.SafeName(name));
        if (File.Exists(path))
        {
            switch (conflict)
            {
                case FileConflictBehavior.Fail:
                    throw new IOException($"{path} already exists.");
                case FileConflictBehavior.Replace:
                    break;
                default:
                    var stem = Path.GetFileNameWithoutExtension(path);
                    var ext  = Path.GetExtension(path);
                    for (int i = 1; File.Exists(path); i++)
                        path = Path.Combine(folder, $"{stem} ({i}){ext}");
                    break;
            }
        }

        // Write to a temp name, then move: a share watcher or printer script never sees half a file.
        var tmp = path + ".partial";
        await File.WriteAllBytesAsync(tmp, data, ct);
        File.Move(tmp, path, overwrite: true);
        return path;
    }
}
