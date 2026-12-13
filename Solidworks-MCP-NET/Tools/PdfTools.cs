using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Lets the model see PDF drawings (views, dimensions, notes, title block) so a part can be rebuilt from them.
/// Page images are rendered with PDFium (bundled via PDFtoImage); the text layer is read with PdfPig. The optional
/// zoom <c>region</c> makes dimensions on large sheets easier to inspect.
/// </summary>
[McpServerToolType]
public static class PdfTools
{
    private const int MaxPagesPerCall = 5;
    private const int MaxEdgePixels = 2000;
    private const long MaxFileBytes = 100L * 1024 * 1024;

    [McpServerTool(Name = "read_pdf"), Description("""
        Read a PDF from the machine running this MCP server: returns each page's text and a rendered image of the page.
        Use this to read engineering drawings before modelling in SolidWorks (views, dimensions, tolerances, notes,
        title block). Dimensions on a drawing are often only legible in the image, and scanned drawings have no text.

        Args:
            path: Absolute path to a .pdf file.
            pages: Pages to read, 1-based: "1", "2-4" or "1,3,5" (default "1"). At most 5 pages per call.
            dpi: Render resolution (default 150, 50-300). Images are capped at 2000 px on the longest edge, so a large
                sheet (A1, A0) is rendered at a lower effective dpi: use region to zoom in on a part of it.
            region: Optional zoom, "x,y,w,h" as fractions of the page from its top-left corner, e.g. "0,0,0.5,0.5" is
                the top-left quarter and "0.5,0,0.5,1" is the right half. The region is rendered at up to 2000 px, so
                small dimension text becomes readable. Applies to every requested page.
            include_images: Return rendered page images (default true). Set false for text only.
            include_text: Return extracted text (default true).

        Returns:
            The page count, then for each requested page its text and a PNG image.
        """)]
    public static Task<CallToolResult> ReadPdf(
        string path, string pages = "1", int dpi = 150, string? region = null, bool include_images = true, bool include_text = true)
    {
        try
        {
            return Task.FromResult(Read(path, pages, dpi, region, include_images, include_text));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"read_pdf failed: {e}");
            return Task.FromResult(Error($"[ERROR] Failed to read PDF: {e.Message}"));
        }
    }

    private static CallToolResult Read(string path, string pages, int dpi, string? region, bool images, bool text)
    {
        if (!Path.IsPathFullyQualified(path)) return Error("[ERROR] path must be an absolute path.");
        if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
            return Error("[ERROR] path must point to a .pdf file.");
        var info = new FileInfo(path);
        if (!info.Exists) return Error($"[ERROR] File not found: {path}");
        if (info.Length > MaxFileBytes) return Error($"[ERROR] PDF is larger than {MaxFileBytes / 1024 / 1024} MB.");
        if (!images && !text) return Error("[ERROR] Nothing to return: include_images and include_text are both false.");
        if (!TryParseRegion(region, out var frac, out var regionError)) return Error(regionError!);
        dpi = Math.Clamp(dpi, 50, 300);

        var bytes = File.ReadAllBytes(path);
        using var doc = PdfDocument.Open(bytes);
        var count = doc.NumberOfPages;
        var wanted = ParsePages(pages, count, out var error);
        if (error is not null) return Error($"[ERROR] {error}");

        var regionNote = frac is null ? "" : $" Zoomed to region {region}.";
        var content = new List<ContentBlock>
        {
            new TextContentBlock { Text = $"[SUCCESS] {Path.GetFileName(path)}: {count} page(s); returning page(s) {string.Join(", ", wanted)}.{regionNote}" }
        };
        foreach (var n in wanted)
        {
            var page = doc.GetPage(n);
            var sb = new StringBuilder($"--- Page {n} ({page.Width:0.#} x {page.Height:0.#} pt) ---");
            if (text)
            {
                var t = page.Text?.Trim();
                sb.Append('\n').Append(string.IsNullOrEmpty(t) ? "(no text layer on this page; use the image)" : t);
            }
            content.Add(new TextContentBlock { Text = sb.ToString() });

            if (!images) continue;

            // Bounds are in points (72 dpi) from the page's top-left; null renders the whole page.
            RectangleF? bounds = frac is { } f
                ? new RectangleF((float)(f.X * page.Width), (float)(f.Y * page.Height), (float)(f.W * page.Width), (float)(f.H * page.Height))
                : null;
            var longestPt = bounds is { } b ? Math.Max(b.Width, b.Height) : Math.Max(page.Width, page.Height);
            // Cap the longest edge so a large drawing sheet doesn't produce an enormous image.
            var effectiveDpi = Math.Max(Math.Min(dpi, (int)Math.Floor(MaxEdgePixels * 72.0 / longestPt)), 20);
            // A zoomed region is the reason to look closer, so give it the full pixel budget rather than the user dpi.
            if (bounds is not null) effectiveDpi = Math.Max((int)Math.Floor(MaxEdgePixels * 72.0 / longestPt), 20);

            using var bmp = PDFtoImage.Conversion.ToImage(new MemoryStream(bytes), n - 1, leaveOpen: false, password: null,
                options: new PDFtoImage.RenderOptions(Dpi: effectiveDpi, WithAnnotations: true, Bounds: bounds, DpiRelativeToBounds: bounds is not null));
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
            content.Add(new ImageContentBlock { Data = Encoding.ASCII.GetBytes(Convert.ToBase64String(data.ToArray())), MimeType = "image/png" });
        }
        return new CallToolResult { Content = content };
    }

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    /// <summary>"x,y,w,h" fractions of the page (0-1) -> region, or null for the whole page.</summary>
    internal static bool TryParseRegion(string? spec, out (double X, double Y, double W, double H)? region, out string? error)
    {
        region = null; error = null;
        if (string.IsNullOrWhiteSpace(spec)) return true;
        var parts = spec.Split(',', StringSplitOptions.TrimEntries);
        var v = new double[4];
        if (parts.Length != 4 || !parts.Select((p, i) => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])).All(ok => ok))
        { error = $"[ERROR] Invalid region '{spec}'. Use \"x,y,w,h\" as fractions 0-1, e.g. \"0,0,0.5,0.5\"."; return false; }
        if (v[0] < 0 || v[1] < 0 || v[2] <= 0 || v[3] <= 0 || v[0] + v[2] > 1.0001 || v[1] + v[3] > 1.0001)
        { error = $"[ERROR] Region '{spec}' must lie inside the page: x,y >= 0, w,h > 0, x+w <= 1 and y+h <= 1."; return false; }
        region = (v[0], v[1], v[2], v[3]);
        return true;
    }

    /// <summary>"1", "2-4", "1,3,5" -> distinct ascending 1-based page numbers within range.</summary>
    internal static List<int> ParsePages(string spec, int pageCount, out string? error)
    {
        error = null;
        var set = new SortedSet<int>();
        foreach (var part in (spec ?? "1").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(bounds[0], out var a) || (bounds.Length == 2 && !int.TryParse(bounds[1], out _)))
            { error = $"Invalid pages value '{spec}'. Use e.g. \"1\", \"2-4\" or \"1,3,5\"."; return []; }
            var b = bounds.Length == 2 ? int.Parse(bounds[1]) : a;
            if (a < 1 || b < a || b > pageCount)
            { error = $"Pages '{part}' out of range; the document has {pageCount} page(s)."; return []; }
            for (var i = a; i <= b; i++) set.Add(i);
        }
        if (set.Count == 0) { error = "No pages requested."; return []; }
        if (set.Count > MaxPagesPerCall)
        { error = $"Too many pages ({set.Count}); at most {MaxPagesPerCall} per call."; return []; }
        return [.. set];
    }
}
