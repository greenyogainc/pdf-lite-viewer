using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace PdfLiteViewer;

/// <summary>
/// Renders one output sheet at a time, keeping at most two PDF page bitmaps per sheet.
/// </summary>
public sealed class PdfPrintPaginator : DocumentPaginator
{
    private const double PrintDpi = 300;
    // WIC's largest reliable texture dimension is well under 32768 on most drivers; capping
    // the total pixel budget keeps extreme aspect-ratio pages from blowing up the
    // document writer with a single page they cannot encode.
    private const int MaxPixelArea = 36_000_000;        // ~6000 x 6000 budget
    private const int MaxPixelDimension = 6000;         // longest side, width or height

    private readonly PdfDoc _doc;
    private readonly IReadOnlyList<int> _pages;   // 0-based PDF page indices to print
    private readonly Size _pageSize;              // device-independent pixels (1/96")
    private readonly PDFtoImage.PdfRotation _rotation;
    private readonly int _pagesPerSheet;
    private readonly bool _landscape;

    /// <summary>
    /// Optional cooperative cancellation, checked between pages. <see cref="PrintJob"/> passes
    /// whatever token its caller supplied; the print preview supplies none, because a job
    /// that has been sent must survive the preview window closing. Default is
    /// <see cref="CancellationToken.None"/>.
    /// </summary>
    internal CancellationToken CancellationToken { get; set; }

    /// <param name="rotation">
    /// Snapshot of the view rotation when the job was started. The paginator runs on the
    /// print thread after the preview has closed, so it must not read the live
    /// <see cref="PdfDoc.Rotation"/> the user may change meanwhile.
    /// </param>
    public PdfPrintPaginator(PdfDoc doc, IReadOnlyList<int> pages, Size pageSize, PDFtoImage.PdfRotation rotation)
        : this(doc, pages, pageSize, rotation, 1, landscape: false)
    {
    }

    internal PdfPrintPaginator(PdfDoc doc, IReadOnlyList<int> pages, Size pageSize,
        PDFtoImage.PdfRotation rotation, int pagesPerSheet, bool landscape)
    {
        _doc = doc;
        _pages = pages;
        _pageSize = pageSize;
        _rotation = rotation;
        _pagesPerSheet = pagesPerSheet;
        _landscape = landscape;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => CountSheets(_pages.Count, _pagesPerSheet);
    public override Size PageSize { get => _pageSize; set { } }
    public override IDocumentPaginatorSource? Source => null;

    internal static int CountSheets(int pageCount, int pagesPerSheet) =>
        pageCount == 0 ? 0 : (pageCount - 1) / pagesPerSheet + 1;

    /// <summary>Scale-to-fit placement of a PDF page on the paper, shared with the preview window.</summary>
    public static Rect PlacePage(double ptW, double ptH, Size paper)
    {
        double pageW = ptW * 96.0 / 72.0;
        double pageH = ptH * 96.0 / 72.0;
        double scale = Math.Min(1.0, Math.Min(paper.Width / pageW, paper.Height / pageH));
        double drawW = pageW * scale;
        double drawH = pageH * scale;
        return new Rect((paper.Width - drawW) / 2, (paper.Height - drawH) / 2, drawW, drawH);
    }

    internal static Rect PlacePage(double ptW, double ptH, Size paper, int pagesPerSheet, int slot, bool landscape)
    {
        if (pagesPerSheet == 1) return PlacePage(ptW, ptH, paper);
        var cell = landscape
            ? new Size(paper.Width / 2, paper.Height)
            : new Size(paper.Width, paper.Height / 2);
        var rect = PlacePage(ptW, ptH, cell);
        rect.Offset(slot * (paper.Width - cell.Width), slot * (paper.Height - cell.Height));
        return rect;
    }

    public override DocumentPage GetPage(int pageNumber)
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (pageNumber < 0 || pageNumber >= PageCount) return DocumentPage.Missing;

        int first = pageNumber * _pagesPerSheet;
        int count = Math.Min(_pagesPerSheet, _pages.Count - first);
        var content = Rect.Empty;
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            for (int slot = 0; slot < count; slot++)
            {
                CancellationToken.ThrowIfCancellationRequested();
                int pdfIndex = _pages[first + slot];
                var (ptW, ptH) = _doc.GetDisplaySize(pdfIndex, _rotation);
                var rect = PlacePage(ptW, ptH, _pageSize, _pagesPerSheet, slot, _landscape);
                ctx.DrawImage(_doc.RenderPageSync(pdfIndex, PrintPixelWidth(rect), _rotation), rect);
                content.Union(rect);
            }
        }
        return new DocumentPage(visual, _pageSize, new Rect(_pageSize), content);
    }

    private static int PrintPixelWidth(Rect rect)
    {
        // Size the bitmap from the page's *display* dimensions (not the aspect ratio the
        // library gives back). One scale factor enforces both limits: the longest side —
        // width or height — stays within MaxPixelDimension, and the area within
        // MaxPixelArea. The render is driven by width with the aspect ratio preserved, so
        // only the width is passed on; Floor keeps the derived height from rounding past
        // the cap.
        double widthPx = rect.Width / 96.0 * PrintDpi;
        double heightPx = rect.Height / 96.0 * PrintDpi;
        double capScale = Math.Min(1.0, Math.Min(
            MaxPixelDimension / Math.Max(widthPx, heightPx),
            Math.Sqrt(MaxPixelArea / (widthPx * heightPx))));
        return Math.Max(1, (int)Math.Floor(widthPx * capScale));
    }
}
