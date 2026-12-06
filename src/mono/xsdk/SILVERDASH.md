# Silverdash360 on Avalonia: what its UI needs (2026-12-06)

Silverdash360 (the workspace's `Silverdash360\src\Silverdash360`) is a Silverlight dashboard for the Xbox 360. This is
what its UI uses, and what each piece maps to under Avalonia 12 on this runtime: staged and run on the console
already, in Avalonia but not tried here yet, or missing.

## The app's size and shape

- **About 33k lines of C#.** The UI is about 10.1k: pages 5.1k, controls 2.8k, hub modules 2.0k. Services are 14.9k,
  the debug server 3.8k, the native layer 1.1k.
- **17 XAML files, 560 lines in all.** Every page is a thin shell; the views are built in code.
- **The heaviest screens:** the hub (`HubPage`, 885 lines: sections, every hub animation, the wallpaper crossfade);
  the system settings (719); the file browser (591); a title's page (547); the theme editor (418).

**It's an easy UI to port.** There are no bindings, converters, `INotifyPropertyChanged`, data templates, control
templates, styles, merged dictionaries or visual states. Pages set `.Text` and `.Source` themselves, and services
raise plain C# events. The tiles come from C# factories (`ITileTemplate`) that return a Grid.

## Element by element

| Silverdash uses | Avalonia | Here |
|---|---|---|
| Grid, StackPanel, Canvas, Border, TextBlock, Image, Rectangle, Ellipse, ContentControl | the same names | run (AvaloniaScene, AvaloniaBench; Canvas, Image and Ellipse in `dots` and `tiles`) |
| SolidColorBrush, LinearGradientBrush, RadialGradientBrush | the same | linear run; radial not tried |
| TranslateTransform, ScaleTransform | the same | translate run |
| `Clip` with a RectangleGeometry | `Clip` with a RectangleGeometry, or `ClipToBounds` | run (`tiles`) |
| Storyboards in code on `TranslateTransform.X/Y` and `Opacity`, `ExponentialEase` (EaseOut, exponent 5) | `Animation` with key frames, or `Transitions`; Avalonia's `ExponentialEaseOut` is 1 - 2^(-10t), so exponent 5 needs a small `Easing` of its own | animations of `TranslateTransform` and `Opacity` run (spin, slide, fade) |
| `CacheMode = BitmapCache` while grids scroll and sections fade | `Visual.CacheMode = new BitmapCache()`, the same API (Avalonia 12) | `tiles-cached` (CONSOLE.md) |
| `CompositionTarget.Rendering` as an idle-work scheduler (`UiIdle`, 30 ms budget) | `TopLevel.RequestAnimationFrame`, or a dispatcher job at `Background` priority | not tried |
| `DispatcherTimer` (9 of them), `Dispatcher.BeginInvoke` | `DispatcherTimer`, `Dispatcher.UIThread.Post` | `Post` run |
| `BitmapImage.SetSource(MemoryStream)` of PNG and JPEG; an LRU cache of 120 images | `new Bitmap(stream)`, or `Bitmap.DecodeToWidth` to decode small; Avalonia's can decode on any thread | run (`tiles`: JPEGs decoded on a thread of their own, 6 ms each) |
| `WriteableBitmap` built from raw RGB; `.Pixels` read for palettes | `WriteableBitmap` and `Lock()` | WriteableBitmap run (the bench's frame) |
| `WriteableBitmap.Render(element)` (colour sampling, debug screenshots) | `RenderTargetBitmap` | not tried |
| Custom fonts: embedded TTFs per language (Latin, Noto Sans SC), system Segoe Xbox | `FontManagerOptions`, an embedded font collection | Inter embedded and run; CJK fonts not tried |
| `GamePadButtonDown`, `GamePadThumbStickMoved`, `GamePadTriggerMoved` on the focused control | routed events of `tests/GamePad.cs`, raised by its `GamePadInput` | run (`grid`) |
| Hand-made ellipsis | `TextTrimming` | — |
| The `core:Strings.Key` attached property, resx in 24 languages | an attached property of its own; resx works the same | resources not tried |
| Theme: brushes in `App.xaml` changed in place | `Application.Resources` brushes changed in place, or dynamic resources | not tried |

## What needs work of its own

1. **TileGrid** (870 lines), the core of every screen: a virtualized surface of tiles on a Canvas, moved by a
   TranslateTransform in 150 ms eased steps, with its own selection (a ScaleTransform set directly), tile reuse by
   key, D-pad and stick navigation with repeat. It ports almost line for line (Canvas, TranslateTransform, Clip,
   ScaleTransform), so it's the first thing to bring over and measure. Its Canvas is wider than its view: Avalonia
   centres such a child when its alignment is Stretch, so it needs Left and Top.
   **Ported:** `tests/TileGrid.cs`, with the parts of `Motion` and `UiIdle` it uses (namespace `Silverdash.Controls`).
   Its head comment lists what differs from Silverdash's.
   Run so far (the `grid` scene): horizontal, two lines, with focus, the D-pad, the stick, the triggers and A.
   Since run (the `hub` scene): a vertical list with `TileWidth = 0`, and `EdgeReached` moving to the next section.
   Not run yet:
   - new `Items` reusing tiles by `TileKey`;
   - `ShowItems`;
   - `EdgeReached`;
   - focus moving away from the grid.
2. **Input.** Silverdash takes the Xbox runtime's routed events `GamePadButtonDown`, `GamePadThumbStickMoved` and
   `GamePadTriggerMoved`, delivered to the focused control. XsdkPlatform turns the controller into keys today
   (AvaloniaXenon maps the D-pad to Tab and Shift+Tab). A port wants the same three events as Avalonia routed events,
   raised from the controller poll on the focused element. Focus moves are done by hand already (`FocusHelper`,
   `EdgeReached`), which suits Avalonia's `Focus()`.
   **Done:** `tests/GamePad.cs` has the four events (`GamePad.ButtonDownEvent`, `ButtonUpEvent`,
   `ThumbStickMovedEvent`, `TriggerMovedEvent`), taken with `AddHandler`, with Silverlight's argument names. Its
   `GamePadInput` turns a state polled once a frame into them on the focused element. Polled from the console's
   controller, the state comes from `xenon_pad_state` (`tests/xenon_display.c`). A held D-pad direction repeats its
   down after 350 ms, then every 180 ms. Silverlight's runtime repeated it too; Silverdash has no repeat of its own.
   Its hub's edge cooldown (`HubPage.OnModuleEdge`) is there so that "holding the D-pad" runs to a shelf's end and
   stops, and its debug server presses a button again and again "as a held button repeats" (`UiCommands`). The
   runtime's own timings aren't known; 350 and 180 ms are this port's. The first repeat comes within the hub's 400 ms
   cooldown, so that a hold stops at a shelf's end (`hub` checks it: 4 edge pushes held back). TileGrid's stick waits
   400 ms before its first repeat, as Silverdash's does, so a stick held from a shelf's second-last tile can still
   cross on that repeat, as it could in Silverdash.
3. **Pages and navigation.** 16 `XboxApplicationPage`s in an `XboxApplicationFrame`, navigated by URI with query
   strings, recreated on each visit, with B as back and custom transitions (`Microsoft.Xbox.Transitions`). The
   navigation already goes through one place (`DashboardContext.Navigate`). Under Avalonia: a ContentControl and a
   back stack of its own, page factories by path, and `TransitioningContentControl` or the existing slide and fade.
4. **Media.** `MediaElement` inside `xbox:MediaTransport`, by URI, fed by Silverdash's own loopback HTTP server (mp3,
   wma, m4a, wmv, asf, mp4, mov). Avalonia has no media element. This needs a native player of its own; out of scope
   for the UI work.
5. **Text entry.** Its own `OnScreenKeyboard` (a TileGrid) ports with TileGrid. The system keyboard comes from XNA's
   `SoftwareKeyboardInput`; here that's `XamShowKeyboardUI` through P/Invoke.
6. **The native layer.** 68 imports from `xam.xex` and 41 from `xboxkrnl.exe` (content enumeration, `XamReadTile`,
   sign-in, launching titles, XConfig, display mode). Under this runtime P/Invoke resolves through the title's
   `__Internal` table, so each import needs an entry there (xsdk links the kernel's and XAM's exports). Also
   `NativeBuffer` and `BigEndian` from the workspace's `XboxSilverlightSdk\library\Silverlight360.Common`.
7. **Networking.** Raw Winsock through P/Invoke, its own HTTP client, SSDP, an FTP server and `https360.dll` for TLS.
   .NET's sockets run here (`tests/Sockets.cs`, `tests/Tls.cs`), so these can move to `System.Net.Sockets` and
   `SslStream`.

## Background load as Silverdash has it

- 21 threads of its own (library, images, FTP, the media server, network settings, the disc, the debug server) and
  `ThreadPool` work handed back through `Dispatcher.BeginInvoke`.
- Images: two reader threads, the decoding batched onto the UI thread in idle time (`UiIdle`).
- `UiIdle.WaitWhileMoving` holds background threads back while the user is giving input.
- XML (XDocument) for DLNA and Marketplace art, and a hand-written JSON reader.

On this runtime two findings from AvaloniaBench apply (CONSOLE.md, "UI under background load"):
- Background threads are pinned to a hardware thread where Skia's band workers also run; the band pool no longer
  waits for a worker that a busy thread holds up.
- Collections whose arrays pass 8000 bytes, built and dropped by background work, make every nursery collection
  promote their young contents (tens of ms a pause on Xenon). Background code should keep big collections and clear
  them.

## Order of work

1. TileGrid's scrolling as a bench scene: a grid of cover tiles, moved in 150 ms eased steps as the D-pad would,
   with tiles realized and recycled as they scroll in, under a Silverdash-like load (image decoding plus the
   catalogue work). Done: `tiles`.
2. Gamepad routed events in XsdkPlatform, and TileGrid itself ported with them. Done: `grid` (CONSOLE.md, "TileGrid
   ported").
3. The hub's section slide and the wallpaper crossfade. Done: `hub` (`tests/Hub.cs`; CONSOLE.md, "The hub ported").
   Left out of the port: the profile, clock, logo swap, progress bar, legend and the dashboard's services. Every
   wallpaper is made before the hub shows, where Silverdash decodes them in idle time and waits for one that isn't.
   A section is any control with a TileGrid to focus (`HubSection`); FocusHelper is ported with it.
4. Pages, navigation and transitions; then the native layer, page by page. Pages and navigation done: `pages`
   (`tests/Pages.cs`; CONSOLE.md, "Pages and navigation"). The frame (`PageFrame`) has a back stack of addresses and
   makes pages from factories by path, again on each visit, with the query string. B that no page takes goes back,
   and the first page stays. It plays Silverdash's own page transition: a 150 ms slide of 30 px with a fade up from
   0.3, and the page going taken away at once. `BackSelection` is ported, and the hub's sections outlive its pages as
   they do in Silverdash: `Hub`'s section is static, and it takes its sections' edges while it's shown. The pages
   themselves are stand-ins (a title's page, settings groups); porting Silverdash's own pages needs the native layer.
