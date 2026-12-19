# PDF Lite Viewer

A **free, lightweight PDF viewer for Windows**. No bloat — it opens PDFs and
displays them well, and that's it.

© 2026 Green Yoga Inc · Freeware, released under the [MIT License](LICENSE).

## Features

- **Three viewing modes**, toggleable from the toolbar or keyboard:
  - **Facing** — two pages side by side, book layout (press `2`)
  - **Single** — one page at a time; press `F11` for distraction-free full screen (press `1`)
  - **Scroll** — continuous vertical scrolling through the whole document (press `3`)
- Fast PDFium rendering with lazy page loading — large documents open instantly
- **Chapter navigation** — a resizable sidebar (`F4`) shows the PDF's embedded
  chapters/bookmarks as a tree; clicking a chapter jumps to its page and the
  current chapter stays highlighted as you navigate. PDFs without an outline
  show a simple empty state.
- Zoom (`Ctrl` `+`/`−`/`0`, `Ctrl`+wheel), fit-to-view, **rotate** (`Ctrl+R` or toolbar), page navigation, go-to-page
- Open via dialog (`Ctrl+O`), drag & drop, or double-click a `.pdf` (file association)
- Print (`Ctrl+P`) through a built-in preview with a printer picker, page ranges,
  portrait or landscape orientation, 1 or 2 pages per sheet, copies, black & white,
  and draft modes. The preview sends the job directly to the printer.
- **About & support** (`F1`) — version and license info, plus a built-in native support
  form (see *Privacy & network use* below)
- That's the whole feature list, by design.

## Privacy & network use

