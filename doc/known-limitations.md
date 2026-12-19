# Known limitations

NeoAstra shows the browser engine of each platform rather than an engine of its own, so some behavior
differs between Windows, macOS, and Linux. This page lists those differences and the other limits to
know about. [Platforms and runtime dependencies](platform-support.md) lists the supported targets,
and [open follow-ups](open-follow-ups.md) lists the defects and checks that are still to do.

## Backend capability differences

Applications should query `NeoEnvironment.GetCapability` and provide a safe fallback rather than
assuming that every browser engine supports every portable event.

| Area | Windows / WebView2 | macOS / WKWebView | Linux / WebKitGTK 6.0 |
| --- | --- | --- | --- |
| File-chooser interception | Not exposed by the portable backend | Available | Available |
| Client-certificate decisions | Available | Not exposed | Not exposed |
| TLS-error decisions | Available | Available | Not exposed |
| Fullscreen decisions | Available | Not exposed | Available |
| Download pause/resume | Available when reported by the runtime | Not exposed | Not exposed |
| Trusted message origins | Exact trusted-origin policy available | Exact trusted-origin policy available | Unavailable; sender-origin data is not trustworthy |
| Views placed in a window (`BoundedInWindow`, `SetBounds`, `IsVisible`, `Focus`, `PlaceOver`, `KeyChordPressed`) | Available; bounds in physical pixels | Available; bounds in points | Available; bounds in GTK logical pixels. Verified on X11 and on GNOME Wayland |
| Scripts of isolated worlds and their bindings (`NeoCapability.ScriptWorldChannel`) | Available, through the DevTools protocol of the view | Available from macOS 11 | Available |
| Arbitrary-method top-level navigation | Available | Available | Not exposed; only a plain `GET` without extra headers/body uses portable navigation |
| Back/forward availability (`CanGoBack`, `CanGoForward`) | Available | Available | Available |
| Kind of a navigation request (`NeoNavigationRequest.Kind`) | Reported from the WebView2 Runtime 115 on | Reported; unknown for a reload or a history navigation after a form submission | Reported; unknown for a reload or a history navigation after a form submission |
| History navigation turned off (`NeoBrowserFeatures.HistoryNavigation`) | Available from the WebView2 Runtime 115 on | Available | Available |
| Peer connections (WebRTC) turned off (`NeoBrowserFeatures.PeerConnections`) | Not available: WebView2 has no setting and Chromium no switch; `ArePeerConnectionsOff` stays `false` | Available, through a preference of WebKit that is not part of its public interface | Available |
| Replacing the current entry of the history, or clearing the history, from the host | Not exposed by the engine | Not exposed by the engine | Not exposed by the engine |
| Chromeless native drag | Available | Available | Available when the compositor accepts the current pointer event |
| Chromeless native resize | Available | Not exposed | Available when the compositor accepts the current pointer event |
| Content extended into the title bar | Available | Available | Available where GTK draws client-side decorations |
| Native window controls over extended content | Available; Windows 11 snap layouts included | Available; system-defined height and position | Not exposed; the application draws its controls |
| CSS drag regions | Native `app-region` | Emulated from the pointer press | Emulated from the pointer press |
| Built-in browser shortcuts (find, print, reload, zoom) | Can be turned off | Not present in the engine | Not present in the engine |
| Default context menu | Can be turned off | Can be turned off | Can be turned off |
| Tab key stopping on links (`NeoBrowserFeatures.TabFocusesLinks`) | Always on | Off unless turned on | On unless turned off |
| User gesture of a navigation or new-window request (`IsUserInitiated`) | Reported by the engine; a script of the host counts as one | Only a link that the user clicked or activated with Enter | Reported by the engine |
| Link activation of a request (`IsLinkActivation`) | Not exposed | Available | Available |
| Redirect told apart from a user-initiated navigation | Available | Not exposed | Available |
| Navigation request for a link in a subframe | Available | Available | Raised as one of the main frame, with `IsMainFrameKnown` false |
| Microphone or camera of a page (`getUserMedia`) | Available | Available from macOS 12, in an application whose bundle says why it wants the device | Available |
| Origin of a permission request (`NeoPermissionRequest.Origin`) | The document that asks | The document that asks | The page of the view for a microphone or a camera; none for the other kinds |
| User action of a permission request (`NeoPermissionRequest.IsUserInitiated`) | Reported by the engine | Not exposed; always `false` | Not exposed; always `false` |
| Permission answer kept for the origin (`NeoPermissionRequest.CanPersist`) | Available | Not exposed; every document is asked | Not exposed; every document is asked |
| DevTools from a keyboard shortcut or `OpenDevTools()` | Available | No public launch API; [opt in to the context menu or Safari Develop](chromeless-windows.md#macos-web-inspector) | Available |
| Capture of the viewport or a region of it (`CaptureAsync`) | Available; the view must be visible | Available | Available |
| Capture of the whole document (`NeoCaptureOptions.FullPage`) | Available; each side is limited to 16,384 CSS pixels at a zoom of 100 percent, and to as many divided by the zoom in a zoomed view | Not exposed | Available |
| Reload that leaves the cache out (`Reload(true)`) | Available through the DevTools protocol | Available | Available |
| Browser automation (`NeoAutomation`) | Available | Available | Available |
| Messages of a page that wait for the host | No limit met with 100,000 | The page ends at 50,000 | No limit met with 100,000 |
| Mutable per-window task-switcher membership | Available | Not exposed; Dock membership is application-scoped | Available as a window-manager hint |
| Separate browser data for each `UserDataRoot` | Available; the root is the WebView2 user-data folder | Available from macOS 14; WebKit keeps the data in its own container | Available; the root holds the WebKitGTK data and cache directories |
| Deleting the data of a root (`NeoApplication.DeleteUserDataRootAsync`) | Available; deletes the folder once no process uses it, waiting at most 30 seconds | Available from macOS 14; removes the WebKit store of the root | Available; deletes the root directory, starting again for at most 10 seconds while WebKitGTK still writes to it |
| Private environment (`IsPrivate`) | Available; every view is InPrivate, and the in-memory data is shared across the user-data folder | Available; one in-memory store for each environment | Available; one in-memory session for each environment |

WebKit callback contracts require a popup request on macOS and Linux to be decided synchronously. A
handler for one that does not complete inline receives the documented safe default instead of an
unbounded asynchronous deferral. A JavaScript dialog waits for its handler on every backend, and a
file chooser on the backends that ask about one (WebView2 shows its own), for at most
`NeoAstraOptions.DecisionTimeout`: a host that shows a dialog of its own for a file input answers once
the user has chosen, and a file input still open at the deadline is canceled.

The engine's own JavaScript dialogs and the `ScriptDialogRequested` handler exclude each other; see
[built-in browser shortcuts and menus](chromeless-windows.md#built-in-browser-shortcuts-and-menus).
WebView2 raises the request only while its own dialogs are off, and reads that switch when it loads a
document: a handler assigned after a document has loaded gets the dialogs of the next one. This was
observed on Windows 11 with the WebView2 Runtime 154. A dialog that stays open until its decision
arrives was also run on macOS 15 and with WebKitGTK 2.52, in windows that are not shown, by the dialog
scenario of the conformance harness.

`IsUserInitiated` on a navigation or new-window request is narrower on macOS than on Windows and
Linux; [links that open outside the web view](capabilities-and-security.md#links-that-open-outside-the-web-view)
has the table. WKWebView tells its host the navigation type of a request and the mouse button of the
click that made it, and nothing about the user gesture a script runs in. These were observed on
macOS 26: a link that the user clicks, and one activated with the Enter key, arrive as a link
activation with a button; `click()` on a link from a script arrives as a link activation without one,
whether or not the script handles a click; `location.href` and `window.open` arrive as neither; and
the redirect of a clicked link arrives exactly like the link. WebKit does know the user gesture and
the redirect, and has them on `WKNavigationAction` as `_isUserInitiated` and `_isRedirect`. Those
are private, NeoAstra does not use them: an application that calls private API is refused by the Mac
App Store, and the native library is part of every application. On Linux the values are the ones
WebKitGTK documents.

On Windows `IsUserInitiated` is the user gesture of WebView2, which is wider than a click. These were
observed on Windows 11 with the WebView2 Runtime 154, with clicks and key presses sent to the view as
input: a link that the user clicks or activates with the Enter key, and `location.href`,
`window.open`, `click()` on a link, and `submit()` on a form from a click handler, are user-initiated;
so is a timer that such a handler starts when it runs one second later, and not when it runs seven
seconds later; a page that does the same from a timer without any input is not; and the redirect of a
clicked link is not. A script that the host runs with `EvaluateScriptAsync` counts as an action of the
user for WebView2, whatever it does: a navigation that the page started by itself one second and four
seconds after `EvaluateScriptAsync("1 + 1")` was user-initiated, and seven seconds after it was not.
`PostMessageAsync` does not do that, and a navigation that the host starts with `NavigateAsync` is
user-initiated. A view that the host scripts therefore reports the navigations of its page as
user-initiated most of the time; `NeoAutomation` evaluates scripts as well.

WebView2 raises `NavigationStarting` for the top-level document and `FrameNavigationStarting` for
subframes. Both reach `NavigationRequested`, including redirects, with `IsMainFrame` describing the
target, not the initiator. Do not infer this flag from a resource request: see
[custom schemes and the managed bridge](#custom-schemes-and-the-managed-bridge). For the limits of
`AllowFrameOrigins` on other platforms see [embedding HTTPS pages](capabilities-and-security.md#embedding-https-pages).

WebKitGTK tells the frame of a navigation with its response, not with the navigation action that
`NavigationRequested` reports. On Linux `IsMainFrame` is therefore `true` for every request, and
`NeoNavigationRequest.IsMainFrameKnown` is `false`. A handler answers
`NeoNavigationDecision.AllowSubframe` for an address that only a subframe may load: the request is
sent, and the view refuses the response when it is the document of the main frame. The view keeps
the origin of such an address for as long as it lives, up to 256 origins, and refuses every later
response of that origin as its main document, as well as the error page of a request of that origin
that failed. It cancels an address without an origin, such as a
`data:` address, because that has no origin to keep. On the other platforms `AllowSubframe` allows a
subframe and cancels the main frame at once. The Android WebView raises no `NavigationRequested` for
the HTTP(S) navigations of a subframe.

History navigation was observed on Windows 11 with the WebView2 Runtime 154, with the buttons of a
mouse and the browser commands of a keyboard sent to the view as input. The back and forward buttons
of a mouse, the browser-back and browser-forward commands, `history.back()`, `history.forward()`,
`history.go(n)`, `GoBack()`, and `GoForward()` each raise one `NavigationRequested` of the kind
`BackForward`, none of them user-initiated, also for an entry with the address of the document that
is shown. `Reload()` and `location.reload()` are of the kind `Reload`, and a navigation of the host,
of a link, or of a script is a `NewDocument`. A move to an entry that the page added with
`history.pushState` raises nothing. With `NeoBrowserFeatures.HistoryNavigation` off, none of those
history navigations loads a document or reaches `NavigationRequested`, in the top-level document or in
a frame, a reload that follows at once still loads the document, and the back button of a mouse still
walks the entries that the page added for itself.

The Browser Back and Forward keys of a keyboard no longer walk the history of a WebView2 view once
Edge applies one of its experiments, which it downloads into the user-data folder and applies from the
next start of the browser. This was observed on 2026-10-18 with the WebView2 Runtimes 154 and 155: in
such a folder neither a real key nor its `WM_APPCOMMAND` navigates, while a folder without the
download navigates for both, and the buttons of a mouse navigate in both. NeoAstra neither handles
these keys nor turns the experiment off, and its tests no longer ask for them.
[History navigation](chromeless-windows.md#history-navigation)
describes the switch. On macOS and Linux the kind is the navigation type that WKWebView and WebKitGTK
report, where a reload and a history navigation of a document that came from a form submission share
one type (`WKNavigationTypeFormResubmitted`, `WEBKIT_NAVIGATION_TYPE_FORM_RESUBMITTED`): its kind is
`Unknown`, and a view without history navigation lets it through rather than refuse a reload.

A host cannot replace the entry of the history that a view shows, or drop its history: no engine has
an interface for it. A page replaces its own entry with `location.replace`, which leaves no entry
behind on WebView2 and with WebKitGTK 2.52 (`CanGoBack` stays `false` and `history.length` stays 1).

WebView2 starts the request of a navigation while its host answers `NavigationStarting`, and drops
the response when the host refuses. NeoAstra answers the request of a navigation that the host has
just refused with an empty response, so the view does not request an address that it does not show:
before, a refused link, or one sent to the system browser, was requested by the view first, and
`EvaluateScriptAsync` waited for the response, two minutes with a server that did not answer. This
relies on WebView2 asking about the request after it asked about the navigation, which it did in every
run and which its documentation does not promise; a request that came first would go out as before.
Until the next navigation, and for ten seconds at most, the first request of a document at the refused
address is taken for that request, also when a frame makes it.

`OpenExternal` on a navigation or new-window request opens web addresses only. A handler that used
it for a `mailto:` link or for the scheme of another application now gets
`NeoExternalOpenStatus.Refused` from `ExternalOpenCompleted`, and nothing opens; open those with
`NeoExternalOpener` or with the application's own code. `Opened` means that the system took the
address: `ShellExecute` on Windows, `NSWorkspace` on macOS, and the default application of GIO on
Linux, which hands the address to the desktop portal in a sandbox. None of them tells whether a
browser then showed the page. On Windows this was run with a server on the loopback interface: the
default browser requested the address of a link and of a link with `target="_blank"`, and an address
of 32,000 characters in full. `Failed` was not seen on any platform.

`NavigationCompleted` relays the browser engine's own completion notification, which does not say how
far the page's scripts have got. WKWebView can raise it while `document.readyState` is still
`interactive`, before a `<script type="module">` in the document has run and before `DOMContentLoaded`
and `load`. Classic scripts, including `defer` scripts, had already run in the same checks. Do not read
state set by a page script straight from a `NavigationCompleted` handler; wait for a signal from the
page, such as the frontend transport handshake, or until `document.readyState` is `complete`. This was
observed on macOS 26 for custom-scheme and HTTP documents. WebKitGTK uses the same engine but has not
been checked.

Do not expect `EvaluateScriptAsync` to wait for a Promise. It returns the completion value of the
script as the browser engine reports it, so a script that ends in a Promise, which every call to an
`async` function does, gives no usable result. WebView2 returns the serialized Promise object.
WKWebView and WebKitGTK fail the evaluation with a `NeoAstraException`: `Domain` `wkwebview` and
`NativeCode` 5 on macOS, `Domain` `webkitgtk` and `NativeCode` 601 on Linux. WKWebView reports that
code for any value it cannot return, such as a function or a DOM node. A script that throws fails
with the code 4 on macOS and 699 on Linux, and completes with `null` on Windows. A value without a
JSON form, such as a date or a number that is not finite, comes back as `null` on macOS. To read the
outcome of asynchronous work, have the page store it or post it as a message, then read it from a
later evaluation or the message handler.

On macOS a page must not post messages much faster than the host handles them. WebKit ends the web
content process of a page once 50,000 of its messages wait for the main thread of the application, and
drops them. The view raises `ProcessFailed` with the kind `WebProcessExited` and the recovery action
`RecreateView`. Evaluations in that view then fail with the `NativeCode` 5 described above, although
no result is at fault: check `ProcessFailed` before reading that code as a result WKWebView cannot
return. On a macOS 15 machine, one loop of 60,000 `send` calls of `@neoastra/client` ended the page,
and one of 45,000 arrived. The limit was not met with WebView2 or WebKitGTK. A page that has that many
messages should send them in groups and wait for an answer of the host between two groups, for example
the result of a call. A timer between the groups is not enough: it does not tie the page to the host,
and the engines slow the timers of a page that is not visible.

`NeoAstra.CaptureAsync` returns a PNG or JPEG image of what a view shows. The image is in device
pixels: its size is the captured size in CSS pixels multiplied by the zoom and the device scale. A
region is given in CSS pixels from the top-left corner of the visible viewport, as
`getBoundingClientRect()` reports them, and the part of it outside the viewport is left out. WebView2
captures through its DevTools protocol, which draws a frame only for a visible view, so a view in a
hidden window fails with `InvalidOperationException` there; pass a cancellation token that bounds the
wait on the other backends. WKWebView has no call for the part of a document outside the viewport, so
`FullPage` reports `NotSupportedException` on macOS; query `NeoCapability.CaptureFullPage`. On macOS a
region is scaled by the zoom of the view and by the magnification of a pinch, which is exact while the
user has not panned a page that they magnified. The capture of the viewport and of a region was run on Windows 11, on macOS 15, and with WebKitGTK 2.52, and the
capture of a whole document on Windows 11 and with WebKitGTK 2.52, by the screenshot scenario of the
conformance harness. That scenario also captures an element in a view zoomed to 200 percent, which was
run on Windows 11, on macOS 15 and 26, and with WebKitGTK 2.52. Up to NeoAstra 1.4.0 the Windows
backend gave WebView2 a region in CSS pixels, where its DevTools protocol counts in the units of the
view at a zoom of 100 percent: in a zoomed view the image of a region showed another part of the page,
and the image of a whole document a part of it. The unit tests capture a region and a whole document
at 50, 150, and 200 percent, also in a window counted in the pixels of a display at 150 percent.

`NeoAstra.ZoomFactor` is the page zoom of the engine on every backend: the `ZoomFactor` of WebView2,
the `pageZoom` of WKWebView, and the zoom level of WebKitGTK. The page is laid out again in a viewport
of the size of the view divided by the zoom, so a view of 1280 by 860 logical units at 90 percent shows
a page of 1422 by 955 CSS pixels that fills it, and `visualViewport.scale` stays 1. The zoom belongs to
the view: it can be set before the first document, and a new document, a reload, and on macOS a web
content process that was started again keep it. On macOS the pinch of a trackpad is something else: it
magnifies the picture of a page that keeps its layout, as it does in Safari, it is not part of
`ZoomFactor`, and `NeoBrowserFeatures.ZoomControls` turns it off. Up to NeoAstra 1.3.0 the macOS
backend set that magnification for `ZoomFactor`, so a zoom below 100 percent left a part of the view
empty, and a new document or a reload set it back to 100 percent.

`NeoAutomation` works inside the page with standard DOM APIs, because the three engines share no
debugging protocol. Its input is dispatched as untrusted DOM events, its console and network lists hold
what a page can observe, and its snapshots are computed from the DOM rather than read from the
accessibility tree of the engine; [browser automation](browser-automation.md#how-it-differs-from-chrome-devtools-mcp)
lists what follows from that. The tools of Chrome DevTools MCP that depend on Chrome itself, such as
emulation, performance traces, and heap snapshots, are not provided.

Chromeless drag and resize entry points must be called while a native pointer press is still held.
They deliberately do not synthesize global input. A backend reports `InvalidOperationException`
when no suitable press is active and `NotSupportedException` when the operation has no safe native
implementation. Title-bar styles, drag regions, and the built-in browser feature switches are described in
[chromeless windows](chromeless-windows.md); they have been exercised on Windows 11, while the macOS
and Linux implementations have not yet been run on their target hosts. On Windows, blended caption
buttons and top-edge resizing over the browser view require an application manifest that declares
Windows 8 or later support. Linux window positioning is compositor-controlled on Wayland, so `Position`,
`PositionChanged`, startup coordinates, and position restoration are best-effort there; size, focus,
and native window-state transitions remain available. The GTK backend does not apply a position on X11 either: GTK 4 has no
call that places a window or tells where it is, so `NeoWindow.MoveToDisplay` throws `NotSupportedException`, and
`NeoApplication.GetWindowAt` and `NeoAstra.ClientToScreen` return `null` with GTK.

[Displays](displays-and-window-placement.md) differ in what each platform tells. GTK names no primary display, so the one at the
origin of the desktop is taken for it, and tells no rotation; on Wayland it tells no work area, which is then the bounds of the
display. Windows names a display after a restart by the device path of its monitor, macOS by its vendor, model, and serial
numbers, and GTK by its connector, manufacturer, and model; two identical monitors that the platform does not tell apart are told
apart by their order. Virtual desktops are told and moved on Windows only: macOS tells whether a window is on the active Space and
can show it on every Space, but has no public identifier of a Space nor a way to move a window to one, and GTK 4 tells nothing of
workspaces. The macOS and GTK display code has been written against the platform documentation and has not yet been run on those
platforms.

`Position` is the top-left corner of the window, including its frame, measured from the top-left
corner of the primary display, and `ClientSize` excludes the frame and a standard title bar. Windows
and macOS report and accept both in that form, which is also the coordinate space of display
snapshots. On macOS, AppKit keeps a titled window's title bar below the menu bar, so a requested
position can be adjusted; the adjusted value is what `Position` then reports. AppKit also applies
`MinimumClientSize` and `MaximumClientSize` to interactive resizing only, so an assigned `ClientSize`
outside those limits is not clamped there as it is on Windows. The macOS conversion between this
contract and AppKit's bottom-left-origin frames is checked by the native ABI test, which passes on the
macOS runners of the native workflow.

`Position`, `ClientSize`, the size limits, and the position and size of `NeoWindowOptions` are in the
units that the platform counts a window in. On macOS and with GTK those are logical units: the same
on every display, and the size of a CSS pixel of a page at 100 percent zoom. On Windows they are the
units that the system gives the process. An application whose manifest declares awareness of display
scaling gets the pixels of the display, and `NeoWindow.ScaleFactor` of them make one logical unit: at
150 percent a window with a `ClientSize` of 900 by 700 shows a page of 600 by 467 CSS pixels, and a
size that is meant in logical units is multiplied by `ScaleFactor`. An application that declares no
awareness gets logical units and a `ScaleFactor` of 1, and the system scales what it draws.
`ScaleFactor` is known from the moment a window exists, and `ScaleFactorChanged` reports a change;
with GTK it is a whole number. `NeoApplication.GetDisplays()` describes the displays in the units of the windows, while the
display snapshots of `NeoSystemInfoService` are in logical units, and `NeoWindowStateRestore.Clamp` compares a window with them
in the units of the window.
On Windows the frame that `Position` is the corner of has a border that is not drawn on its left,
right, and bottom sides, 9 pixels wide at 150 percent, so a window whose visible edge is at the left
edge of a display has a position that many pixels to the left of it. `NeoWindow.FrameBounds` is the
rectangle that the window shows, in the same units: its frame with its title bar and without those
borders. On macOS it is the frame of the window, which has a standard title bar above the client
area, and with GTK it is the rectangle of `Position` and `ClientSize`. It is known for a hidden
window, and it is read on the thread of the window. `NeoWindowStateController` saves it with a
placement, and `Clamp` compares it with the displays; see
[persistence and secrets](desktop-services.md#persistence-and-secrets). With a native library from
before `neoastra_window_get_frame` the value is the rectangle of `Position` and `ClientSize` on every
platform.
On Windows a minimized window reports a position of -32000 by -32000 and a client size of 0 by 0, as
Win32 does. `NeoWindowStateController` saves the bounds that such a window goes back to.

With GTK the size of a window includes a title bar that the window draws itself. A GTK window that is
on screen takes a size when it is laid out next: `ClientSize` returns the assigned value until then
and the size that the window has from then on, and `ClientSizeChanged` reports a size that the
screen, a size limit, the state of the window, or the user gave it.

## Download policies on Linux

`DownloadRequested` supports asynchronous destination policies on WebKitGTK 6.0. The engine waits
without writing the destination file until the policy chooses a destination or cancels. Use
`NeoDownloadDecision.Accept` with an **absolute filesystem path**, not a `file://` URI. An explicit
`Default` uses WebKit's usual Downloads directory (the home directory when XDG has no Downloads
directory) and suggested filename; existing files are not overwritten by default.

An absent, failed, canceled, or timed-out policy cancels the request. `NeoDownload.Cancel()` and view
teardown also settle a pending destination, so a late response cannot restart the download. Started
is reported only after acceptance, and completion is reported once; canceled downloads have the
`Canceled` state. Native clients that retain the decision may safely complete or release their own
reference after the destination signal returns. Once cancellation, timeout, or view teardown has
settled the native decision, a late completion returns `NEOASTRA_ERROR_INVALID_STATE`. A completion
after the deadline but before the timeout has run returns `NEOASTRA_ERROR_TIMED_OUT` and settles the
decision as timed out; retaining a handle does not extend its deadline.

## Permission requests and capture

A page asks the browser for a microphone or a camera with `navigator.mediaDevices.getUserMedia`, and
the browser asks the host through `NeoAstra.PermissionRequested`. A view without a handler refuses
every request, so capture is off until the host allows it:

```csharp
view.PermissionRequested = request => ValueTask.FromResult(
    request.Kind == NeoPermissionKind.Microphone && request.Origin is { Scheme: "app", Host: "myapp" }
        ? NeoPermissionDecision.AllowOnce
        : NeoPermissionDecision.DenyOnce);
```

A `NeoApp` application answers with `NeoAppBuilder.AllowPermissions` or `OnPermissionRequest`,
which check the origin of the application themselves: see
[browser permissions in the simple host](application-lifecycle-and-hosting.md#browser-permissions-in-the-simple-host).

The page must be a secure context, which a page of a scheme registered with
`NeoCustomScheme.Application` is on every backend: it has `navigator.mediaDevices`, and an
`AudioContext` loads the module of an `AudioWorklet` from the scheme. NeoAstra has no switch for
capture: the handler is the switch.

What a request tells differs:

- **Windows.** WebView2 gives the origin of the document that asks, whether an action of the user
  started the request, and keeps an answer given with `AllowAndPersist` or `DenyAndPersist` in the
  profile, after which it no longer asks for that origin and kind. A page that asks for a microphone
  and a camera together raises one request for each. A page that started by itself, captured a
  microphone that needs no hardware (`--use-fake-device-for-media-stream`) and connected it to an
  `AudioWorklet` was run on Windows 11 with the WebView2 Runtime 154 by the unit tests, and the capture
  of a real microphone by the conformance harness.
- **macOS.** WKWebView asks from macOS 12 on. As on iOS, NeoAstra uses the security origin of the
  initiating frame, not the top document. WebKit does not tell whether the user acted and keeps no
  answer: `IsUserInitiated` and `CanPersist` are `false`, and `AllowAndPersist` allows once. WebKit gives a
  page its `navigator.mediaDevices` only in an application that could capture: one whose bundle has
  `NSMicrophoneUsageDescription` or `NSCameraUsageDescription` in its `Info.plist`, or that has the
  access of the system already. An application that is not started from such a bundle, `dotnet run`
  included, has a page without `navigator.mediaDevices`. Before it asks the host, WebKit asks the
  system, which shows its own prompt the first time. A signed application needs the entitlement
  `com.apple.security.device.audio-input` for a microphone under the hardened runtime. The rules of
  the bundle and of the entitlement are read from the source of WebKit and the documentation of Apple,
  and were not observed. The capture of a microphone into an `AudioWorklet`, with a request that
  carries the origin of the page, was run by the conformance harness on macOS 15, on a runner of
  GitHub Actions whose processes have the access of the system without a bundle.
- **Linux.** WebKitGTK does not tell which origin asks. For microphone, camera and screen capture,
  NeoAstra reports the top document's origin, which cannot identify a requesting subframe. The other
  kinds of request have no origin. A page that reads what
  another application copied (`navigator.clipboard.readText` or `read`) asks with the kind
  `ClipboardRead` from WebKitGTK 2.42 on, without an origin: any frame of the page with a user gesture
  can make that request, so a host that allows it allows every frame of the page. A page reads what it
  copied itself without asking. `IsUserInitiated` and `CanPersist` are `false`. WebKitGTK has capture
  on by default since 2.46 and off before; NeoAstra turns it on for every view. The capture of a microphone into an `AudioWorklet` was run with
  WebKitGTK 2.52 by the conformance harness, in a desktop session; a machine without a microphone
  refuses the page with an `OverconstrainedError` before the host is asked.

A page that asks for a microphone and a camera together, with
`getUserMedia({ audio: true, video: true })`, asks the host about each device on every backend: the
handler gets a request of the kind `Microphone` and one of the kind `Camera`, both before either is
answered. WebView2 makes these two requests itself. WebKit makes one request of the two devices and
takes one answer, so on macOS and Linux NeoAstra asks the host twice and gives WebKit the two answers
as one: the page gets both devices when the host allows both, and neither when the host refuses one,
as in WebView2. Where the host refuses neither and answers `Default` for one, WKWebView shows its own
prompt, and WebKitGTK, which has none, refuses. A page that asks for one device and for both, with a
host that allows both or refuses one, is run by the native tests on macOS 15 and 26 and with WebKitGTK 2.52,
with the devices that WebKit makes up for its tests, and on Windows by the unit tests with the fake
devices of WebView2; the conformance harness asks for both where a machine has both.

On macOS and Linux a page that is not visible gets no answer: WebKit keeps its request until the page
is shown. WebKit also keeps the answer of the host for the document: it answers a later request of the
same document for the same devices by itself, and a new document is asked again. That is read from
the source of WebKit.

## Browser data and user-data roots

`NeoEnvironmentOptions.UserDataRoot` names where an environment keeps cookies, local storage, IndexedDB,
and other website data. Environments on different roots do not see each other's data, and an
environment on the same root finds its data again. Where the data is kept depends on the browser engine:

- **Windows.** The root is the WebView2 user-data folder. The data is in that directory and goes away
  with it. Without a root, WebView2 uses its default folder.
- **macOS.** WKWebView does not let an application choose a storage directory. From macOS 14, each
  root selects a persistent WebKit store of its own by an identifier derived from the resolved absolute
  path of the root: symbolic links and letter case are resolved for the part of the path that exists,
  and the directory is neither created nor read. WebKit keeps these stores in its own per-application
  container, `~/Library/WebKit/<bundle identifier or executable name>/WebsiteDataStore/`, not under
  the root. Deleting, moving, or copying the root directory therefore does not delete, move, or copy
  the data: a root at the same path finds its data again, a root at a new path starts empty, and a
  root that is no longer used leaves its store behind until it is deleted, as described below. Give
  throwaway instances such as tests a private environment, which stores nothing. Without a root,
  the environment uses the application's default WebKit store.
  Before macOS 14 the root has no effect: every environment that is not private shares the default
  store, and the backend logs a warning when such an environment asks for a root.
- **Linux.** Each root has a persistent WebKitGTK network session of its own, which keeps website data
  in `data` and caches in `cache` under the root, and cookies in `data/cookies.sqlite`. The backend
  creates the two directories, accessible to the user only, and fails the creation of the environment
  when it cannot. The data goes away with the root directory. Environments of one process on the same
  root share one session, however the path is spelled. Without a root, the environment uses the default
  WebKitGTK session. WebKitGTK keeps that session in the user's data and cache directories under the
  program name of the process. A NeoAstra host normally has no program name, and WebKitGTK then uses
  `webkitgtk`, a directory that every such application shares. Cookies of the default session are in
  memory only and do not survive a restart.

`NeoApplication.DeleteUserDataRootAsync` deletes what environments on a root stored, for example the
sign-ins of a session that goes away. Release all environments using that store, with their profiles
and views, before deleting it. The call refuses a store that is in use, and a new environment cannot
start using the store while it is being deleted. Cancellation is best effort; it does not roll back
data already removed.

On Windows and Linux, **use a dedicated directory**: deletion removes everything under the supplied
path, not just files created by the browser. Do not share the directory with another process.
Deletion also refuses a directory that contains, or sits inside, an active root.

- **Windows.** WebView2 can hold files open briefly after its last view closes. NeoAstra retries
  moving the directory aside for up to 30 seconds before deleting it. If Windows still refuses
  the move because the directory is in use, the directory is left intact and the call fails with
  `InvalidOperationException`. Do not override WebView2's user-data folder through environment
  variables or policy when using per-root storage: deletion targets the supplied directory, not
  the override. Relative roots are resolved beside the executable. Drive and share roots, the user
  profile and application-data directories themselves, and Windows and program directories are protected.
- **macOS 14 and iOS 17 and later.** The WebKit store of the root goes. Its data is first cleared
  through the store, because the WebKit network process keeps the cookies it read in memory, and a new
  store of the root would otherwise find them again in the same run. WebKit lets the store go a moment
  later, and the removal is retried for up to five seconds. The root directory itself is not touched.
- **Linux.** The root must be a directory. Deletion refuses the home directory, its ancestors, and
  paths overlapping the default WebKitGTK data or cache. The network process of WebKitGTK lets go of
  a root a moment after its last environment is released, and can still write a file there. A
  removal that such a write interrupts starts again, for up to ten seconds. Another failure, such
  as a missing permission, is reported at once.
- **Earlier macOS and iOS, and Android.** Roots have no store of their own, and the call throws
  `NotSupportedException`. An application that deletes the data of a part that goes away cannot
  then offer that part a store of its own that keeps sign-ins.

A profile that is not ephemeral is the store of its environment on macOS and Linux, so it follows the
root and the private mode of that environment. Named profiles have storage of their own on Windows only.
A profile follows the private mode of its environment there as well; see
[private environments](#private-environments).

NeoAstra releases that ignored the root on macOS and Linux kept the data of every environment in the
default store: the application's default WebKit store on macOS, the default WebKitGTK session on Linux.
That data stays there and is not copied into the store of a root: WebKit has no public way to copy a
complete store on macOS, and nothing records which root the shared data belonged to. After an upgrade,
an environment with a root therefore starts with empty storage on macOS and Linux, while an environment
without a root still opens the earlier data. An application that wants one of its instances to keep
that data leaves `UserDataRoot` unset for that instance on those platforms and passes a root for the
others.

### Private environments

`NeoEnvironmentOptions.IsPrivate` asks for an environment that keeps cookies, local storage, IndexedDB,
caches, and other website data in memory only. Every view of a private environment is private, with or
without a profile. A profile that is not ephemeral does not opt out: in a private environment its data
is in memory as well. `NeoProfile.IsEphemeral` still reports what the profile was created with.

- **Windows.** WebView2 has no private environment: InPrivate mode is chosen for each view, so NeoAstra
  creates every view of a private environment as an InPrivate view. WebView2 keeps the InPrivate data of
  a profile in memory, apart from the persistent data of the same profile. Views without a profile and
  profiles without a name use the default profile and so share one in-memory store; a named profile has
  an in-memory store of its own. Three things differ from macOS and Linux:
  - The user-data folder is still used. WebView2 creates it, keeps its own browser files in it, and
    creates a directory for each profile, named or default, but an InPrivate view stores no website data
    there.
  - An in-memory store belongs to the browser process of the user-data folder, not to one environment
    or profile object, and everything on that root that selects it shares it. Private environments share
    the store of the default profile with each other and with ephemeral profiles that have no name;
    ephemeral profiles with the same name share theirs. Give a profile a name of its own to keep its
    data apart.
  - WebView2 discards the InPrivate data of a profile when the last view using it closes, which can be
    before the environment is disposed.

  A WebView2 Runtime without profile support, which came with version 101, cannot create InPrivate
  views: view creation fails there rather than store the data of a private environment. The Windows
  mapping has not yet been run on its target host.
- **macOS.** A private environment has one non-persistent WebKit store, which lasts as long as the
  environment. A profile that is not ephemeral uses that store, and an ephemeral profile has a
  non-persistent store of its own.
- **Linux.** A private environment has one ephemeral WebKitGTK network session, which lasts as long as
  the environment. A profile that is not ephemeral uses that session, and an ephemeral profile has an
  ephemeral session of its own.

NeoAstra releases that ignored `IsPrivate` on Windows created a view of a private environment on a
persistent profile of the user-data folder unless the view had an ephemeral profile. Website data
written by those releases is still in that folder, and a private environment neither reads nor removes
it. Delete the folder while nothing uses it, or clear it with `NeoProfile.ClearDataAsync` on a profile
of an environment on the same root that is not private.

## Custom schemes and the managed bridge

- Managed resource-provider callbacks are currently synchronous on every backend. Generated byte
  responses and synchronously buffered request bodies have a 64 MiB limit; file responses avoid
  copying the entire file into managed memory.
- WebKitGTK 6.0 does not provide trustworthy initiating-origin, frame, or resource-kind metadata for
  custom-scheme requests, and its script-message callback does not provide trustworthy sender-origin
  data. Linux therefore rejects `NeoBridgePolicy.TrustedOrigins`; `TrustEntireView` reports a null
  source origin and trusts every script of the top-level document. Frames have no handler: see
  [frames and content of other origins](capabilities-and-security.md#frames-and-content-of-other-origins).
- Only the top-level document of a view reaches the bridge, on every backend and under every policy.
  A message that WKWebView reports from a frame is refused, even from a trusted origin.
- The request of a frame document reaches the provider of its scheme as follows:

  | | Windows / WebView2 | macOS / WKWebView | Linux / WebKitGTK 6.0 |
  | --- | --- | --- | --- |
  | `NeoResourceRequest.Kind` | `Document` | `Other` | `Other` |
  | `NeoResourceRequest.IsMainFrame` | `true`, as for the top-level document | `false` | `false`, as for every request |

  Tell the document of a frame from the top-level document by its URI, such as by serving them from
  different schemes.
- Linux custom schemes support secure and CORS flags but not authority, per-origin CORS, or service
  workers. WKWebView also does not support service workers for application-defined schemes.
- `TrustEntireView` is unsafe for content that can navigate remotely or load uncontrolled frames,
  scripts, or mutable assets. Keep bridge access default-denied or use exact trusted origins where
  the backend supports them. See the [security review](security-review.md).

## Runtime and lifecycle constraints

- NeoAstra does not bundle WebView2, WKWebView, WebKitGTK, GTK, or a .NET runtime. Missing or
  incompatible platform libraries can prevent the native library or browser backend from loading;
  install the dependencies described in [platform support](platform-support.md). The exception of a
  failed load names each path tried, the loader error, and the fix; see
  [troubleshooting](platform-support.md#troubleshooting).
- Application and browser operations begin on the platform UI thread. An attached host must continue
  pumping that thread through asynchronous disposal; NeoAstra will not tear down COM, Cocoa, or GTK
  objects on the wrong thread after the host loop has stopped.
- Generic Host's dedicated UI-thread path has focused Windows test coverage, not macOS/AppKit
  main-thread or Linux qualification. Use explicit native-main-loop ownership where that hosted path
  has not been qualified. See [lifecycle and hosting](application-lifecycle-and-hosting.md).
- RPC channel cancellation is cooperative. A noncooperative iterator retains its service and can
  keep teardown pending after its warning; a blocked transport callback can also delay shutdown.
  Frontend channel acknowledgements mean buffer admission, not application consumption. Bounded
  overflow requires application resynchronization; it is not a durable event log.
- Linux requires a working X11 or Wayland display. A headless build, native unit test, or NativeAOT
  publish does not prove that a WebKitGTK view can be created.
- Linux tray items use the Freedesktop StatusNotifierItem protocol. KDE Plasma provides a watcher;
  GNOME generally requires an AppIndicator-compatible shell extension. NeoAstra can export and later
  register the item, but cannot make a shell display tray UI when no watcher is installed.
- Browser-engine versions and policies are controlled by the operating system or installed runtime,
  so optional behavior can differ between otherwise supported machines. Capability checks remain
  required.

## Portable behavior is intentionally bounded

NeoAstra does not provide portable arbitrary HTTP/HTTPS subresource replacement, Chrome DevTools
Protocol support, offscreen rendering, mobile support, a DOM API, release-qualified automatic updates, or a general
native widget framework. Deterministic portable bundles and inspectable installer inputs exist, but installers and the
experimental updater remain unavailable as qualified release claims until artifact-specific target-host CI passes.
Native menus, tray icons, and notifications are optional desktop-plugin services rather than core browser features.
