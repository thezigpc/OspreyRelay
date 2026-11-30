using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using OspreyRelay.Fax.Model;

namespace OspreyRelay.Fax.Rendering;

/// <summary>Text for an optional cover page.</summary>
public sealed record FaxCover(string To, string From, string? Subject, string? Body, int Pages, DateTime When, string? StationId);

/// <summary>
/// Turns what people send (PDF, TIFF, PNG/JPEG/GIF/BMP, plain text) into fax pages: 1728 pixels
/// wide (the T.4 page width), 204×196 dpi "fine", 1-bit, CCITT G4, multi-page TIFF.
/// Uses only Windows: PDFs are drawn by Windows.Data.Pdf (the PDF engine built into Windows
/// 10/11 and Server 2019+), everything else by GDI+. Office documents are refused — print them
/// to PDF first; a server must not run Office.
/// </summary>
public sealed class FaxRenderer : IFaxRenderer
{
    public const int PageWidth = 1728;
    public const float DpiX = 204, DpiY = 196;
    private const double PrintableWidthIn = PageWidth / 204.0;   // 8.47 in
    private const double LetterHeightIn = 11.0, MaxHeightIn = 14.0;

    private static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".gif", ".bmp" };

    public bool CanRender(string contentType, string fileName) => Kind(contentType, fileName) != InputKind.None;

    public static bool IsOfficeOrUnsupported(string contentType, string fileName) =>
        Kind(contentType, fileName) == InputKind.None;

    public async Task<FaxDocument> RenderAsync(IReadOnlyList<FaxInput> inputs, CancellationToken ct) =>
        await RenderAsync(inputs, null, ct);

    /// <summary>Renders the inputs in order, with an optional cover page first.</summary>
    public async Task<FaxDocument> RenderAsync(IReadOnlyList<FaxInput> inputs, FaxCover? cover, CancellationToken ct)
    {
        var pages = new List<Bitmap>();
        try
        {
            foreach (var input in inputs)
            {
                ct.ThrowIfCancellationRequested();
                switch (Kind(input.ContentType, input.FileName))
                {
                    case InputKind.Pdf:   pages.AddRange(await RenderPdfAsync(input)); break;
                    case InputKind.Tiff:  pages.AddRange(RenderImage(input, tiff: true)); break;
                    case InputKind.Image: pages.AddRange(RenderImage(input, tiff: false)); break;
                    case InputKind.Text:  pages.AddRange(RenderText(DecodeText(input.Data), monospace: true)); break;
                    default: throw new FaxRenderException($"'{input.FileName}' can't be faxed. Send a PDF, TIFF, image or text file.");
                }
            }
            if (pages.Count == 0) throw new FaxRenderException("There is nothing to fax.");

            if (cover != null)
                pages.Insert(0, RenderCover(cover with { Pages = pages.Count + 1 }));

            return new FaxDocument { Tiff = EncodeTiff(pages), PageCount = pages.Count };
        }
        finally
        {
            foreach (var p in pages) p.Dispose();
        }
    }

    /// <summary>Renders text (an email body) as fax pages.</summary>
    public FaxDocument RenderTextDocument(string text)
    {
        var pages = RenderText(text, monospace: false);
        try { return new FaxDocument { Tiff = EncodeTiff(pages), PageCount = pages.Count }; }
        finally { foreach (var p in pages) p.Dispose(); }
    }

    public Task<byte[]> ToPdfAsync(FaxDocument fax, CancellationToken ct) => Task.FromResult(FaxImaging.TiffToPdf(fax.Tiff));

    // ── Inputs ───────────────────────────────────────────────────────────────

    private enum InputKind { None, Pdf, Tiff, Image, Text }

    private static InputKind Kind(string contentType, string fileName)
    {
        var ct = contentType.ToLowerInvariant();
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ct == "application/pdf" || ext == ".pdf") return InputKind.Pdf;
        if (ct is "image/tiff" or "image/tif" || ext is ".tif" or ".tiff") return InputKind.Tiff;
        if (ct is "image/png" or "image/jpeg" or "image/jpg" or "image/gif" or "image/bmp" || ImageExt.Contains(ext)) return InputKind.Image;
        if (ct == "text/plain" || ext == ".txt") return InputKind.Text;
        // Generic types: decide by extension only.
        if (ct is "application/octet-stream" or "") return InputKind.None;
        return InputKind.None;
    }

    private static string DecodeText(byte[] data)
    {
        using var sr = new StreamReader(new MemoryStream(data), detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    private static async Task<List<Bitmap>> RenderPdfAsync(FaxInput input)
    {
        Windows.Data.Pdf.PdfDocument doc;
        var src = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        try
        {
            await src.WriteAsync(input.Data.AsBuffer());
            src.Seek(0);
            doc = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(src);
        }
        catch (Exception ex)
        {
            src.Dispose();
            throw new FaxRenderException($"'{input.FileName}' could not be opened as a PDF " +
                                         $"(damaged or password-protected?): {ex.Message}");
        }

        var pages = new List<Bitmap>();
        try
        {
            for (uint i = 0; i < doc.PageCount; i++)
            {
                using var page = doc.GetPage(i);
                // Page size in inches; rotated pages report their displayed size.
                double wIn = page.Size.Width / 72.0, hIn = page.Size.Height / 72.0;
                const double renderDpi = 300;
                using var outStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(outStream, new Windows.Data.Pdf.PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, wIn * renderDpi),
                    DestinationHeight = (uint)Math.Max(1, hIn * renderDpi),
                    BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                });
                using var stream = outStream.AsStreamForRead();
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                ms.Position = 0;
                using var bmp = new Bitmap(ms);
                pages.Add(FitToPage(bmp, wIn, hIn, fitWidth: true, dither: false));
            }
        }
        finally { src.Dispose(); }
        return pages;
    }

    private static List<Bitmap> RenderImage(FaxInput input, bool tiff)
    {
        var pages = new List<Bitmap>();
        Image img;
        var ms = new MemoryStream(input.Data);
        try { img = Image.FromStream(ms); }
        catch (Exception ex) { ms.Dispose(); throw new FaxRenderException($"'{input.FileName}' is not a readable image: {ex.Message}"); }

        using (ms)
        using (img)
        {
            int frames = tiff ? img.GetFrameCount(FrameDimension.Page) : 1;
            for (int i = 0; i < frames; i++)
            {
                if (tiff) img.SelectActiveFrame(FrameDimension.Page, i);
                double xres = img.HorizontalResolution, yres = img.VerticalResolution;

                // Already a fax page (e.g. a copier's I-Fax TIFF): keep its pixels exactly.
                if (img.Width == PageWidth && Image.GetPixelFormatSize(img.PixelFormat) == 1 &&
                    Math.Abs(xres - 204) < 8 && (Math.Abs(yres - 196) < 8 || Math.Abs(yres - 98) < 8))
                {
                    var copy = new Bitmap(img);
                    using (copy) pages.Add(ToOneBit(copy, dither: false, (float)xres, (float)yres));
                    continue;
                }

                // Physical size from the image's DPI when it's believable, else fit to a letter page.
                bool dpiKnown = xres >= 50 && yres >= 50 && img.Width / xres <= 17 && img.Height / yres <= 17;
                double wIn = dpiKnown ? img.Width / xres : 0, hIn = dpiKnown ? img.Height / yres : 0;
                using var bmp = new Bitmap(img);
                bool photo = !tiff && Image.GetPixelFormatSize(img.PixelFormat) > 8;
                pages.Add(FitToPage(bmp, wIn, hIn, fitWidth: tiff && dpiKnown, dither: photo));
            }
        }
        return pages;
    }

    // ── Layout ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Scales a page image onto a fax page. With a known physical size the content keeps its size
    /// (shrunk to fit if wider than the fax width or longer than legal); <paramref name="fitWidth"/>
    /// also enlarges narrow documents to the full width. Without a size the image is fitted inside a
    /// letter page. Landscape pages are turned to portrait, as fax machines do.
    /// </summary>
    private static Bitmap FitToPage(Bitmap src, double wIn, double hIn, bool fitWidth, bool dither)
    {
        int sw = src.Width, sh = src.Height;
        bool rotate = sw > sh * 1.05 && (wIn <= 0 || wIn > PrintableWidthIn + 0.1);
        if (rotate)
        {
            src.RotateFlip(RotateFlipType.Rotate90FlipNone);
            (sw, sh) = (sh, sw);
            (wIn, hIn) = (hIn, wIn);
        }

        double scale;   // inches of output per inch of content
        if (wIn <= 0 || hIn <= 0)
        {
            // Unknown size: fit inside letter, keep aspect.
            wIn = PrintableWidthIn; hIn = (double)sh / sw * wIn;
            scale = Math.Min(1, LetterHeightIn / hIn);
        }
        else
        {
            scale = fitWidth ? PrintableWidthIn / wIn : Math.Min(1, PrintableWidthIn / wIn);
            if (hIn * scale > MaxHeightIn) scale = MaxHeightIn / hIn;
        }

        int outW = Math.Min(PageWidth, (int)Math.Round(wIn * scale * DpiX));
        int outH = Math.Max(1, (int)Math.Round(hIn * scale * DpiY));
        // A fax page may be any length; a small image makes a short page, but not under 3 inches.
        int pageH = Math.Max(outH, (int)(3 * DpiY));

        using var canvas = new Bitmap(PageWidth, pageH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            int x = (PageWidth - outW) / 2;
            g.DrawImage(src, new Rectangle(x, 0, outW, outH));
        }
        return ToOneBit(canvas, dither, DpiX, DpiY);
    }

    private static List<Bitmap> RenderText(string text, bool monospace)
    {
        var pages = new List<Bitmap>();
        using var font = new Font(monospace ? "Consolas" : "Arial", monospace ? 10f : 11f, GraphicsUnit.Point);
        const float margin = 0.75f;
        int pageH = (int)(LetterHeightIn * DpiY);
        var lines = new Queue<string>(text.Replace("\r\n", "\n").Replace('\t', ' ').Split('\n'));
        if (lines.Count == 0) lines.Enqueue("");

        while (lines.Count > 0)
        {
            using var canvas = NewTextPage(pageH);
            using (var g = Graphics.FromImage(canvas))
            {
                g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                g.PageUnit = GraphicsUnit.Inch;
                float y = margin, maxW = (float)(PrintableWidthIn - 2 * margin), lineH = font.GetHeight(g);
                while (lines.Count > 0 && y + lineH <= LetterHeightIn - margin)
                {
                    var line = lines.Dequeue();
                    var (fits, rest) = Wrap(g, font, line, maxW);
                    g.DrawString(fits, font, Brushes.Black, margin, y);
                    y += lineH;
                    if (rest != null) PushFront(lines, rest);
                }
            }
            pages.Add(ToOneBit(canvas, dither: false, DpiX, DpiY));
        }
        return pages;
    }

    private static Bitmap RenderCover(FaxCover c)
    {
        int pageH = (int)(LetterHeightIn * DpiY);
        using var canvas = NewTextPage(pageH);
        using (var g = Graphics.FromImage(canvas))
        {
            g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            g.PageUnit = GraphicsUnit.Inch;
            using var title = new Font("Arial", 36f, FontStyle.Bold, GraphicsUnit.Point);
            using var label = new Font("Arial", 12f, FontStyle.Bold, GraphicsUnit.Point);
            using var value = new Font("Arial", 12f, GraphicsUnit.Point);
            using var body = new Font("Arial", 11f, GraphicsUnit.Point);
            float x = 0.75f, y = 0.75f, maxW = (float)(PrintableWidthIn - 1.5);

            g.DrawString("FAX", title, Brushes.Black, x, y);
            y += title.GetHeight(g) + 0.2f;
            using (var pen = new Pen(Color.Black, 0.02f)) g.DrawLine(pen, x, y, x + maxW, y);
            y += 0.2f;

            void Row(string name, string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                g.DrawString(name, label, Brushes.Black, x, y);
                g.DrawString(text, value, Brushes.Black, x + 1.3f, y);
                y += value.GetHeight(g) + 0.08f;
            }
            Row("To:", c.To);
            Row("From:", c.From);
            Row("Date:", c.When.ToString("yyyy-MM-dd HH:mm"));
            Row("Pages:", $"{c.Pages} (including this page)");
            Row("Subject:", c.Subject);
            Row("Fax ID:", c.StationId);
            y += 0.2f;
            using (var pen = new Pen(Color.Black, 0.02f)) g.DrawLine(pen, x, y, x + maxW, y);
            y += 0.25f;

            if (!string.IsNullOrWhiteSpace(c.Body))
            {
                var lines = new Queue<string>(c.Body.Replace("\r\n", "\n").Split('\n'));
                float lineH = body.GetHeight(g);
                while (lines.Count > 0 && y + lineH <= LetterHeightIn - 0.75)
                {
                    var (fits, rest) = Wrap(g, body, lines.Dequeue(), maxW);
                    g.DrawString(fits, body, Brushes.Black, x, y);
                    y += lineH;
                    if (rest != null) PushFront(lines, rest);
                }
                if (lines.Count > 0) g.DrawString("…", body, Brushes.Black, x, y);
            }
        }
        return ToOneBit(canvas, dither: false, DpiX, DpiY);
    }

    private static Bitmap NewTextPage(int height)
    {
        var bmp = new Bitmap(PageWidth, height, PixelFormat.Format24bppRgb);
        bmp.SetResolution(DpiX, DpiY);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        return bmp;
    }

    /// <summary>The longest leading part of <paramref name="line"/> that fits, broken at a space
    /// when possible; the rest (or null).</summary>
    private static (string fits, string? rest) Wrap(Graphics g, Font font, string line, float maxW)
    {
        if (line.Length == 0 || g.MeasureString(line, font).Width <= maxW) return (line, null);
        int lo = 1, hi = line.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (g.MeasureString(line[..mid], font).Width <= maxW) lo = mid; else hi = mid - 1;
        }
        int cut = line.LastIndexOf(' ', Math.Max(0, lo - 1), lo);
        if (cut <= 0) cut = lo;
        return (line[..cut].TrimEnd(), line[cut..].TrimStart());
    }

    private static void PushFront(Queue<string> q, string item)
    {
        var rest = q.ToArray();
        q.Clear();
        q.Enqueue(item);
        foreach (var r in rest) q.Enqueue(r);
    }

    // ── 1-bit conversion and TIFF encoding ───────────────────────────────────

    /// <summary>Thresholds for a 6×6 clustered-dot screen: dots grow from the cell centre.</summary>
    private static readonly int[] Halftone = BuildHalftone(6);

    private static int[] BuildHalftone(int n)
    {
        double c = (n - 1) / 2.0;
        var order = Enumerable.Range(0, n * n)
            .OrderBy(i => Math.Pow(i % n - c, 2) + Math.Pow(i / n - c, 2)).ThenBy(i => i).ToArray();
        var t = new int[n * n];
        // The pixel ranked k-th turns black once darkness exceeds k/(n²): threshold = 255·(1 − (k+0.5)/n²).
        for (int k = 0; k < order.Length; k++) t[order[k]] = (int)Math.Round(255 * (1 - (k + 0.5) / order.Length));
        return t;
    }

    /// <summary>Black and white at the given resolution. Text and line art are thresholded;
    /// photos are halftoned so they stay recognisable.</summary>
    private static Bitmap ToOneBit(Bitmap src, bool dither, float dpiX, float dpiY)
    {
        int w = src.Width, h = src.Height;
        var gray = new byte[w * h];
        using (var rgb = src.PixelFormat == PixelFormat.Format24bppRgb ? null : new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            var use = src;
            if (rgb != null)
            {
                using (var g = Graphics.FromImage(rgb)) { g.Clear(Color.White); g.DrawImage(src, 0, 0, w, h); }
                use = rgb;
            }
            var data = use.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var row = new byte[Math.Abs(data.Stride)];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    for (int x = 0; x < w; x++)
                    {
                        int b = row[x * 3], gg = row[x * 3 + 1], r = row[x * 3 + 2];
                        gray[y * w + x] = (byte)((r * 299 + gg * 587 + b * 114) / 1000);
                    }
                }
            }
            finally { use.UnlockBits(data); }
        }

        var dst = new Bitmap(w, h, PixelFormat.Format1bppIndexed);
        dst.SetResolution(dpiX, dpiY);
        var d = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format1bppIndexed);
        try
        {
            var outRow = new byte[Math.Abs(d.Stride)];
            const int cell = 6;   // clustered-dot halftone cell (≈34 lines per inch at fax resolution)
            for (int y = 0; y < h; y++)
            {
                Array.Clear(outRow);
                for (int x = 0; x < w; x++)
                {
                    int v = gray[y * w + x];
                    // Text/line art: threshold (faxes favour dark so thin text stays visible).
                    // Photos: clustered-dot halftone like a fax machine. Error diffusion looks finer
                    // but its isolated dots compress terribly under G4 (a page can take minutes to send).
                    bool white = !dither ? v >= 160
                               : v >= 240 || (v > 15 && v >= Halftone[(y % cell) * cell + x % cell]);
                    if (white) outRow[x >> 3] |= (byte)(0x80 >> (x & 7));   // palette: 0 black, 1 white
                }
                Marshal.Copy(outRow, 0, d.Scan0 + y * d.Stride, outRow.Length);
            }
        }
        finally { dst.UnlockBits(d); }
        return dst;
    }

    /// <summary>Multi-page TIFF, CCITT G4, one 1-bit page per bitmap.</summary>
    public static byte[] EncodeTiff(IReadOnlyList<Bitmap> pages)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/tiff");
        using var ep = new EncoderParameters(2);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression, (long)EncoderValue.CompressionCCITT4);
        ep.Param[1] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.MultiFrame);

        using var ms = new MemoryStream();
        var first = pages[0];
        first.Save(ms, codec, ep);
        for (int i = 1; i < pages.Count; i++)
        {
            ep.Param[1] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.FrameDimensionPage);
            first.SaveAdd(pages[i], ep);
        }
        if (pages.Count > 1)
        {
            ep.Param[1] = new EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)EncoderValue.Flush);
            first.SaveAdd(ep);
        }
        return ms.ToArray();
    }
}

/// <summary>A document that can't be turned into fax pages; the message is shown to the sender.</summary>
public sealed class FaxRenderException(string message) : Exception(message);
