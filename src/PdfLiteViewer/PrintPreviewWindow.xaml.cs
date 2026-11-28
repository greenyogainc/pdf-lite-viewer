using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PdfLiteViewer;

/// <summary>
/// The app's one print surface: live preview (same scale-to-fit math as the
/// paginator), page and sheet layout options, printer picker and copies — Print sends
/// the job directly, no second OS dialog. (The Win11 print dialog's built-in
/// preview pane only serves the UWP print pipeline, so it can't be used here.)
///
/// Every call into the print spooler — enumerating queues, reading a paper size,
/// sending the job — goes through <see cref="PrintJob"/> on a worker thread, so a
/// slow or offline printer can never freeze this window.
/// </summary>
public partial class PrintPreviewWindow : Window
{
    private readonly PdfDoc _doc;
    private readonly int _currentDocPage;
    private Size _media = PrintJob.FallbackPaper;
    private PageOrientation? _printerOrientation;
    private PageOrientation? _orientationOverride;
    private bool _updatingOrientation = true;
    private int _paperGeneration;
    private List<int> _pages = new();
    private int _previewIndex;  // index in _pages of the first page on the displayed sheet
    private CancellationTokenSource _cts = new();
    private bool _printing;
    private int _showGeneration;

    /// <summary>
    /// Test seam: tools/HangProbe swaps in a render it can hold open, to prove an
    /// overtaken page can no longer land on screen. Null — and unused — in production.
    /// </summary>
    internal Func<int, int, CancellationToken, Task<BitmapSource>>? RenderOverride;

    /// <summary>
    /// Test seam: tools/HangProbe holds a job open to prove the window commits to it
    /// (settings, Print and Cancel disabled until the spooler has the document). Null in
    /// production.
    /// </summary>
    internal Func<Task>? PrintOverride;

    public PrintPreviewWindow(PdfDoc doc, int currentDocPage)
    {
        InitializeComponent();
        _updatingOrientation = false;
        Strings.ApplyFlowDirection(this);
        _doc = doc;
        _currentDocPage = currentDocPage;
        Title = string.Format(Strings.Get("PrintWindowTitleFormat"), System.IO.Path.GetFileName(doc.FilePath));

        PrintBtn.IsEnabled = false;         // until a printer is known
        ApplyPaperSize(_media);             // letter placeholder until the printer is known
        RebuildPages();
        _ = LoadPrintersAsync();
    }

    private async Task LoadPrintersAsync()
    {
        var (names, defaultName) = await Task.Run(PrintJob.EnumerateQueues);
        if (!IsLoaded && !IsVisible) return;

        foreach (var name in names)
            PrinterBox.Items.Add(name);

        PrinterBox.SelectedItem = PickPrinter(names, defaultName);
        if (!IsLoaded)
        {
            UpdatePrintEnabled();
            await UpdatePaperSizeAsync();
        }
    }

    /// <summary>The default printer when the list has it, otherwise the first one (null for an empty list).</summary>
    internal static string? PickPrinter(IReadOnlyList<string> names, string? defaultName) =>
        defaultName is not null && names.Contains(defaultName) ? defaultName : names.FirstOrDefault();

    private async Task UpdatePaperSizeAsync()
    {
        int generation = ++_paperGeneration;
        if (PrinterBox.SelectedItem is not string name) return;
        if (_orientationOverride is null) SetOrientationSelection(-1);

        var (media, orientation) = await Task.Run(() => PrintJob.ReadPaper(name));

        if (generation != _paperGeneration) return;

        _media = media ?? PrintJob.FallbackPaper;
        _printerOrientation = orientation;
        if (_orientationOverride is null)
            SetOrientationSelection(PrintJob.IsLandscape(orientation) ? 1 : 0);
        await ShowPageAsync();
    }

    private void SetOrientationSelection(int index)
    {
        _updatingOrientation = true;
        OrientationBox.SelectedIndex = index;
        _updatingOrientation = false;
    }

    private PageOrientation Orientation => (_orientationOverride ?? _printerOrientation) switch
    {
        PageOrientation.Landscape => PageOrientation.Landscape,
        PageOrientation.ReverseLandscape => PageOrientation.ReverseLandscape,
        PageOrientation.ReversePortrait => PageOrientation.ReversePortrait,
        _ => PageOrientation.Portrait,
    };

    private int PagesPerSheet => PagesPerSheetBox.SelectedIndex == 1 ? 2 : 1;

    private void ApplyPaperSize(Size paper)
    {
        Paper.Width = paper.Width;
        Paper.Height = paper.Height;
        PaperCanvas.Width = paper.Width;
        PaperCanvas.Height = paper.Height;
    }

