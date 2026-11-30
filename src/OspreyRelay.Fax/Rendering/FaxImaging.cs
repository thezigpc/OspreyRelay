using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace OspreyRelay.Fax.Rendering;

/// <summary>
/// Received-fax imaging with no third-party libraries: TIFF → PDF, and printing. Windows' own
/// TIFF decoder (GDI+) reads every fax variant (G3 1D/2D, G4, either bit order); pages are
/// stored in the PDF as deflate-compressed 1-bit images, sized from the fax resolution so
/// normal-resolution (204×98 dpi) pages are not squashed.
/// </summary>
public static class FaxImaging
{
    public static int PageCount(byte[] tiff)
    {
        using var ms = new MemoryStream(tiff);
        using var img = Image.FromStream(ms);
        return img.GetFrameCount(FrameDimension.Page);
    }

    public static byte[] TiffToPdf(byte[] tiff, string? title = null, int maxPages = int.MaxValue)
    {
        var pages = new List<(int w, int h, double wPt, double hPt, byte[] data, bool invert)>();
        using (var ms = new MemoryStream(tiff))
        using (var img = Image.FromStream(ms))
        {
            int count = Math.Min(maxPages, img.GetFrameCount(FrameDimension.Page));
            for (int i = 0; i < count; i++)
            {
                img.SelectActiveFrame(FrameDimension.Page, i);
                using var bmp = new Bitmap(img);
                var (data, invert) = OneBitRows(bmp);
                double xres = img.HorizontalResolution > 1 ? img.HorizontalResolution : 204;
                double yres = img.VerticalResolution > 1 ? img.VerticalResolution : 196;
                pages.Add((bmp.Width, bmp.Height, bmp.Width / xres * 72, bmp.Height / yres * 72, Deflate(data), invert));
            }
        }
        return BuildPdf(pages, title);
    }

    /// <summary>Prints every page of a fax on the named Windows printer, fitted to the page.</summary>
    public static void Print(byte[] tiff, string printerName, string documentName)
    {
        using var ms = new MemoryStream(tiff);
        using var img = Image.FromStream(ms);
        int count = img.GetFrameCount(FrameDimension.Page), page = 0;

        using var doc = new PrintDocument { DocumentName = documentName };
        doc.PrinterSettings.PrinterName = printerName;
        if (!doc.PrinterSettings.IsValid)
            throw new InvalidOperationException($"Printer '{printerName}' was not found.");
        doc.PrintController = new StandardPrintController();   // no "Printing…" dialog in the service
        doc.PrintPage += (_, e) =>
        {
            img.SelectActiveFrame(FrameDimension.Page, page);
            // Physical size from the fax resolution, then fit inside the printable area.
            double wIn = img.Width / (img.HorizontalResolution > 1 ? img.HorizontalResolution : 204);
            double hIn = img.Height / (img.VerticalResolution > 1 ? img.VerticalResolution : 196);
            var area = e.MarginBounds;
            double scale = Math.Min(area.Width / (wIn * 100), area.Height / (hIn * 100));
            e.Graphics!.DrawImage(img, new RectangleF(area.Left, area.Top, (float)(wIn * 100 * scale), (float)(hIn * 100 * scale)));
            e.HasMorePages = ++page < count;
        };
        doc.Print();
    }

    // 1-bit rows, MSB first, each row padded to a byte; plus whether 0 bits mean white.
    private static (byte[] data, bool zeroIsWhite) OneBitRows(Bitmap src)
    {
        using var bw = src.PixelFormat == PixelFormat.Format1bppIndexed ? (Bitmap)src.Clone() : ToOneBit(src);
        var rect = new Rectangle(0, 0, bw.Width, bw.Height);
        var bits = bw.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format1bppIndexed);
        try
        {
            int rowBytes = (bw.Width + 7) / 8;
            var data = new byte[rowBytes * bw.Height];
            var row = new byte[Math.Abs(bits.Stride)];
            for (int y = 0; y < bw.Height; y++)
            {
                Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
                Buffer.BlockCopy(row, 0, data, y * rowBytes, rowBytes);
            }
            var c = bw.Palette.Entries.Length > 0 ? bw.Palette.Entries[0] : Color.Black;
            return (data, c.GetBrightness() > 0.5f);
        }
        finally { bw.UnlockBits(bits); }
    }

    private static Bitmap ToOneBit(Bitmap src)
    {
        var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format1bppIndexed);
        var rect = new Rectangle(0, 0, src.Width, src.Height);
        var d = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format1bppIndexed);
        try
        {
            var row = new byte[Math.Abs(d.Stride)];
            for (int y = 0; y < src.Height; y++)
            {
                Array.Clear(row);
                for (int x = 0; x < src.Width; x++)
                    if (src.GetPixel(x, y).GetBrightness() >= 0.5f) row[x >> 3] |= (byte)(0x80 >> (x & 7));
                Marshal.Copy(row, 0, d.Scan0 + y * d.Stride, row.Length);
            }
        }
        finally { dst.UnlockBits(d); }
        return dst;   // default 1bpp palette: index 0 = black, 1 = white
    }

    private static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    private static byte[] BuildPdf(List<(int w, int h, double wPt, double hPt, byte[] data, bool zeroIsWhite)> pages, string? title)
    {
        var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Raw(string s) { var b = Encoding.ASCII.GetBytes(s); pdf.Write(b); }
        void Obj(string body) { offsets.Add(pdf.Position); Raw($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        void StreamObj(string dict, byte[] data)
        {
            offsets.Add(pdf.Position);
            Raw($"{offsets.Count} 0 obj\n{dict.TrimEnd('>', ' ')} /Length {data.Length} >>\nstream\n");
            pdf.Write(data);
            Raw("\nendstream\nendobj\n");
        }

        Raw("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        // 1 catalog, 2 pages tree, 3 info, then per page: page, content, image.
        int n = pages.Count;
        var kids = string.Join(" ", Enumerable.Range(0, n).Select(i => $"{4 + i * 3} 0 R"));
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj($"<< /Type /Pages /Kids [{kids}] /Count {n} >>");
        Obj($"<< /Producer (Osprey Relay) /Title ({Escape(title ?? "Fax")}) >>");

        for (int i = 0; i < n; i++)
        {
            var p = pages[i];
            int pageObj = 4 + i * 3, contentObj = pageObj + 1, imageObj = pageObj + 2;
            string w = p.wPt.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            string h = p.hPt.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] " +
                $"/Resources << /XObject << /Im{i} {imageObj} 0 R >> >> /Contents {contentObj} 0 R >>");
            StreamObj("<< >>", Encoding.ASCII.GetBytes($"q {w} 0 0 {h} 0 0 cm /Im{i} Do Q"));
            // DeviceGray 1-bit: 0 = black. Flip with /Decode when the source's 0 bits are white.
            StreamObj($"<< /Type /XObject /Subtype /Image /Width {p.w} /Height {p.h} /ColorSpace /DeviceGray " +
                      $"/BitsPerComponent 1 /Filter /FlateDecode{(p.zeroIsWhite ? " /Decode [1 0]" : "")} >>", p.data);
        }

        long xref = pdf.Position;
        Raw($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Raw($"{o:D10} 00000 n \n");
        Raw($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R /Info 3 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    private static string Escape(string s) =>
        new string(s.Where(c => c >= 32 && c < 127).ToArray()).Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
}
