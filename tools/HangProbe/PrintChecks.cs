using System.IO;
using System.Printing;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfLiteViewer;
using static HangProbe.InputChecks;
using static HangProbe.PdfFixtures;

namespace HangProbe;

/// <summary>
/// Drives the print preview through its keys, buttons, guards and failure paths without ever
/// sending a page to a printer.
///
/// This machine's default printer is a physical one, and a preview that is shown selects it on
/// its own, so every preview here has <c>PrintOverride</c> installed before it is shown. A check
/// that prints for real swaps the queue for a made-up name (the job fails at the lookup) or for
/// "Microsoft Print to PDF" with <c>PrintJob.Submit</c> replaced by a recorder, restoring the
/// guard in a <c>finally</c>. Nothing presses a key in a preview that has a real queue
/// selected unless an override is in place.
/// </summary>
internal static class PrintChecks
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static async Task<List<Check>> RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"hangprobe-print-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var checks = new List<Check>();
        var cursor = Mouse.OverrideCursor;
        try
        {
            var path = Path.Combine(folder, "plain4.pdf");
            WriteDocument(path, 4);
            var doc = new PdfDoc(path);
            async Task Step(string name, Func<string, Task<Check>> body) => checks.Add(await CheckKit.RunAsync(name, () => body(name)));

            checks.Add(CheckKit.Run("print: the default printer is picked when the list has it", PickPrinterTable));
            await Step("print: keys step, Enter and Ctrl+P print, Escape closes, and a job in flight keeps the window", name => KeysAsync(doc, name));
            await Step("print: Print and Cancel buttons", name => ButtonsAsync(doc, name));
            await Step("print: a second job, an empty range and no printer are refused", name => GuardsAsync(doc, name));
            await Step("print: the job uses selected settings and the current printer's orientation", name => SnapshotAsync(doc, name));
            await Step("print: the chosen layout reaches the spooler", name => LayoutJobAsync(folder, name));
            await Step("print: a finished job closes a loaded window and leaves one never shown alone", name => SuccessAsync(doc, name));
            await Step("print: a failing job is reported and the controls come back", name => FailureAsync(doc, name));
            await Step("print: closing during a job hands the cursor back and leaves a later cursor alone", name => CursorAsync(doc, name));
            await Step("print: a render that is cancelled is ignored and one that fails keeps the page", name => RenderFailuresAsync(doc, name));
            await Step("print: paper size follows the last printer chosen", name => PaperSizeAsync(doc, name));
            checks.Add(CheckKit.Run("print: two-up landscape is side by side even on square paper", SquareLandscape));
            await Step("print: orientation and pages per sheet work together with a custom range", name => LayoutPreviewAsync(doc, name));
            await Step("print: an overtaken two-page render cannot overwrite the next sheet", name => LayoutPreviewRaceAsync(doc, name));
            await Step("print: settings changed before the window loaded do nothing yet", name => BeforeLoadAsync(doc, name));
            await Step("print: printer discovery that returns after the window closed is dropped", name => DiscoveryAsync(doc, name));
        }
        catch (Exception ex)
        {
            checks.Add(new Check("print checks ran", false, ex.ToString()));
        }
        finally
        {
            InputChecks.SetCtrl(false);
            Mouse.OverrideCursor = cursor;
            try { Directory.Delete(folder, recursive: true); } catch { /* temp files */ }
        }
        return checks;
    }

    // ---------- harness ----------

    private static readonly BitmapSource Blank = Frozen();

    private static BitmapSource Frozen()
    {
        var bmp = new WriteableBitmap(4, 4, 96, 96, PixelFormats.Pbgra32, null);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>A preview with both test seams installed before anything can use them.</summary>
    private sealed class Harness
    {
        public required PrintPreviewWindow Window { get; init; }
        public int Renders;
        public int Jobs;
        public bool Closed;
        public TaskCompletionSource? Held;
    }

    private static Harness Build(PdfDoc doc, int page = 0)
    {
        var window = new PrintPreviewWindow(doc, page) { ShowInTaskbar = false };
        var harness = new Harness { Window = window };
        window.PrintOverride = () => { harness.Jobs++; return harness.Held?.Task ?? Task.CompletedTask; };
        window.RenderOverride = (_, _, _) => { harness.Renders++; return Task.FromResult(Blank); };
        window.Closed += (_, _) => harness.Closed = true;
        return harness;
    }

    private static string FakeQueue() => "no-such-printer-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// A shown, loaded preview that has finished discovering printers and then been moved off
    /// the real default onto a made-up queue, with every earlier update delivered or dropped.
    /// </summary>
    private static async Task<Harness> ShownAsync(PdfDoc doc, int page = 0)
    {
        var harness = Build(doc, page);
        var window = harness.Window;
        try
        {
            window.Show();
            if (!await Poll.UntilAsync(() => window.IsLoaded, Patience)) throw new InvalidOperationException("the preview never loaded");
            // Printer discovery selects the default printer once it returns. A machine with no
            // printers never does, so a missing selection is waited out, not failed.
            await Poll.UntilAsync(() => window.PrinterBox.SelectedItem is not null, TimeSpan.FromSeconds(10));

            window.PrinterBox.Items.Clear();
            var fake = FakeQueue();
            window.PrinterBox.Items.Add(fake);
            int baseline = harness.Renders;
            window.PrinterBox.SelectedItem = fake;
            if (!await Poll.UntilAsync(() => harness.Renders > baseline, Patience))
                throw new InvalidOperationException("the paper size of the made-up queue never arrived");
            await Pump(window);
            return harness;
        }
        catch
        {
            CloseQuietly(window);
            throw;
        }
    }

    private static bool Press(Harness h, Key key) => RaiseKey(h.Window, key, Keyboard.KeyDownEvent);

    /// <summary>
    /// A key that bubbles up to the window from <paramref name="origin"/>, with the window itself
    /// as the only element on the route: a text box would otherwise take the arrow for its own
    /// caret before the window ever saw it, and the window's decision is what is being checked.
    /// </summary>
    private static bool PressFrom(Harness h, UIElement origin, Key key)
    {
        var presentation = PresentationSource.FromVisual(h.Window) ?? throw new InvalidOperationException("the preview has no presentation source");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, presentation, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
            Source = origin,
        };
        h.Window.RaiseEvent(args);
        return args.Handled;
    }

    // ---------- the printer picker ----------

    private static Check PickPrinterTable()
    {
        const string name = "print: the default printer is picked when the list has it";
        var cases = new (string Label, string[] Names, string? Default, string? Expected)[]
        {
            ("default first", new[] { "A", "B", "C" }, "A", "A"),
            ("default in the middle", new[] { "A", "B", "C" }, "B", "B"),
            ("default last", new[] { "A", "B", "C" }, "C", "C"),
            ("default not installed", new[] { "A", "B" }, "Gone", "A"),
            ("no default at all", new[] { "A", "B" }, null, "A"),
            ("default but no printers", Array.Empty<string>(), "A", null),
            ("no default and no printers", Array.Empty<string>(), null, null),
            ("names are compared exactly", new[] { "a", "B" }, "A", "a"),
        };
        var wrong = new List<string>();
        foreach (var (label, names, def, expected) in cases)
        {
            var got = PrintPreviewWindow.PickPrinter(names, def);
            if (got != expected) wrong.Add($"{label}: '{got ?? "null"}', expected '{expected ?? "null"}'");
        }
        return CheckKit.Tally(name, cases.Length, wrong);
    }

    // ---------- keys ----------

    private static async Task<Check> KeysAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();

        // Keys that do not print or close: P alone, other keys, arrows typed into a box, arrows elsewhere.
        var h = await ShownAsync(doc);
        try
        {
            if (Press(h, Key.P) || h.Jobs != 0) wrong.Add($"P without Control was handled or printed (jobs {h.Jobs})");
            // Keys with no meaning in the preview, including the ones its jump table skips over.
            foreach (var key in new[] { Key.A, Key.End, Key.Home, Key.Up, Key.Down, Key.Space, Key.Tab })
                if (Press(h, key)) wrong.Add($"{key} was handled");
            if (PressFrom(h, h.Window.CopiesBox, Key.D1)) wrong.Add("a digit typed into the copies box was handled");
            string label = h.Window.PageLabel.Text;
            bool left = PressFrom(h, h.Window.CopiesBox, Key.Left), right = PressFrom(h, h.Window.CopiesBox, Key.Right);
            if (left || right || h.Window.PageLabel.Text != label)
                wrong.Add($"arrows typed into the copies box were taken (left={left}, right={right}) or moved the page ('{label}' -> '{h.Window.PageLabel.Text}')");
            if (!PressFrom(h, h.Window.PageLabel, Key.Right) || h.Window.PageLabel.Text != "2 / 4") wrong.Add("an arrow that did not come from a text box did not step the page");
            Press(h, Key.Left);
            foreach (var (key, expected) in new[] { (Key.Right, "2 / 4"), (Key.PageDown, "3 / 4"), (Key.Left, "2 / 4"), (Key.PageUp, "1 / 4") })
            {
                bool handled = Press(h, key);
                if (!handled || h.Window.PageLabel.Text != expected) wrong.Add($"{key}: handled={handled}, label '{h.Window.PageLabel.Text}', expected '{expected}'");
            }
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        // Enter starts a job that is held open: the window stays, Escape does not close it, and
        // the job finishing closes it.
        h = await ShownAsync(doc);
        try
        {
            h.Held = new TaskCompletionSource();
            if (!Press(h, Key.Enter)) wrong.Add("Enter was not handled");
            if (h.Jobs != 1) wrong.Add($"Enter started {h.Jobs} job(s)");
            if (h.Window.CancelBtn.IsEnabled || h.Window.PrinterBox.IsEnabled ||
                h.Window.OrientationBox.IsEnabled || h.Window.PagesPerSheetBox.IsEnabled)
                wrong.Add("the settings stayed live while the job ran");
            if (Press(h, Key.Escape) || h.Closed) wrong.Add("Escape closed the window or was handled while a job was running");
            if (!Press(h, Key.Right) || h.Window.PageLabel.Text != "2 / 4") wrong.Add("the preview stopped responding while the job ran");
            h.Held.SetResult();
            if (!await Poll.UntilAsync(() => h.Closed, Patience)) wrong.Add("the window stayed open after its job finished");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        // Ctrl+P is the same as Enter.
        h = await ShownAsync(doc);
        try
        {
            SetCtrl(true);
            try
            {
                if (!Press(h, Key.P)) wrong.Add("Ctrl+P was not handled");
            }
            finally
            {
                SetCtrl(false);
            }
            if (h.Jobs != 1) wrong.Add($"Ctrl+P started {h.Jobs} job(s)");
            if (!await Poll.UntilAsync(() => h.Closed, Patience)) wrong.Add("the window stayed open after the Ctrl+P job");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        // Escape closes an idle preview.
        h = await ShownAsync(doc);
        try
        {
            if (!Press(h, Key.Escape) || !h.Closed) wrong.Add("Escape did not close an idle preview");
            if (h.Jobs != 0) wrong.Add("closing started a job");
        }
        finally
        {
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 4, wrong);
    }

    private static async Task<Check> ButtonsAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        var h = await ShownAsync(doc);
        try
        {
            Click(ButtonNamed(h.Window, Strings.Get("PrintBtn")));
            if (h.Jobs != 1) wrong.Add($"the Print button started {h.Jobs} job(s)");
            if (!await Poll.UntilAsync(() => h.Closed, Patience)) wrong.Add("the window stayed open after the Print button's job");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        h = await ShownAsync(doc);
        try
        {
            Click(ButtonNamed(h.Window, Strings.Get("CancelBtn")));
            if (!h.Closed) wrong.Add("the Cancel button did not close the window");
            if (h.Jobs != 0) wrong.Add("Cancel started a job");
        }
        finally
        {
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 2, wrong);
    }

    // ---------- guards ----------

    private static async Task<Check> GuardsAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();

        var h = await ShownAsync(doc);
        try
        {
            h.Held = new TaskCompletionSource();
            var first = h.Window.PrintAsync();
            await h.Window.PrintAsync();
            if (h.Jobs != 1) wrong.Add($"a second Print while one was running started {h.Jobs} job(s) in all");
            h.Held.SetResult();
            await first;
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        h = await ShownAsync(doc);
        try
        {
            h.Window.RangeMode.SelectedIndex = 2;
            h.Window.RangeBox.Text = "nope";
            await Pump(h.Window);
            if (h.Window.EmptyRangeHint.Visibility != Visibility.Visible) wrong.Add("an unreadable range did not show the empty-range hint");
            await h.Window.PrintAsync();
            if (h.Jobs != 0) wrong.Add($"an empty range started {h.Jobs} job(s)");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        h = await ShownAsync(doc);
        try
        {
            h.Window.PrinterBox.SelectedItem = null;
            await Pump(h.Window);
            await h.Window.PrintAsync();
            if (h.Jobs != 0) wrong.Add($"no printer selected started {h.Jobs} job(s)");
            if (h.Window.PrintBtn.IsEnabled) wrong.Add("Print stayed enabled with no printer selected");
        }
        finally
        {
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 3, wrong);
    }

    // ---------- what reaches the job ----------

    /// <summary>
    /// The window snapshots copies, colour and quality when Print is pressed. An unanswered
    /// orientation lookup must not pass the previous printer's settings to the spooler.
    /// A recorder stands in for the final submission to "Microsoft Print to PDF".
    /// </summary>
    private static async Task<Check> SnapshotAsync(PdfDoc doc, string name)
    {
        if (!PdfQueueExists()) return Skipped(name, $"no '{PdfQueue}' queue on this machine");
        if (!GuardInPlace()) return new Check(name, false, "the print guard is not in place, so no job was started");

        var (_, queueOrientation) = await Task.Run(() => PrintJob.ReadPaper(PdfQueue));
        var previousOrientation = PrintJob.IsLandscape(queueOrientation) ? PageOrientation.Portrait : PageOrientation.Landscape;
        var previewOrientation = typeof(PrintPreviewWindow).GetField("_printerOrientation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cases = new (string Copies, bool Gray, bool Draft, int Expected)[]
        {
            ("1", false, false, 1), ("7", true, false, 7), ("abc", false, true, 1), ("", false, false, 1),
            ("0", true, true, 1), ("-3", false, false, 1), ("99", false, false, 99), ("100", false, false, 99),
            ("5000", false, false, 99), ("99999999999", false, false, 1), (" 4 ", false, false, 4),
        };
        var wrong = new List<string>();
        var guard = PrintJob.Submit;
        var seen = new List<(int? Copies, OutputColor? Color, OutputQuality? Quality, PageOrientation? Orientation,
            int Pages, string Queue, string? Job)>();
        try
        {
            PrintJob.Submit = (queue, paginator, ticket) =>
                seen.Add((ticket.CopyCount, ticket.OutputColor, ticket.OutputQuality, ticket.PageOrientation,
                    paginator.PageCount, queue.FullName, queue.CurrentJobSettings.Description));
            foreach (var (copies, gray, draft, expected) in cases)
            {
                var window = new PrintPreviewWindow(doc, 0) { ShowInTaskbar = false };
                try
                {
                    window.PrinterBox.Items.Add(PdfQueue);
                    window.PrinterBox.SelectedItem = PdfQueue;
                    // Leave the previous printer's orientation in the preview while the
                    // newly selected queue still has no paper lookup result.
                    previewOrientation.SetValue(window, previousOrientation);
                    window.CopiesBox.Text = copies;
                    window.BwCheck.IsChecked = gray;
                    window.DraftCheck.IsChecked = draft;
                    int before = seen.Count;
                    await window.PrintAsync().WaitAsync(TimeSpan.FromSeconds(60));
                    string label = $"copies '{copies}', gray={gray}, draft={draft}";
                    if (seen.Count != before + 1) { wrong.Add($"{label}: the spooler call ran {seen.Count - before} times"); continue; }
                    var job = seen[^1];
                    if (job.Copies != expected) wrong.Add($"{label}: {job.Copies} copies reached the job, expected {expected}");
                    if ((job.Color == OutputColor.Grayscale) != gray) wrong.Add($"{label}: colour {job.Color?.ToString() ?? "unset"}");
                    if ((job.Quality == OutputQuality.Draft) != draft) wrong.Add($"{label}: quality {job.Quality?.ToString() ?? "unset"}");
                    if (job.Orientation != queueOrientation) wrong.Add($"{label}: orientation {job.Orientation}, expected {queueOrientation} from the selected queue");
                    if (job.Pages != 4 || job.Queue != PdfQueue || job.Job != "plain4.pdf") wrong.Add($"{label}: {job.Pages} page(s) to '{job.Queue}' named '{job.Job}'");
                }
                finally
                {
                    CloseQuietly(window);
                }
            }
        }
        finally
        {
            PrintJob.Submit = guard;
        }
        if (!GuardInPlace()) wrong.Add("THE PRINT GUARD WAS NOT RESTORED");
        return CheckKit.Tally(name, cases.Length, wrong, "recorded only: nothing was sent to a queue");
    }

    private static async Task<Check> LayoutJobAsync(string folder, string name)
    {
        if (!PdfQueueExists()) return Skipped(name, $"no '{PdfQueue}' queue on this machine");
        if (!GuardInPlace()) return new Check(name, false, "the print guard is not in place, so no job was started");

        var path = Path.Combine(folder, "mixed-layout.pdf");
        WriteMixedSizePdf(path, (612, 792), (600, 600), (792, 612), (400, 1000));
        var doc = new PdfDoc(path);
        double[] selectedAspectRatios = [612.0 / 792, 792.0 / 612, 0.4];
        var wrong = new List<string>();
        var guard = PrintJob.Submit;
        try
        {
            foreach (bool landscape in new[] { false, true })
                foreach (bool twoUp in new[] { false, true })
                {
                    var h = await ShownAsync(doc);
                    var w = h.Window;
                    try
                    {
                        int submits = 0;
                        int expectedSheets = twoUp ? 2 : 3;
                        w.PrinterBox.Items.Add(PdfQueue);
                        w.PrinterBox.SelectedItem = PdfQueue;
                        w.OrientationBox.SelectedIndex = landscape ? 0 : 1;
                        w.OrientationBox.SelectedIndex = landscape ? 1 : 0;
                        w.PagesPerSheetBox.SelectedIndex = twoUp ? 1 : 0;
                        w.RangeMode.SelectedIndex = 2;
                        w.RangeBox.Text = "1, 3-4";
                        w.PrintOverride = null;
                        string label = $"{(landscape ? "landscape" : "portrait")}, {(twoUp ? 2 : 1)} per sheet";

                        PrintJob.Submit = (queue, paginator, ticket) =>
                        {
                            submits++;
                            var orientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
                            if (queue.FullName != PdfQueue || ticket.PageOrientation != orientation || ticket.PagesPerSheet != 1)
                                wrong.Add($"{label}: queue '{queue.FullName}', orientation {ticket.PageOrientation}, driver pages per sheet {ticket.PagesPerSheet}");
                            if (paginator.PageCount != expectedSheets)
                                wrong.Add($"{label}: {paginator.PageCount} sheets, expected {expectedSheets}");
                            var missing = System.Windows.Documents.DocumentPage.Missing;
                            if (paginator.GetPage(-1) != missing || paginator.GetPage(paginator.PageCount) != missing)
                                wrong.Add($"{label}: the paginator returned a sheet outside the selected range");
                            for (int i = 0; i < paginator.PageCount; i++)
                            {
                                using var sheet = paginator.GetPage(i);
                                var drawing = (DrawingVisual)sheet.Visual;
                                var pages = drawing.Drawing.Children.OfType<ImageDrawing>().Select(image => image.Rect).ToArray();
                                int expectedPages = twoUp && i == 0 ? 2 : 1;
                                if (pages.Length != expectedPages || !LayoutFits(sheet.Size, pages, landscape, twoUp))
                                    wrong.Add($"{label}: sheet {i + 1} ({sheet.Size}) has {pages.Length} page(s) at {string.Join(", ", pages)}");
                                int first = i * (twoUp ? 2 : 1);
                                var expectedRatios = selectedAspectRatios.Skip(first).Take(expectedPages);
                                if (pages.Length != expectedPages || pages.Zip(expectedRatios).Any(pair =>
                                        Math.Abs(pair.First.Width / pair.First.Height - pair.Second) > 0.01))
                                    wrong.Add($"{label}: sheet {i + 1} has the wrong PDF pages");
                            }
                        };

                        await w.PrintAsync().WaitAsync(TimeSpan.FromSeconds(60));
                        if (submits != 1) wrong.Add($"{label}: recorded {submits} submissions");
                    }
                    finally
                    {
                        CloseQuietly(w);
                    }
                }
        }
        finally
        {
            PrintJob.Submit = guard;
        }
        if (!GuardInPlace()) wrong.Add("THE PRINT GUARD WAS NOT RESTORED");
        return CheckKit.Tally(name, 4, wrong, "recorded only: nothing was sent to a queue");
    }

    // ---------- outcomes ----------

    private static async Task<Check> SuccessAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();

        var loaded = await ShownAsync(doc);
        try
        {
            await loaded.Window.PrintAsync();
            if (!loaded.Closed) wrong.Add("a finished job left a loaded preview open");
        }
        finally
        {
            CloseQuietly(loaded.Window);
        }

        var unshown = Build(doc);
        try
        {
            unshown.Window.PrinterBox.Items.Add(FakeQueue());
            unshown.Window.PrinterBox.SelectedIndex = 0;
            await unshown.Window.PrintAsync();
            if (unshown.Jobs != 1) wrong.Add($"the unshown preview ran {unshown.Jobs} job(s)");
            if (unshown.Closed) wrong.Add("a finished job closed a preview that was never shown");
            if (!unshown.Window.CancelBtn.IsEnabled) wrong.Add("the controls did not come back");
        }
        finally
        {
            CloseQuietly(unshown.Window);
        }
        return CheckKit.Tally(name, 3, wrong);
    }

    private static async Task<Check> FailureAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        var intro = Strings.Get("PrintingFailedMessage").Split('{')[0].Trim();
        var caption = Strings.Get("AppTitle");

        void ControlsBack(Harness h, string label)
        {
            var w = h.Window;
            if (!(w.CancelBtn.IsEnabled && w.PrinterBox.IsEnabled && w.RangeMode.IsEnabled &&
                  w.CopiesBox.IsEnabled && w.BwCheck.IsEnabled && w.DraftCheck.IsEnabled &&
                  w.OrientationBox.IsEnabled && w.PagesPerSheetBox.IsEnabled && w.PrintBtn.IsEnabled))
                wrong.Add($"{label}: the controls did not come back");
            if (Mouse.OverrideCursor is not null) wrong.Add($"{label}: the wait cursor stayed");
            if (h.Closed) wrong.Add($"{label}: the window closed over its own error");
        }

        // The job itself fails.
        var h = await ShownAsync(doc);
        try
        {
            var marker = ProbeLog.NewMarker("probe-print-fails");
            h.Window.PrintOverride = () => { h.Jobs++; return Task.FromException(new InvalidOperationException(marker)); };
            using var dialog = Program.Dialogs.Expect(caption, DialogAction.PressOk, textContains: marker);
            await h.Window.PrintAsync();
            if (!dialog.Satisfied) wrong.Add("a failing job showed no error");
            else if (!dialog.Text.StartsWith(intro) || !dialog.Text.Contains(marker)) wrong.Add($"the error reads '{dialog.Text}'");
            if (!ProbeLog.Contains(marker)) wrong.Add("the failure was not logged");
            ControlsBack(h, "a failing job");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        // No override: the real job path, which cannot find a made-up queue.
        h = await ShownAsync(doc);
        try
        {
            var queue = (string)h.Window.PrinterBox.SelectedItem!;
            if (!queue.StartsWith("no-such-printer-")) throw new InvalidOperationException("the selected queue is not the made-up one; refusing to print");
            h.Window.PrintOverride = null;
            using var dialog = Program.Dialogs.Expect(caption, DialogAction.PressOk, textContains: queue);
            await h.Window.PrintAsync();
            if (!dialog.Satisfied) wrong.Add("a made-up queue showed no error");
            else if (!dialog.Text.StartsWith(intro) || !dialog.Text.Contains("unavailable")) wrong.Add($"the error reads '{dialog.Text}'");
            ControlsBack(h, "a made-up queue");
        }
        finally
        {
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 2, wrong);
    }

    private static async Task<Check> CursorAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        var h = await ShownAsync(doc);
        try
        {
            Mouse.OverrideCursor = null;
            h.Held = new TaskCompletionSource();
            var printing = h.Window.PrintAsync();
            if (!ReferenceEquals(Mouse.OverrideCursor, Cursors.Wait)) wrong.Add("a running job did not show the wait cursor");

            h.Window.Close();
            if (Mouse.OverrideCursor is not null) wrong.Add("closing the window mid-job kept the wait cursor");
            // The window is unloaded a moment after Close returns; a job takes far longer than that.
            await Pump(h.Window);
            if (h.Window.IsLoaded) wrong.Add("the window was still loaded after it closed");

            // A preview opened later owns the cursor now; the first job finishing must not clear it.
            Mouse.OverrideCursor = Cursors.Cross;
            h.Held.SetResult();
            await printing;
            if (!ReferenceEquals(Mouse.OverrideCursor, Cursors.Cross)) wrong.Add("a job finishing after its window closed changed the cursor");
            if (h.Jobs != 1) wrong.Add($"{h.Jobs} job(s) ran");
        }
        finally
        {
            Mouse.OverrideCursor = null;
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 4, wrong);
    }

    // ---------- the page on the sheet ----------

    private static async Task<Check> RenderFailuresAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        var window = new PrintPreviewWindow(doc, 0) { ShowInTaskbar = false };
        try
        {
            var first = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Pbgra32, null);
            first.Freeze();
            window.RenderOverride = (_, _, _) => Task.FromResult<BitmapSource>(first);
            await window.ShowPageAsync();
            if (!ReferenceEquals(window.PageImage.Source, first)) wrong.Add("the page was not shown");

            window.RenderOverride = (_, _, _) => throw new OperationCanceledException();
            await window.ShowPageAsync();
            if (!ReferenceEquals(window.PageImage.Source, first)) wrong.Add("a cancelled render replaced the page");

            var marker = ProbeLog.NewMarker("probe-render-fails");
            window.RenderOverride = (_, _, _) => Task.FromException<BitmapSource>(new InvalidOperationException(marker));
            await window.ShowPageAsync();
            if (!ReferenceEquals(window.PageImage.Source, first)) wrong.Add("a failed render blanked or replaced the page");
            if (!ProbeLog.Contains(marker)) wrong.Add("the failed render was not logged");
        }
        finally
        {
            CloseQuietly(window);
        }
        return CheckKit.Tally(name, 3, wrong);
    }

    private static async Task<Check> PaperSizeAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        var h = await ShownAsync(doc);
        try
        {
            // Clearing the selection has no printer to ask about.
            int renders = h.Renders;
            h.Window.PrinterBox.SelectedItem = null;
            await Task.Delay(500);
            await Pump(h.Window);
            if (h.Renders != renders) wrong.Add("clearing the printer re-rendered the sheet");

            // Two choices before the first answer arrives: only the second is applied.
            var a = FakeQueue();
            var b = FakeQueue();
            h.Window.PrinterBox.Items.Add(a);
            h.Window.PrinterBox.Items.Add(b);
            renders = h.Renders;
            h.Window.PrinterBox.SelectedItem = a;
            h.Window.PrinterBox.SelectedItem = b;
            if (!await Poll.UntilAsync(() => h.Renders > renders, Patience)) wrong.Add("the second printer's paper size never arrived");
            await Task.Delay(1500);
            await Pump(h.Window);
            if (h.Renders != renders + 1) wrong.Add($"{h.Renders - renders} paper-size updates were applied for two quick choices, expected 1");
            var paper = PrintJob.FallbackPaper;
            if (h.Window.Paper.Width != paper.Width || h.Window.Paper.Height != paper.Height) wrong.Add($"the sheet is {h.Window.Paper.Width}x{h.Window.Paper.Height}, expected the fallback {paper.Width}x{paper.Height}");
        }
        finally
        {
            CloseQuietly(h.Window);
        }
        return CheckKit.Tally(name, 3, wrong);
    }

    private static Check SquareLandscape()
    {
        const string name = "print: two-up landscape is side by side even on square paper";
        var paper = new Size(100, 100);
        var first = PdfPrintPaginator.PlacePage(72, 72, paper, 2, 0, true);
        var second = PdfPrintPaginator.PlacePage(72, 72, paper, 2, 1, true);
        bool sideBySide = first == new Rect(0, 25, 50, 50) && second == new Rect(50, 25, 50, 50);
        return new Check(name, sideBySide, $"two PDF pages at {first} and {second}");
    }

    private static async Task<Check> LayoutPreviewAsync(PdfDoc doc, string name)
    {
        var h = await ShownAsync(doc);
        var w = h.Window;
        var wrong = new List<string>();
        try
        {
            var pendingPrinter = FakeQueue();
            w.PrinterBox.Items.Add(pendingPrinter);
            w.PrinterBox.SelectedItem = pendingPrinter;
            if (w.OrientationBox.SelectedIndex != -1 || !w.OrientationBox.IsEnabled)
                wrong.Add("orientation was filled or disabled while the selected printer's paper was still loading");
            w.OrientationBox.SelectedIndex = 0;
            int renders = h.Renders;
            if (!await Poll.UntilAsync(() => h.Renders > renders, Patience) || w.OrientationBox.SelectedIndex != 0)
                wrong.Add("Portrait selected during printer lookup was lost");

            var bitmaps = Enumerable.Range(0, doc.PageCount).Select(_ => Frozen()).ToArray();
            w.RenderOverride = (page, _, _) => Task.FromResult(bitmaps[page]);
            w.RangeMode.SelectedIndex = 2;
            w.RangeBox.Text = "4, 1, 3";

            foreach (bool landscape in new[] { false, true })
                foreach (bool twoUp in new[] { false, true })
                {
                    await w.StepPreviewAsync(-3);
                    w.OrientationBox.SelectedIndex = landscape ? 1 : 0;
                    w.PagesPerSheetBox.SelectedIndex = twoUp ? 1 : 0;
                    await Pump(w);
                    string label = $"{(landscape ? "landscape" : "portrait")}, {(twoUp ? 2 : 1)} per sheet";
                    int lastSheet = twoUp ? 2 : 3;
                    var paper = new Size(w.Paper.Width, w.Paper.Height);
                    var pages = twoUp ? new[] { ImageRect(w.PageImage), ImageRect(w.SecondPageImage) } : new[] { ImageRect(w.PageImage) };
                    if (!LayoutFits(paper, pages, landscape, twoUp))
                        wrong.Add($"{label}: preview paper {paper} and page positions {string.Join(", ", pages)}");
                    if (w.PageLabel.Text != $"1 / {lastSheet}" || w.PageImage.Source != bitmaps[0] ||
                        w.SecondPageImage.Source != (twoUp ? bitmaps[2] : null))
                        wrong.Add($"{label}: the first sheet did not show selected pages in order, label '{w.PageLabel.Text}'");

                    for (int i = 1; i < lastSheet; i++)
                        if (!Press(h, Key.PageDown)) wrong.Add($"{label}: Page Down was ignored");
                    if (w.PageLabel.Text != $"{lastSheet} / {lastSheet}" || w.PageImage.Source != bitmaps[3] || w.SecondPageImage.Source is not null ||
                        !LayoutFits(paper, new[] { ImageRect(w.PageImage) }, landscape, twoUp))
                        wrong.Add($"{label}: the last sheet did not show the remaining page alone, label '{w.PageLabel.Text}'");
                }
        }
        finally
        {
            CloseQuietly(w);
        }
        return CheckKit.Tally(name, 5, wrong);
    }

    private static Rect ImageRect(Image image) => new(Canvas.GetLeft(image), Canvas.GetTop(image), image.Width, image.Height);

    private static async Task<Check> LayoutPreviewRaceAsync(PdfDoc doc, string name)
    {
        var h = await ShownAsync(doc);
        var w = h.Window;
        var oldSecondPage = new TaskCompletionSource<BitmapSource>();
        try
        {
            w.RangeMode.SelectedIndex = 2;
            w.RangeBox.Text = "1-3";
            w.PagesPerSheetBox.SelectedIndex = 1;
            var original = w.PageImage.Source;
            var firstPage = Frozen();
            var thirdPage = Frozen();
            w.RenderOverride = (page, _, _) => page switch
            {
                0 => Task.FromResult(firstPage),
                1 => oldSecondPage.Task,
                _ => Task.FromResult(thirdPage),
            };

            var overtaken = w.ShowPageAsync();
            bool atomic = w.PageImage.Source == original && !overtaken.IsCompleted;
            await w.StepPreviewAsync(1);
            oldSecondPage.SetResult(Frozen());
            await overtaken;
            bool latest = w.PageLabel.Text == "2 / 2" && w.PageImage.Source == thirdPage &&
                          w.SecondPageImage.Source is null && w.SecondPageImage.Visibility == Visibility.Collapsed;
            return new Check(name, atomic && latest,
                $"held second image kept the previous sheet={atomic}, final sheet retained after the stale render finished={latest}");
        }
        finally
        {
            oldSecondPage.TrySetCanceled();
            CloseQuietly(w);
        }
    }

    private static bool LayoutFits(Size sheet, IReadOnlyList<Rect> pages, bool landscape, bool twoUp)
    {
        if (landscape ? sheet.Width <= sheet.Height : sheet.Height <= sheet.Width) return false;

        double slotWidth = twoUp && landscape ? sheet.Width / 2 : sheet.Width;
        double slotHeight = twoUp && !landscape ? sheet.Height / 2 : sheet.Height;
        const double tolerance = 0.01;
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            double x = landscape ? i * slotWidth : 0;
            double y = landscape ? 0 : i * slotHeight;
            if (!(page.Width > 0 && page.Height > 0 &&
                page.Width <= slotWidth + tolerance && page.Height <= slotHeight + tolerance &&
                Math.Abs(page.Left + page.Width / 2 - (x + slotWidth / 2)) <= tolerance &&
                Math.Abs(page.Top + page.Height / 2 - (y + slotHeight / 2)) <= tolerance))
                return false;
        }
        return true;
    }

    // ---------- before the window loads ----------

    private static async Task<Check> BeforeLoadAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();

        // Never shown: IsLoaded is false, so each of these handlers returns before it acts.
        var h = Build(doc);
        try
        {
            var w = h.Window;
            await Pump(w);
            await Task.Delay(300);
            int renders = h.Renders;
            string label = w.PageLabel.Text;
            bool printWas = w.PrintBtn.IsEnabled;

            w.BwCheck.IsChecked = true;
            w.RangeMode.SelectedIndex = 2;
            w.RangeBox.Text = "1-2";
            w.PrinterBox.Items.Add("probe queue");
            w.PrinterBox.SelectedItem = "probe queue";
            await Pump(w);
            await Task.Delay(300);

            if (h.Renders != renders) wrong.Add("a setting changed before the load re-rendered the sheet");
            if (w.PageLabel.Text != label) wrong.Add($"the page label changed from '{label}' to '{w.PageLabel.Text}'");
            if (w.RangeBox.Visibility == Visibility.Visible) wrong.Add("the range box appeared before the window loaded");
            if (w.PrintBtn.IsEnabled != printWas) wrong.Add("Print changed state before the window loaded");
        }
        finally
        {
            CloseQuietly(h.Window);
        }

        // Loaded, but not on the custom range: typing in the range box changes nothing.
        var shown = await ShownAsync(doc);
        try
        {
            int renders = shown.Renders;
            string label = shown.Window.PageLabel.Text;
            shown.Window.RangeMode.SelectedIndex = 0;
            shown.Window.RangeBox.Text = "3";
            await Pump(shown.Window);
            await Task.Delay(300);
            if (shown.Window.PageLabel.Text != label) wrong.Add($"the page label changed from '{label}' to '{shown.Window.PageLabel.Text}' for a range that is not in use");
            if (shown.Renders != renders) wrong.Add("a range that is not in use re-rendered the sheet");
            if (shown.Window.RangeBox.Visibility == Visibility.Visible) wrong.Add("the range box is showing for the All pages mode");

            // ...and the black-and-white box re-renders once the window is loaded.
            shown.Window.BwCheck.IsChecked = true;
            if (!await Poll.UntilAsync(() => shown.Renders > renders, Patience)) wrong.Add("Black and white did not re-render a loaded preview");
        }
        finally
        {
            CloseQuietly(shown.Window);
        }
        return CheckKit.Tally(name, 2, wrong);
    }

    // ---------- printer discovery ----------

    /// <summary>
    /// Discovery runs on a worker and returns to the window later. If the window is gone by then
    /// the printers are dropped; if it is shown but has not finished loading, they are used.
    /// </summary>
    private static async Task<Check> DiscoveryAsync(PdfDoc doc, string name)
    {
        var wrong = new List<string>();
        string note = "";

        // Shown and closed before the worker returns: nothing may be added to a closed window.
        var gone = Build(doc);
        try
        {
            gone.Window.Show();
            gone.Window.Close();
            await Task.Delay(2500);
            await Pump(gone.Window);
            if (gone.Window.PrinterBox.Items.Count != 0) wrong.Add($"{gone.Window.PrinterBox.Items.Count} printer(s) were added to a closed window");
        }
        finally
        {
            CloseQuietly(gone.Window);
        }

        // The worker's answer is already waiting when the window is shown: the answer is used. The
        // UI thread sleeps until the worker is done, so the answer is queued ahead of everything
        // Show() sets in motion. Show() itself lays the window out and loads it before it returns,
        // so there is no moment at which the answer could meet a window that is visible but not
        // loaded; that is measured here rather than assumed.
        long mark = ThreadPool.CompletedWorkItemCount;
        var early = Build(doc);
        int printers;
        try
        {
            WaitForPoolWork(mark);
            early.Window.Show();
            bool loadedAtShow = early.Window.IsLoaded;
            await Poll.UntilAsync(() => early.Window.PrinterBox.Items.Count > 0 || early.Window.IsLoaded && early.Window.PageImage.Source is not null, TimeSpan.FromSeconds(10));
            printers = early.Window.PrinterBox.Items.Count;
            if (printers > 0 && early.Window.PrinterBox.SelectedItem is null) wrong.Add("printers were found but none was selected");
            if (early.Jobs != 0) wrong.Add("a job ran");
            note = $"Show() returned with IsLoaded={loadedAtShow}" + (printers == 0 ? "; this machine lists no printers" : $"; {printers} printer(s) listed");
        }
        finally
        {
            CloseQuietly(early.Window);
        }
        if (printers == 0 && wrong.Count == 0) return Skipped(name, note);
        return CheckKit.Tally(name, 2, wrong, note.Length == 0 ? null : note);
    }

    /// <summary>Blocks the UI thread, without pumping it, until the thread pool has finished the work a new preview starts since <paramref name="mark"/>.</summary>
    private static void WaitForPoolWork(long mark)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Two items: the queue enumeration, and the first page the constructor renders.
        while (ThreadPool.CompletedWorkItemCount - mark < 2 || ThreadPool.PendingWorkItemCount > 0)
        {
            if (clock.Elapsed > Patience) throw new TimeoutException("printer discovery never finished");
            Thread.Sleep(10);
        }
        Thread.Sleep(50);
    }
}