    private void UpdatePrintEnabled() =>
        PrintBtn.IsEnabled = !_printing && PrinterBox.SelectedItem is not null && _pages.Count > 0;

    private void Printer_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdatePrintEnabled();
        _ = UpdatePaperSizeAsync();
    }

    private void RebuildPages()
    {
        _pages = RangeMode.SelectedIndex switch
        {
            1 => new List<int> { _currentDocPage },
            2 => ParseRange(RangeBox.Text, _doc.PageCount),
            _ => Enumerable.Range(0, _doc.PageCount).ToList(),
        };

        bool empty = _pages.Count == 0;
        EmptyRangeHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Paper.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        UpdatePrintEnabled();

        _previewIndex = 0;
        _ = ShowPageAsync();
    }

    /// <summary>Parses "1-5, 8, 11-13" into 0-based page indices (clamped, deduplicated, ordered).</summary>
    internal static List<int> ParseRange(string text, int pageCount)
    {
        var result = new SortedSet<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.TrimEntries);
            if (bounds.Length == 1 && int.TryParse(bounds[0], out int single))
            {
                if (single >= 1 && single <= pageCount) result.Add(single - 1);
            }
            else if (bounds.Length == 2 && int.TryParse(bounds[0], out int from) && int.TryParse(bounds[1], out int to))
            {
                from = Math.Max(1, from);
                to = Math.Min(pageCount, to);
                for (int p = from; p <= to; p++) result.Add(p - 1);
            }
        }
        return result.ToList();
    }

    internal async Task ShowPageAsync()
    {
        // Every render has to prove on completion that it is still the one the window last
        // asked for: the render lock is not FIFO, so an overtaken page can finish *after*
        // the page that replaced it and paint itself over the newer one.
        int generation = ++_showGeneration;
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var orientation = Orientation;
        var paper = PrintJob.OrientPaper(_media, orientation);
        bool landscape = PrintJob.IsLandscape(orientation);

        if (_pages.Count == 0)
        {
            PageLabel.Text = string.Format(Strings.Get("PageLabelFormat"), 0, 0);
            ApplyPaperSize(paper);
            return;
        }

        int pagesPerSheet = PagesPerSheet;
        int sheet = Math.Clamp(_previewIndex, 0, _pages.Count - 1) / pagesPerSheet;
        _previewIndex = sheet * pagesPerSheet;
        int firstPage = _pages[_previewIndex];
        int? secondPage = pagesPerSheet == 2 && _previewIndex + 1 < _pages.Count ? _pages[_previewIndex + 1] : null;
        PageLabel.Text = string.Format(Strings.Get("PageLabelFormat"), sheet + 1,
            PdfPrintPaginator.CountSheets(_pages.Count, pagesPerSheet));

        // Capture the settings for both slots before either render starts.
        bool grayscale = BwCheck.IsChecked == true;
        var render = RenderOverride ?? _doc.RenderPageAsync;

        try
        {
            var first = await RenderSlotAsync(firstPage, 0);
            if (generation != _showGeneration) return;
            (BitmapSource Bitmap, Rect Bounds)? second = secondPage is int nextPage
                ? await RenderSlotAsync(nextPage, 1)
                : null;
            if (generation != _showGeneration) return;

            ApplyPaperSize(paper);
            SetPageImage(PageImage, first.Bitmap, first.Bounds);
            if (second is { } next)
                SetPageImage(SecondPageImage, next.Bitmap, next.Bounds);
            else
            {
                SecondPageImage.Source = null;
                SecondPageImage.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        // A failed render must not fault the discarded task, and must not pass for a
        // successful one: leave the previous image up rather than blanking the sheet.
        catch (Exception ex) { App.LogError(ex); }

        async Task<(BitmapSource Bitmap, Rect Bounds)> RenderSlotAsync(int pdfIndex, int slot)
        {
            var (ptW, ptH) = _doc.GetDisplaySize(pdfIndex);
            var rect = PdfPrintPaginator.PlacePage(ptW, ptH, paper, pagesPerSheet, slot, landscape);
            var bitmap = await render(pdfIndex, 1300, ct);
            if (!grayscale) return (bitmap, rect);
            var gray = new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, null, 0);
            gray.Freeze();
            return (gray, rect);
        }
    }

    private static void SetPageImage(Image image, BitmapSource bitmap, Rect rect)
    {
        Canvas.SetLeft(image, rect.X);
        Canvas.SetTop(image, rect.Y);
        image.Width = rect.Width;
        image.Height = rect.Height;
        image.Source = bitmap;
        image.Visibility = Visibility.Visible;
    }

    /// <summary>The one way the preview moves: buttons and keys both come through here.</summary>
    internal Task StepPreviewAsync(int delta)
    {
        _previewIndex += delta * PagesPerSheet;
        return ShowPageAsync();     // clamps the index itself
    }

    private void Orientation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingOrientation || OrientationBox.SelectedIndex < 0) return;
        _orientationOverride = OrientationBox.SelectedIndex == 1 ? PageOrientation.Landscape : PageOrientation.Portrait;
        if (IsLoaded) _ = ShowPageAsync();
    }

    private void PagesPerSheet_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) _ = ShowPageAsync();
    }

    private void Bw_Toggled(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) _ = ShowPageAsync();
    }

    private void Prev_Click(object sender, RoutedEventArgs e) { _ = StepPreviewAsync(-1); }
    private void Next_Click(object sender, RoutedEventArgs e) { _ = StepPreviewAsync(+1); }

    private void RangeMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RangeBox.Visibility = RangeMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        RebuildPages();
    }

    private void RangeBox_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && RangeMode.SelectedIndex == 2) RebuildPages();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox && e.Key is Key.Left or Key.Right) return;
        if (e.OriginalSource is ComboBox or ComboBoxItem && e.Key is Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Enter) return;

        switch (e.Key)
        {
            case Key.Escape when !_printing: Close(); break;
            case Key.Left:
            case Key.PageUp: _ = StepPreviewAsync(-1); break;
            case Key.Right:
            case Key.PageDown: _ = StepPreviewAsync(+1); break;
            case Key.Enter:
            case Key.P when Keyboard.Modifiers.HasFlag(ModifierKeys.Control): _ = PrintAsync(); break;
            default: return;
        }
        e.Handled = true;
    }

    private async void Print_Click(object sender, RoutedEventArgs e) => await PrintAsync();

    /// <summary>Sends the job with the settings as they stand; tools/HangProbe drives this directly.</summary>
    internal async Task PrintAsync()
    {
        if (_printing || _pages.Count == 0 || PrinterBox.SelectedItem is not string queueName) return;

        // Snapshot the settings: the job runs on its own thread from here on.
        var pages = _pages.ToList();
        int copies = int.TryParse(CopiesBox.Text, out int c) ? Math.Clamp(c, 1, 99) : 1;
        bool grayscale = BwCheck.IsChecked == true;
        bool draft = DraftCheck.IsChecked == true;
        var orientation = _orientationOverride;
        int pagesPerSheet = PagesPerSheet;
        var jobName = System.IO.Path.GetFileName(_doc.FilePath);

        SetPrintingState(true);
        try
        {
            // Rendering every page at 300 DPI used to happen here, on the UI thread.
            // No cancellation token: once Print is clicked the job is committed, and it
            // outlives this window on its own foreground thread (see PrintJob.RunOnStaThread).
            await (PrintOverride?.Invoke()
                   ?? PrintJob.RunAsync(_doc, pages, queueName, copies, grayscale, draft, jobName,
                       orientation: orientation, pagesPerSheet: pagesPerSheet));
            if (IsLoaded) Close();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            Strings.ShowError(this, string.Format(Strings.Get("PrintingFailedMessage"), ex.Message));
        }
        finally
        {
            SetPrintingState(false);
        }
    }

    /// <summary>
    /// Once Print is clicked the job is committed: the settings, Print and Cancel go dark
    /// until the spooler has the whole document (Cancel used to stay live and close the
    /// window while the job kept printing). The preview itself stays responsive, and the
    /// title-bar close still works - it does not stop the job either.
    /// </summary>
    private void SetPrintingState(bool printing)
    {
        _printing = printing;
        CancelBtn.IsEnabled = !printing;
        PrinterBox.IsEnabled = !printing;
        RangeMode.IsEnabled = !printing;
        OrientationBox.IsEnabled = !printing;
        PagesPerSheetBox.IsEnabled = !printing;
        RangeBox.IsEnabled = !printing;
        CopiesBox.IsEnabled = !printing;
        BwCheck.IsEnabled = !printing;
        DraftCheck.IsEnabled = !printing;
        // App-wide wait cursor, owned by this window only while it is open: once it has
        // closed (OnClosed) the job's completion must not clear a cursor a later preview set.
        if (IsLoaded) Mouse.OverrideCursor = printing ? Cursors.Wait : null;
        UpdatePrintEnabled();
    }

    /// <summary>
    /// Closing mid-print leaves the job running on its own thread (see SetPrintingState), so
    /// hand the cursor back now instead of keeping the whole app on a wait cursor until the
    /// spooler has the last page.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        _paperGeneration++;
        _showGeneration++;
        _cts.Cancel();
        _cts.Dispose();
        if (_printing) Mouse.OverrideCursor = null;
        base.OnClosed(e);
    }
}
