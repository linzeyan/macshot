# macshot for Windows

A port of [macshot](https://github.com/sw33tLie/macshot) — a native macOS screenshot and
annotation tool — to Windows. C#, .NET 10, WinUI 3 (Windows App SDK). No Electron, no web
views, no WPF.

**This branch carries only the Windows product.** The Swift app lives on `main`. It is
still the specification (see below), but nothing here builds from it.

---

## How to work on this

These come first because they are what decides whether a session goes well. The rest of
this file is reference.

### The macOS app is the specification

Same layout, same defaults, same wording, same behaviour. Where the two disagree, the Mac
is right and this is the bug. Only the language changes.

The Swift source is not in this branch. Put it on disk when you need it:

```bash
git worktree add ../macshot-mac main     # read-only reference; remove when done
```

Roughly 60 files here cite it by name and line (`ToolOptionsRowView.swift:1139`). Those
citations are still correct — they just need the worktree, or `git show
main:macshot/UI/Toolbar/ToolOptionsRowView.swift`.

**The Swift source says what to draw, not what it looks like.** `NSSlider` at width 100
and WinUI's `Slider` at width 100 are not the same width on screen — different padding,
different thumb, different minimum height. Transcribing macOS's numbers faithfully once
cost the toolbar ~114pt of overspend, which showed up as the vertical strip covering the
stamp row. When a layout has to match, **ask for the macOS measurement in rendered
points**, not for the file it came from.

### Ask the VM, do not guess

The WinUI half cannot be compiled on macOS at all, and the Core suite passing says nothing
about how the app looks. Both questions are answerable without a human in the loop:

```bash
windows/tools/vm-build.sh                 # does it compile? ~15s, warnings as errors
windows/tools/vm-build.sh --test          # …and do the tests pass on Windows
windows/tools/vm-build.sh --offline       # …does the variant compile on its own
windows/tools/vm-shot.sh --keys '^+x'     # what does it look like? → a PNG to read
windows/tools/vm-shot.sh --scroll 900,700,-10   # …the half of a page below the fold
```

Use them. Before this existed, every layout, weight and alignment bug cost a full round
trip through a person with a screenshot tool, and that is most of why the toolbar took as
many commits as it did.

**An unverified WinUI change is unfinished, not done.** And never bet on a framework
behaviour instead of checking it — "the weight will inherit through the
`ContentPresenter`" was such a bet, it was wrong, and it took three round trips to find
out. `.github/workflows/windows-build.yml` is the fallback when the VM is down.

### Change the class of thing, not the instance

When the instruction is "make all of X do Y", or the report is "this one is still wrong":

1. **Enumerate every site first** — `rg` for the pattern, print the list.
2. Show the list.
3. Then edit.

Patching only what was pointed at is how "make every label bold" took four commits: three
buttons fixed, then a `SplitButton` that could not come from the same factory, then the
code-built checkboxes no XAML style reaches. Each round was a full trip through a
screenshot. The scan costs one command.

### Bias

Slow is fast. Read the callers before editing. Prefer the smallest change that fixes the
cause rather than the symptom. Surface conflicts instead of averaging them. If something
was skipped, say so — "done" is wrong if anything was silently left out.

---

## Build and test

| Target | Where it can be built |
| --- | --- |
| `Macshot.Windows.Core` and its tests | Anywhere — plain `net10.0` |
| `Macshot.Windows.Recording` and its tests | Windows only — WinRT, but no WinUI |
| `Macshot.Windows` (WinUI 3) | Windows only |
| `native/macshot-avif` (Rust) | Anywhere — `cargo test` runs on this Mac |

```bash
# On this Mac — Core only.
dotnet test windows/tests/Macshot.Windows.Core.Tests/Macshot.Windows.Core.Tests.csproj

# …and the AVIF encoder, which is plain Rust and needs no Windows either.
cargo test --release --manifest-path windows/native/macshot-avif/Cargo.toml
```

```powershell
# On Windows — everything. This is what CI runs.
dotnet build windows/Macshot.Windows.sln -c Release --warnaserror
dotnet test  windows/Macshot.Windows.sln -c Release --no-build
.\windows\build.ps1 -Run     # publishes to windows/dist and starts it
```

### The Windows VM

A UTM guest reachable over ssh as `macshot-vm`. `vm-build.sh` compiles there and prints
the errors here; `vm-shot.sh` photographs its desktop, optionally pressing something
first, and writes a PNG that can be read directly. One-time setup is in the header of
`vm-build.sh`; `vm-shot.sh` needs nothing beyond it.

Two things about the guest are load-bearing and cost a round trip each to learn:

- **Its ssh shell must be git's bash.** Git's transport sends `git-receive-pack 'C:/path'`
  and assumes the remote strips those quotes; cmd.exe does not, so every push fails.
- **A capture must run in the interactive session.** An ssh session has its own window
  station with no desktop on it, so a screenshot taken from there is blank and
  `CopyFromScreen` throws on the way. `vm-shot.sh` goes through a scheduled task
  registered with `/IT`, which is what puts it on the screen that exists.

And when running anything with `/switches` over ssh, prefix `MSYS_NO_PATHCONV=1` — git's
bash rewrites `/create` into `C:/Program Files/Git/create` otherwise.

**`--offline` deletes the normal build's `Macshot.Windows.exe`.** Both variants write into
the same `bin` directory, and MSBuild removes the previous assembly name's outputs when the
name changes. `vm-shot.sh --start` then silently starts nothing. Run a plain `vm-build.sh`
before photographing anything.

### Reading CI failures without log access

The workflow log endpoint returns 403 for this repository, but the check-run annotations
carry the compiler messages:

```bash
gh api "repos/{owner}/{repo}/commits/$(git rev-parse HEAD)/check-runs" \
  --jq '.check_runs[] | select(.conclusion=="failure") | .id'
gh api "repos/{owner}/{repo}/check-runs/<id>/annotations" \
  --jq '.[] | "\(.path):\(.start_line) \(.message)"'
```

---

## Layout

```
windows/
├── Macshot.Windows.sln
├── build.ps1                       # Build / test / publish / run, on Windows
├── tools/
│   ├── vm-build.sh                 # Compile on the Windows VM, from here
│   ├── vm-shot.sh                  # Photograph the VM's desktop, from here
│   ├── sync-upstream-strings.sh    # Refresh the Mac app's translations from main
│   └── extract_meshes.py
│
├── native/
│   └── macshot-avif/               # Rust cdylib: the AVIF encoder, built during publish
│
├── src/Macshot.Windows.Core/       # net10.0, no Windows references, unit-tested
│   ├── Annotations/                # Model, tools, toolbar layout, stamps, shortcuts
│   ├── Capture/                    # Regions, monitors, snapping, recording plans, HUD placement
│   ├── Imaging/                    # Rasterizing, effects, beautify, scroll stitching
│   ├── Input/                      # HotkeyBinding
│   ├── Localization/               # AppLanguages, StringTable, ChineseText
│   ├── Output/                     # Settings, filename templates, formats, themes
│   ├── Recognition/                # OCR and QR result shaping
│   └── Upload/                     # Request and response shapes for every provider
│
├── src/Macshot.Windows.Recording/  # WinRT media APIs, no WinUI — so the export is testable
│   ├── VideoEffectsCompositor.cs   # Applies the effects band and writes the mp4
│   ├── AudioMixdown.cs             # Re-mixes a recording's two sources at chosen volumes
│   └── GifExporter.cs              # Writes part of a recording out as an animated GIF
│
├── src/Macshot.Windows/            # WinUI 3, Windows only
│   ├── App.xaml(.cs)               # Entry point → CaptureController
│   ├── CaptureController.cs        # Tray icon, hotkeys, capture orchestration
│   ├── *Window.xaml(.cs)           # One per surface: overlay, editor, preferences, history…
│   ├── AnnotationCanvasView        # The drawing surface
│   ├── AnnotationToolbarView.cs    # The toolbar and its per-tool options row
│   ├── Toolbar/                    # Pickers, swatches, segments, palette
│   ├── Rendering/                  # Sprites, glyphs, composition
│   ├── Services/                   # Capture, settings, history, OCR, fonts, localization…
│   ├── Upload/                     # imgbb, Google Drive, S3
│   └── Strings/
│       ├── *.strings               # This port's own strings
│       └── upstream/*.strings      # The Mac app's, vendored — do not edit, run the sync script
│
├── tests/Macshot.Windows.Core.Tests/
└── tests/Macshot.Windows.Recording.Tests/   # Exports real video and audio, measures it back
```

**Logic goes in Core.** Anything decidable without a window — geometry, formatting,
parsing, state machines, layout arithmetic — belongs there, because that is the half that
can be tested from this machine. `Macshot.Windows` should be the part that draws. Core must
not reference `Microsoft.UI.*`, `Windows.*`, or P/Invoke; that rule is the only thing
keeping the logic testable off Windows.

**And what is neither** — code that needs the OS media APIs but no window — goes in
`Macshot.Windows.Recording`. It exists because `Macshot.Windows` is a WinExe that pulls in
the Windows App SDK, forces a `RuntimeIdentifier` and builds a Rust crate on the way past,
so a test project referencing it would need all three to run one composition. Anything
there is reachable from an ordinary `dotnet test` on Windows. Do **not** name a namespace
under it `Media`: inside `namespace Macshot.Windows` the name `Windows` binds to
`Macshot.Windows`, so it would shadow `Windows.Media`, which is what the whole layer is
written against.

---

## Architecture

`CaptureController` is the orchestrator: it owns the tray icon, registers the global
hotkeys, drives a capture, and holds the windows that result. There is no main window —
macshot lives in the notification area.

A capture goes: hotkey → `GraphicsCaptureService` grabs every monitor → one
`CaptureOverlayView` per monitor → selection → annotation on `AnnotationCanvasView` →
output. `EditorWindow` is the same canvas without the selection chrome, inside a
`ScrollViewer`.

Annotations are a Core model (`Annotation`) that the WinUI half rasterizes. A tool's
creation logic is its own handler; the toolbar dispatches by tool rather than switching
inline.

Settings live in `%LOCALAPPDATA%\macshot\settings.json` (`SettingsStore`), history in
`%LOCALAPPDATA%\macshot\history\`, the diagnostic log in
`%LOCALAPPDATA%\macshot\macshot.log`.

### Build variants

One tree, two compilations. `-p:Variant=Offline` defines `OFFLINE`, renames the assembly to
`Macshot.Windows.Offline`, and drops `UploadToastWindow.xaml` from the build. Every network
feature must sit behind `#if !OFFLINE`, including any field only that code reads — an
unused field is a warning, warnings are errors, so the offline build fails loudly rather
than shipping dead upload code.

Collapse the UI a removed feature owned; do not disable it. A greyed-out button reads as
temporarily unavailable rather than as absent.

CI asserts the offline binary contains no `translation.googleapis.com`, because a control
collapsed at run time would leave the endpoint in the assembly and nothing else would
notice.

### Localization

Keys are the English strings themselves. `LocalizedTree.Localize()` walks a page's object
graph after `InitializeComponent` and replaces each string with its translation, so the
XAML *is* the key list — no `x:Uid`, no resource identifiers, and the worst case for a
missing key is English rather than a control that renders empty.

The Mac app's 40 languages are vendored under `Strings/upstream/` and refreshed with
`windows/tools/sync-upstream-strings.sh`. Do not edit them — edit the Mac app's. This
port's own strings, for what Windows names its own parts, go in `Strings/*.strings` and
resolve underneath the upstream ones.

Anything built **after** the page-wide pass has run must call `L(...)` itself. The tools
page in preferences is the example.

---

## Traps that only a Windows build finds

Valid-looking C# and XAML that compiles nowhere but Windows, because the markup compiler
and the type-info generator run only there. Each of these cost a CI round trip.

| Error | The rule | The fix |
| --- | --- | --- |
| `CS0234` The type or namespace 'X' does not exist in 'Macshot.Windows' | Inside `namespace Macshot.Windows.*`, a leading `Windows.` binds to **`Macshot.Windows`**, not to the Windows SDK. | `global::Windows.Foundation.Size`, or put the `using` *above* the namespace declaration. |
| `WMC0011` Unknown member 'Resources' on element 'Window' | A WinUI `Window` is **not** a `FrameworkElement`. No `Resources`, no `Style`, no `DataContext`. WPF's is, which is why the markup looks right. | Put `<Grid.Resources>` on the root content element. |
| `CS0108` … hides inherited member 'Window.X' | A member must not share a name with one the base class has — even a `private static` helper. `Bounds` is the one that catches people. | Rename it. `new` would silence a collision worth keeping. |
| `CS8852` Init-only property … | No `init` or `required` on a public property of a type XAML instantiates: `XamlTypeInfo.g.cs` writes an assignment outside an initializer. | Take it as a constructor parameter and leave the property get-only. |
| `CS8629` Nullable value type may be null | The analyser will not carry a fact about a local into an access on a *field*. | Match the field: `if (_x is { } value)`. |
| Redundant `using` | `ImplicitUsings` plus `TreatWarningsAsErrors` makes an already-implicit `using` fatal. | Delete it. |

### WinUI behaviours that are not obvious

- **A named `Style` replaces the implicit style outright**, it does not add to it. Every
  `Style x:Key="…" TargetType="TextBlock"` is a hole in any app-wide `TextBlock` styling
  unless it says `BasedOn="{StaticResource MacshotTextStyle}"`.
- **A local value beats any style**, implicit or keyed. Setting a property in code or as a
  XAML attribute wins.
- **There is no theme resource for a font weight.** `ContentControlThemeFontFamily` exists;
  no weight equivalent does. A control's weight has to be set on the control.
- **A tooltip given a bare string is parented to the popup root**, not to the control that
  owns it, so nothing set on the owner reaches it. Use `AppFonts.Tip(...)`.
- **`CheckBox` defaults to `VerticalContentAlignment="Top"`, `Padding="8,5,0,0"`,
  `MinHeight=32`** — a settings-page shape that puts the label above the box on a short row.
- **`NumberBox` is a text field first**: it cannot go below the text-control minimum
  height, and its compact spin buttons appear on focus, reflowing the row around it.
- **A timer keeps its whole interface alive, and stopping it does not help.** This was the
  leak, and it read as "WinUI never collects anything shown once per capture" for a long
  time before it read as a timer. Two shapes, both fatal:
  - **`DispatcherQueue.CreateTimer()` belongs to the thread, not to the caller.** Its
    `Tick` handler is a path from a queue that lives forever to whatever the lambda closed
    over. `PressHold` handed it `CaptureOverlayView.RenderAnnotations`, so **every overlay
    ever raised stayed alive**, toolbar and canvas and all. `Tick -= …` on teardown is the
    fix, which means keeping the handler in a field rather than writing a lambda inline.
  - **A `DispatcherTimer` that repeats is rooted while it runs**, and `Close()` does not
    stop it. `ThumbnailWindow`'s dismissal timer went on firing `Close` on a closed window
    for the rest of the session, holding one panel per capture: 8MB each.

  Both were found by measuring, not reading — `WeakReference` on each overlay, printed
  after a forced collection, said `1/5` once the first was fixed and `5/5` before. Search
  for `CreateTimer` and `DispatcherTimer` before believing any other explanation.
- **Everything expensive a surface holds should still be dropped by hand**, because a
  surface *is* held for as long as its capture is being worked on and the buffers are the
  bulk of it: the frozen screens (`CaptureOverlayView.ReleasePixels`), the boundary index
  behind edge snapping (two bytes a pixel, 6.5MB), the four copies of the chosen region
  inside `RasterAnnotationPreview` (`AnnotationCanvasView.Release`), the shown bitmap
  (`FramePreview.Release`), and the capture each panel window keeps (`ThumbnailWindow`,
  `PinWindow`, `EditorWindow`). That took the managed heap from +10MB a capture to +1MB.
- **`CaptureOverlayHost` reuses one window per display** rather than opening one per
  capture. Worth keeping — a window is the expensive half and there is no reason to build
  it twice — but it was not what fixed the growth, and the note that said it was flat from
  the second capture on was measuring a run where `{ESC}` never reached the overlay and
  only one capture had happened.
- **An idle tray app never collects, so a capture's rubbish looks exactly like a leak.**
  The same six captures were +26MB each with no collection and +8MB each with one, all the
  difference having been garbage the whole time — macshot allocates nothing between
  captures, so the collector has no reason to run and does not. `CollectWhenIdle` asks for
  a compacting gen-2 collection once a capture is delivered, cancelled or recorded. That is
  the one shape of `GC.Collect` that is not a mistake: a known point where tens of
  megabytes of large-object buffers have just died and the process is about to do nothing.
  **Measure with a forced collection and without it** — the two answers differ by 3×, and
  only the second is what the user sees in Task Manager.
- **`SoftwareBitmapSource` and the `SoftwareBitmap` handed to it are both native memory**
  the collector cannot see the size of, so nothing ever runs on their account. Dispose the
  bitmap once `SetBitmapAsync` returns, and the source when the window closes —
  `FramePreview` does both.
- **A running macshot blocks the build.** It has no window; the only sign is the tray icon.
  The project kills any running instance before building, or `Stop-Process -Name
  Macshot.Windows -Force`.

---

## Conventions

- **Language.** Discussion and analysis in 台灣正體中文. Code, comments, identifiers and
  commit messages in English.
- **Comments say why, not what.** Record the trade-off, the platform quirk, or the macOS
  number behind a constant. A comment restating the line above it is noise.
- **Search tools.** `fd` for filenames, `rg -n` for content (`--hidden` when needed), `sg`
  for structure. Never `find` or `grep`.
- **Warnings are errors** in every project. Do not suppress one to get a build through.
- **Tests are MSTest**, named `Method_ExplainsWhyItMatters`, and the doc comment says *why
  the behaviour matters* — a test that cannot fail when the intent changes is wrong.
- **Nullable is enabled** everywhere.
- **Fonts.** `AppFonts` names Segoe UI Variable Text with 微軟正黑體 UI behind it, resolved
  per glyph. The Chinese weight is decided **per string** (`AppFonts.Heavier` /
  `AppFonts.Weigh`, backed by `Core.Localization.ChineseText`), never per interface —
  bolding the whole window because the language is Chinese puts every English label in the
  Chinese weight.
- **Icons come from `AppFonts.Symbols`, never from a name.** Segoe Fluent Icons ships with
  Windows 11 and is *absent* from Windows 10, where the same codepoints live in Segoe MDL2
  Assets — so naming the first left every icon this app builds in code blank there, while
  the ones XAML builds kept drawing because `FontIcon` defaults to WinUI's
  `SymbolThemeFontFamily`, which is the same pair. GDI takes one family and has no fallback
  list, so the notification menu asks `AppFonts.SymbolFace` instead. **A new glyph has to
  exist in both faces**: check it against `C:\Windows\Fonts\segmdl2.ttf`, which is missing
  a handful the newer face added — E7AA was one, and was the history item's icon.
- **Toolbar and popovers are always dark**, whatever the system appearance. Never use
  system-adaptive brushes for text there without checking contrast.

---

## Releasing

`.github/workflows/build-release.yml` triggers on `v*.*.*` and `v*.*.*-beta.*`, or on
`workflow_dispatch` with a `tag` input. It builds a 2×2 matrix — `x64`/`arm64` ×
`normal`/`offline` — self-contained, and attaches four zips to a GitHub Release, plus four
MSIX installers when there is a certificate to sign them with.

1. Add a `CHANGELOG.md` entry under `## [<version>]`. CI extracts that section as the
   release notes; a version with no entry gets the tag and an empty body.
2. `git tag v1.0.0 && git push origin v1.0.0`.

The tag is the version. It reaches the About page and the update check through
`-p:Version`; without it a build calls itself `0.0.0` and would be offered an update
forever. A `-beta.` in the tag marks the release as a pre-release automatically.

**Asset names are load-bearing.** `ReleaseCheck.IsWindowsAsset` requires `win` in the name
and matches `offline` to the variant, so an offline user is only ever offered an offline
build. Changing the naming scheme without changing that method breaks the update check for
everyone already running the app. `EveryNameTheReleaseWorkflowAttachesIsOfferedToExactlyOneVariant`
pins the eight names the workflow produces; a rename there has to be made here too.

**So is the zip's shape.** An update does not download the zip: `UpdateDelta` reads its
directory by byte range and fetches only the entries whose CRC-32 differs from the
installed file, copying the rest from the installation — 3MB of 77MB from 0.8.15 to
0.8.16, measured against GitHub. That works because the zip's layout is the installed
folder's and nearly every file in it is byte-identical from one release to the next.
Anything that makes every file differ — a single-file publish, trimming — quietly turns
every update back into the full 77MB; anything that breaks it outright, such as a
compression method `ZipArchive` cannot read, falls back to exactly that.

### The MSIX, and signing it

Each matrix leg publishes once. `windows/tools/pack-msix.ps1` packs that same directory,
with the manifest and logos from `windows/packaging/msix/`, after the zip has been made
and uploaded — packing writes an `AppxManifest.xml` and an `Assets/` into the directory it
is given, so the order matters.

A second publish with `-p:WindowsPackageType=MSIX` looks like the right way to do this and
is not: it fails with *no AppxManifest is specified*, because a single-project MSIX build
wants the manifest as an item in the project, and this one keeps a single template outside
it for all four legs. The package made from the ordinary publish installs and launches.

Signing reads two repository secrets:

| Secret | What it holds |
| --- | --- |
| `WINDOWS_SIGNING_CERT_BASE64` | The code-signing certificate, a `.pfx` in base64. |
| `WINDOWS_SIGNING_CERT_PASSWORD` | Its password. |

**Neither is set today, and there is no certificate.** With them absent the MSIX is still
packed — a packaging step that only ran once a certificate existed would be one nobody had
seen work — but it is **not attached to the release**. Windows refuses to install an
unsigned MSIX, so attaching one would put a file on the release page that cannot be used.
It goes to a workflow artifact named `unsigned-msix-*`, which the release job's
`pattern: macshot-*` deliberately does not collect, and the run carries a `::warning::` and
a line in the job summary saying the release has no installer. Releases stay exactly as
they are today: four zips.

The certificate's **subject must be the package's `Publisher` verbatim** or the MSIX will
not install, so `pack-msix.ps1` reads the subject out of the `.pfx` and writes it into the
manifest before packing. Nothing needs updating when the certificate is bought — only the
two secrets.

To install one locally, `.\build.ps1 -Msix -CertificatePath test.pfx`; `pack-msix.ps1`'s
help has the `New-SelfSignedCertificate` line that makes a usable test certificate.

**A packaged macshot is not identical to an unpackaged one.** MSIX gives it a package
identity, which is what Windows AI Foundry requires — so `BackgroundRemover` starts working
on a Copilot+ PC, its check having always asked about the capability rather than the
packaging. It also puts the process in an MSIX container, and two things macshot does by
writing to `HKCU` are what a packaged app is supposed to declare in its manifest instead:
**Launch at login** (`StartupRegistration`, the `Run` key → `windows.startupTask`) and the
**`macshot:` URL scheme** (`UrlSchemeHost` → `windows.protocol`). Expect both to be dead in
the MSIX build.

**The packaged build could not take a screenshot, and the reason was not the container.**
Installed from `C:\Program Files\WindowsApps` it started, logged *Screen capture fell back
to the older backend: access denied*, and raised no overlay. That read like a sandbox
refusing what an unpackaged process is simply allowed. It was not. `GraphicsCaptureService`
opened its items through `GraphicsCaptureItem.TryCreateFromDisplayId` /
`TryCreateFromWindowId`, and those require `RequestAccessAsync(Programmatic)`, which a
*packaged* app may only call with the `graphicsCaptureProgrammatic` restricted capability
declared. `AppxManifest.xml` declares `runFullTrust` and nothing else. The unpackaged build
was unaffected because the capability check only applies to packaged ones.

Those statics also need build 20348 while the app declares a floor of 19041, so the same
call had been failing on every consumer Windows 10 from 20H2 to 22H2 — telling the user the
good backend broke when it had never been reachable.

Both are gone: the service now opens items through `IGraphicsCaptureItemInterop`, which has
been there since build 18362, needs no capability and shows no picker. **The manifest
therefore needs no new capability**, and the packaged build captures. Measured on the VM,
signed with a test certificate and installed from `C:\Program Files\WindowsApps`: hotkey →
*desktop captured 2038x1588 via WindowsGraphicsCapture* → overlay → a 600×500 region
delivered and written to `Pictures\Macshot`.

Two things that had been open are answered by the same run. Settings and history land where
they do unpackaged — `%LOCALAPPDATA%\macshot\` — not under `LocalCache`, because a
`runFullTrust` desktop app is not filesystem-virtualized. And libwebp loads from inside the
package, so the optional codecs work there too.

A tag push runs the workflow **as it exists at the tagged commit**, so tagging here cannot
start the macOS pipeline on `main`, and vice versa.

---

## Known gaps

- The effects band carries all six of macOS's kinds — zoom, censor, cut, speed, freeze
  and text — through `VideoEffects`, the compositor and the band's own picker, and an
  export carries the audio, re-timed where a speed or freeze moved it. Each kind is now
  exported and read back by `Macshot.Windows.Recording.Tests`, which is what found that
  every export of a recording *with sound* had been throwing unless a speed segment was on
  the band. The mic + system merge and the GIF export are measured there too. What is still
  unmeasured is `ScreenRecorder` itself, which wants a display.
- **Windows Graphics Capture delivers a frame when the content changes and at no other
  time.** A recording of a desktop nobody is touching gets *nothing* — the recording panel
  is held out of the capture with `WDA_EXCLUDEFROMCAPTURE`, so even its ticking clock is
  not a change. Measured on the VM: a 20-second recording was 47 real frames and 462
  repeats. `Mp4Frames` answers a still screen by repeating the last frame, and
  `ScreenRecorder.SeedPixelsAsync` is what gives it one to repeat *before* the first
  arrives — a session being opened delivers unconditionally, which is why a screenshot
  always works and a running recording can starve. Without the seed, fifteen still seconds
  ended in `MF_E_SINK_NO_SAMPLES_PROCESSED` and a deleted file. The recording's log line
  says `first frame seeded` or `not seeded`.
- **A recording that keeps *nothing at all* is a broken session, not a still screen** —
  a still screen still gives up its opening frame. One Windows 10 machine reported fifteen
  seconds of `0 frames, 0 dropped` with screenshots working, which the seed turned from no
  file into one frame repeated. `RetakeCadence` (Core, so it is tested) decides when to
  give up waiting; `ScreenRecorder.Retakes` then takes frames the way a screenshot is
  taken, ten a second, until the compositor delivers one of its own. **A one-shot capture
  opened while the recording's own session is live does work** — measured, 109 frames over
  18 seconds at ~92ms each — which is the whole premise and was worth checking rather than
  assuming. It costs a whole session, so it is started rather than awaited and is fenced
  behind `kept == 0`. The log says how many were `taken by hand`.

  **A retake must touch nothing the recording opened.** It runs on whichever thread the
  encoder asks for a sample on, and a `GraphicsCaptureItem` is not agile on every Windows:
  the first two versions reached for the recording's own item — one for `item.Size` alone —
  and on the machine the fallback exists for, all three attempts died on
  `RPC_E_WRONG_THREAD` before touching a capture API. Three logs read as a platform refusing
  and were a threading bug. A display's retake now takes its size in advance and copies the
  screen with `NativeScreenCaptureService`, which is GDI and thread-free; a **window**'s
  opens a capture item of its own, because a copy off the screen would carry whatever is in
  front of the window. The screen copy is not a compromise: measured against the
  compositor's own frames in the same file, 174 of 200 consecutive frame differences were
  exactly zero.

  GDI does copy a VDI's screen: that machine's log from 2026-09-23 has 1870 frames taken by
  hand over 96 seconds and 2996 over 146, about twenty a second. The window path is still
  unmeasured **anywhere but a Win11 VM**, because it cannot be started without snapping a
  window by hand and the VM's pointer never reaches the overlay.
- **`0 frames, 0 dropped` used to be two faults wearing one face.** `OnFrameArrived`
  returns silently when `TryGetNextFrame()` gives nothing, so a compositor that never
  signalled and one that signalled with nothing to collect logged the same line. The
  summary now reads `N frames from M arrivals (K empty)`, and a recording that kept nothing
  says which of the two it was.
- **On that Windows 10 VDI it was neither: the session was never started.** Once the
  refusal was logged it read `The capture session would not start: COMException 0x8001010E`
  — `RPC_E_WRONG_THREAD`, on every recording. The MP4 path started the session from
  `MediaStreamSource.Starting`, a media pipeline thread, and a `GraphicsCaptureSession` built
  on the UI thread is not agile there; Windows 11 accepts the call from anywhere, which is why
  the VM never showed it. The same class of fault as the retake's `item.Size` above, on a
  different object. `FrameStream.Start` now sends the call back to the session's own thread.
  **Confirmed there on 2026-09-24**: `capture started`, 1300–2605 frames from the compositor
  a recording and none taken by hand — so the pipeline thread reading frames from a
  free-threaded pool works there too. A display recording on Windows 10 no longer opens a
  session at all (next entry); the fix still carries its window recordings.
- **Windows draws a yellow border round whatever a capture session is capturing**, and for
  a display that is the whole screen however small the region being recorded — reported
  from the same VDI the day the fix above landed. Windows 11 lets an app switch it off
  (`IsBorderRequired`, build 20348, after `GraphicsCaptureAccess.RequestAccessAsync(Borderless)`);
  on the VM that answers `Allowed` with no prompt and the border is gone from screenshots and
  recordings alike. `vm-shot.sh` does photograph the border, so its absence there means
  something. **Windows 10 has no way to switch it off**, so there a display or region
  recording opens no session: every frame is a GDI copy (`FrameStream` built without an
  item, `RetakeCadence` with `isOnlySource`), started off the thread that asks. Measured on
  the VM with that path forced on, a 600×400 region at 30fps: 22.8 real frames a second,
  against 15.0 with the copy taken inline; a 12fps GIF of the same, 9.8. A **window**
  recording keeps its session there, border and all — a screen copy would carry whatever is
  in front of the window. What still shows the border on Windows 10 is a screenshot's own
  one-frame session, for as long as it takes to deliver. The first capture logs
  `Capturing without a border: Allowed` or `This Windows cannot capture without drawing a
  border…`; a sessionless recording ends `recorded N frames copied off the screen`.
  **Unmeasured on Windows 10 itself** — the VM is Windows 11, and the path was forced there.
- The MSIX installs, launches and captures — measured on the VM with a test certificate.
  What used to stop it was never the container: the capture path called an API a packaged
  app may only use with the `graphicsCaptureProgrammatic` capability, and the manifest
  declares only `runFullTrust`. That path is gone and the manifest needs nothing added.
  What is left is that no release carries an installer, because there is no certificate to
  sign one with, and that `windows.startupTask` and `windows.protocol` are still
  undeclared, so launch-at-login and the `macshot:` scheme are dead in a package. Nor is
  `graphicsCaptureWithoutBorder`, which the documentation says a package needs before
  Windows will let it drop the capture border: expect a packaged build to be refused and to
  record displays the Windows 10 way. Unmeasured. See Releasing.
- Save formats match macOS: PNG, JPEG, HEIC, WebP and AVIF. One difference, by decision:
  WebP at quality 100 is lossless here and lossy on macOS. WIC writes neither WebP nor
  AVIF — its support for both is a decoder — so each has its own encoder beside the app.
  WebP is libwebp, carried per architecture from `Imazen.WebP.NativeRuntime.win-*` and
  called through `Services/WebpEncoder.cs`. AVIF is `windows/native/macshot-avif`, a Rust
  cdylib over `ravif`, called through `Services/AvifEncoder.cs`; there is no NuGet package
  carrying an AV1 encoder, so this one is built from source and **a Rust toolchain is a
  build dependency of the WinUI project**. All three optional codecs are probed before
  they are offered: HEIC against WIC's registered encoders, WebP against whether libwebp
  loaded, AVIF against whether the cdylib loaded and answers the ABI version this tree
  expects. Where the probe says yes and the encode still fails, it falls back to JPEG and
  renames the file — which is also what a WebP taller than 16383 pixels does.
- `docs/` is a symlink to a private directory outside the repository — the architecture
  notes and the manual verification procedure live there and resolve on Ricky's machine
  only.