PDF viewing is entirely local: documents never leave your machine and the app
sends no telemetry. **Contact support** opens a native form locally. Only **Send**
posts the contact details and message you enter, together with the app version,
Windows version and language, to Green Yoga Inc at
https://api.greenyogainc.com/app-support. Documents are never sent. Failed
requests preserve the draft for manual retry; confirmed requests show a reference.
The [Green Yoga Inc privacy policy](https://greenyogainc.com/privacy/) applies.
About links open your default browser when selected.

## Keyboard reference

| Key | Action |
|---|---|
| `Ctrl+O` | Open PDF |
| `Ctrl+P` | Print |
| `F1` | About & support |
| `F4` | Show / hide chapter sidebar |
| `1` / `2` / `3` | Single / Facing / Continuous mode |
| `F11` (`Esc` to exit) | Full screen |
| `←` `→` / `PgUp` `PgDn` | Previous / next page |
| `Home` / `End` | First / last page |
| `Ctrl` `+` / `−` / `0` | Zoom in / out / fit |
| `Ctrl+R` | Rotate pages 90° clockwise (view + print; file unchanged) |

## What's new

- **1.0.22** (2026-12-19) - The print preview opens maximized from fullscreen,
  keeping the toolbar and page range selector accessible on smaller displays.
- **1.0.21** (2026-12-08) - Orientation and Pages per sheet now sit between
  Pages and Printer on the same print preview toolbar row.
- **1.0.20** (2026-11-27) - Print in portrait or landscape with one or two PDF
  pages per sheet. The preview shows the selected layout before you print.
- **1.0.19** (2026-11-02) - Pages now re-render at the new scale when a window moves between monitors with different scaling. 1.0.16 added this re-render, but it never ran because the app did not declare per-monitor DPI awareness, so Windows stretched the window instead. This has not yet been tested on physically mixed monitors. Pressing Enter in the page box with anything other than a page number restores the current page. A print preview that fails to open no longer keeps the app running after the main window closes.

- **1.0.18** (2026-10-23) - Contact support now uses a native Windows form with clear privacy details, draft-preserving retries and a delivery reference. Support sends directly through the dedicated app-support API; the embedded support browser and its runtime dependency have been removed.

- **1.0.17** (2026-09-23) — Bug fixes from another full-codebase review: PDFs whose page
  MediaBox collapses to a zero width or height are refused at open time instead of
  breaking the viewport with NaN extents; the print preview window now cooperatively
  cancels an in-flight print when it is closed, so a long-running job no longer
  pins the foreground thread through app shutdown; the chapter outline cancellation
  thread is restored to honor a mid-parse cancel on a large outline; a per-page
  `Marshal.Copy` + managed byte array was removed from the page render path
  (WPF's `BitmapSource.Create(IntPtr, ...)` already eagerly copies via
  `IWICImagingFactory::CreateBitmapFromMemory`, so the intermediate copy was
  extra work WIC then threw away — ~32 MB saved per Letter-size page at 300 DPI);
  cross-thread mutations to `PageItem` from the render continuation are now
  marshalled back to the UI thread before the `INPC` setter fires. HangProbe
  regression gate: per-run `Guid.NewGuid():N` suffix on the zero-page fixture
  (the same parallel-shard race fix already applied to the stress PDF, print
  XPS and PNG capture); `close print preview` stall-measurement row restored.
- **1.0.16** (2026-09-03) — Fixes from a full codebase review: print jobs keep the rotation
  they were started with (rotating the view while a job spooled could rotate the remaining
  sheets); a PDF with no pages is refused with a clear message instead of leaving the viewer
  in a broken state; jumping to the other page of the visible spread no longer flashes; Cancel
  and Escape are disabled while a print job spools; a PDF that moved before Explorer opened it
  is reported instead of silently ignored; pages re-render when the window moves to a monitor
  with a different scale; printer handles are released after use. Release tooling verifies
  the winget hashes, ships well-formed test fixtures, and gains regression checks (52 in
  HangProbe). Full report in `docs/code-review/`.
- **1.0.15** (2026-08-26) — About & support window (`F1`) with version, MIT license
  text and a consent-gated embedded support form; the print preview no longer shows a
  stale page after fast page turns; off-screen page eviction no longer scales with
  document size; scrolling the chapter sidebar no longer moves the document; release
  verification gates (version parity across csproj, MSIX manifest and packed artifacts,
  plus build provenance); refreshed Store screenshots.
- **1.0.14** (2026-08-21) — winget distribution via portable-zip manifests.
- **1.0.13** (2026-08-17) — New app icon (open book on green with the Green Yoga mark),
  and the 1.0.12 fixes for UI-thread hangs when opening large documents, switching to
  continuous mode, printing, and navigating with the chapter sidebar.

## Building

Requires the .NET 10 SDK on Windows.

```powershell
dotnet build -c Release
dotnet run --project src\PdfLiteViewer
```

## Testing

```powershell
dotnet run --project tools\HangProbe -- 3000        # UI responsiveness + layout + regressions
dotnet run --project tools\ChapterSmoke -- tools\fixtures\*.pdf   # the tool expands the glob itself
tools\Measure-Coverage.ps1                          # line and branch coverage across all of the above
```

`HangProbe` is the regression guard against frozen-window bugs. It generates a
many-page stress PDF, drives the real window through the operations that can block
the message pump (opening, mode switches, zoom, rotate, page jumps, the chapter
sidebar, the print preview, a 300 DPI print run) and, from a watchdog thread, times
how long the UI thread takes to service queued input. Any scenario over budget fails
the run. It then asserts the things a fast-but-wrong viewer would get wrong — pages
centred, scrollbar spanning the document, go-to-page landing on the right page, pages
actually rendering — and writes a PNG of each view mode to `%TEMP%\hangprobe-*.png`.

It needs an interactive desktop session, since it really shows windows and takes the
foreground, so don't type during a run. The `--real-print-to-pdf` probe sends jobs to
`Microsoft Print to PDF`. All other probes block print submission at startup.
Native dialogs the viewer opens are answered automatically.

[docs/coverage.md](docs/coverage.md) has the coverage figures, including which paths are
only reached by injecting a state and what has not been verified.

## Distribution

See [packaging/README.md](packaging/README.md) for Microsoft Store (MSIX) and
winget submission, plus plain zip sideloading.

## Tech

WPF (.NET 10) + [PDFtoImage](https://github.com/sungaila/PDFtoImage) (PDFium +
SkiaSharp). Pages render lazily on a background thread at the current zoom and
are dropped when scrolled far off-screen, keeping memory flat on huge documents.
[PdfPig](https://github.com/UglyToad/PdfPig) is used read-only, on demand, to
extract the embedded outline for the chapter sidebar.

## Support verification

`dotnet run --project tools/SupportTransportChecks` checks the native API
protocol, validation, idempotency, errors and matching acknowledgments without network access.
`dotnet run --project tools/HangProbe -- --about-check` checks the real WPF
About and support controls on Windows without sending support messages.
`dotnet run --project tools/StoreShots -- --fill-check` verifies native form
entry without sending; `--submit-check` explicitly sends one marked live request.
