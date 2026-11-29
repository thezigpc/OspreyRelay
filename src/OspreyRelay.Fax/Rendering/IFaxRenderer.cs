using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Rendering;

/// <summary>
/// Converts email attachments to fax pages (TIFF Class F, 204x196 dpi "fine" by default) and
/// received faxes back to PDF for delivery.
///
/// Supported inputs, first release: PDF, TIFF, PNG/JPEG, plain text.
/// Office documents are rejected with a clear bounce; do not shell out to Office on a server.
/// Library choice is open — prefer permissive (MIT/BSD/Apache) or LGPL used as a separate DLL.
/// Avoid AGPL (e.g. Ghostscript) since the product ships as a closed single-file exe.
/// </summary>
public interface IFaxRenderer
{
    bool CanRender(string contentType, string fileName);

    /// <summary>Renders the inputs, in order, into a single fax document.</summary>
    Task<FaxDocument> RenderAsync(IReadOnlyList<FaxInput> inputs, CancellationToken ct);

    /// <summary>Converts a received fax to PDF for email/SharePoint delivery.</summary>
    Task<byte[]> ToPdfAsync(FaxDocument fax, CancellationToken ct);
}

public sealed record FaxInput(string FileName, string ContentType, byte[] Data);
