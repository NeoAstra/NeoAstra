# Capabilities and security

NeoAstra trusts registered application RPC in a controlled local application view by default. Ordinary app methods and events therefore need no permission ID or capability file. Transport admission, immutable backend-created session identity, navigation policy, CSP, payload limits, and remote-content isolation still apply before application code runs. Remote content is never made trusted by this default.

Explicit capabilities are an opt-in boundary for restricted views, plugin/native services, argument scopes, or applications that want operations reviewed individually. Set a bounded `Permission` on each operation in that boundary and configure an authorization service; a permission-bearing operation remains fail-closed if the service is absent.

A restrictive manifest alone does not hide permissionless application methods registered on the same
RPC host. For a restricted trusted view, register only its intended operations on a separate host or
make every operation in the restricted surface explicitly permissioned. Active untrusted previews
should have no bridge at all. Do not bind a preview to the main application's unrestricted registry.
Capability checks also do not establish application project/session ownership; validate that in the
backend for every command, read, subscription, and approval response.

## Permission catalog and capability file

Applications that use an explicit boundary build a `NeoPermissionCatalog` from `NeoPermissionDeclaration` records. A declaration binds a versioned, colon-separated ID to command/event names, risk, scope family, platform availability, timeout, concurrency, redaction, and documentation. Plugin catalogs are registered explicitly with an ID and compatibility range. Their permissions and permission sets become discoverable, but **grant nothing** until the application capability file names them. Application-owned RPC without a permission declaration is not added to this catalog.

Catalog and capability files are each limited to 1 MiB by the resolver tool. Catalog parsing uses depth and structural-node bounds, rejects duplicate JSON properties recursively, and caps application permissions, plugins, plugin permissions, permission sets, and set entries before expansion. Programmatic catalog builders enforce the same count families so generated or plugin-provided enumerables cannot bypass tool limits.

Capability files use [`neoastra-capabilities-v1.schema.json`](../schemas/neoastra-capabilities-v1.schema.json):

```json
{
  "$schema": "neoastra-capabilities-v1.schema.json",
  "version": 1,
  "capabilities": [{
    "id": "main",
    "views": ["main"],
    "platforms": ["windows", "macos", "linux", "ios", "android"],
    "permissions": ["documents:open"]
  }]
}
```

Selectors are exact by default. A reviewed trailing-prefix view pattern, such as `window-*` for an application that opens one view per window with labels it generates, is accepted only when resolution opts in with `NeoCapabilityResolutionOptions.AllowReviewedViewPatterns = true` (and `--allow-view-patterns` for a Release build with the tool below), in a release as in development. A view label is assigned by the host, never by a page, so a pattern grants its permissions only to views the application itself labeled with that prefix: opt in once it is reviewed that no view of less trusted content gets a label with that prefix. The prefix must have at least three characters before the trailing `*`. Origin selectors are canonical exact `(scheme, IDN host, explicit/default port)` tuples; paths, fragments, wildcards, opaque origins, user information, and renderer claims are rejected. Overlapping capabilities that could union the same permission fail resolution unless the permission explicitly declares a union-safe scope family.

When a manifest is used to restrict only selected views, construct `NeoCapabilityAuthorizationService` with `trustUnconfiguredViews: true`. A view label that has any matching capability record is then governed entirely by that record, while controlled local views absent from the manifest retain the normal trusted-application behavior. The strict constructor remains default-deny for every unlisted view.

Resolve at build/CI time with the source-generated, reflection-free tool:

```sh
dotnet neoastra capabilities resolve \
  --capabilities app.capabilities.json --catalog app.permissions.json \
  --platform windows --configuration Release obj/capabilities.windows.resolved.json
```

Add `--allow-view-patterns` when the capability document uses a reviewed view pattern such as `window-*`; a Debug resolution always accepts them.

`--platform` and the `platforms` selectors accept `windows`, `macos`, `linux`, `ios`, and `android`. A mobile target uses the same rules as the others; `NeoCapabilityPlatform.IOS` and `NeoCapabilityPlatform.Android` identify the host that the native backend of that platform reports. A capability without `platforms` applies to every platform, the mobile ones included. A capability that names platforms resolves to nothing for the others, so a session whose platform no matching capability covers is denied. Name the desktop platforms explicitly in a capability that must not apply to a mobile host.

Resolution strictly rejects unknown fields, versions, schemas, IDs, permission versions, platform combinations, release development grants, unsafe duplicate/union semantics, and malformed scope data. Output is canonical UTF-8 JSON ordered independently of input order, with no timestamps, plus a SHA-256 hash. It intentionally contains canonical exact scope policy (including configured paths) for security review; do not publish it as a diagnostic or place user-specific secrets in capability files. Generate twice and byte-compare in CI. The resolved file is review/audit evidence; runtime authorization uses the corresponding immutable `NeoCapabilityManifest` object, not reparsed renderer data.

Resolve filesystem/process scopes on the target operating system: .NET path parsing is host-platform-specific. The CI matrix runs scoped tests natively on Windows, macOS, and Linux; a simple path-free fixture is additionally cross-resolved for all targets on every runner.

## Trusted invocation context

Create a session with backend-owned metadata:

```csharp
var identity = new NeoRpcSessionIdentity("main", generatedSessionId)
{
    Platform = NeoCapabilityPlatform.Windows,
    SourceOrigin = trustedTopLevelOrigin,
    WholeViewTrust = true,
};
```

`ViewId`, `SessionId`, platform, authenticated top-level source origin, and Linux whole-view trust come only from native/application lifecycle code. A command argument named `origin`, the browser's current URL, redirects, iframe data, or renderer-provided identity never changes this metadata. Navigations must call the trusted `ReceiveAsync(..., trustedOrigin, topLevelDocument)` path; subframes are denied by default. Sessions are invalid after disposal and capabilities cannot be changed by navigation.

Configure `NeoCapabilityAuthorizationService` and the same manifest on `NeoRpcOptions` when using explicit capabilities. Within that boundary, unknown permissions, unmatched view/platform/origin, absent authenticated origin, malformed arguments, scope mismatch, cancellation, rate exhaustion, and resource exhaustion all deny before dispatch. Unknown commands always deny. Denials use stable codes such as `permission_denied`, `scope_denied`, `too_many_requests`, and `cancelled` without leaking policy detail.

### Platform provenance

- **Windows / WebView2:** application integration may attach authenticated top-level source origin from the native navigation/message source. It must not read JavaScript fields or use the mutable current URL as identity.
- **macOS / WKWebView:** use backend-owned top-level frame/source metadata when the integration can prove it. If unavailable, any capability with `origins` denies. WKWebView process/frame provenance is not a sandbox boundary by itself.
- **Linux / WebKitGTK:** authenticated per-message origin is not considered available. Resolution rejects Linux capabilities containing `origins`. Only an explicitly trusted whole view (`WholeViewTrust = true`) can invoke; that trust covers every script of the top-level document of the view, whatever document the view navigates to, so use separate views/processes for differently trusted top-level content. This is an honest limitation, not an origin fallback.

## Frames and content of other origins

Only the top-level document of a view reaches its bridge, on every backend and whatever the `BridgePolicy`: a frame, of any origin, can neither send a message that the host receives nor receive one that the host posts.

- **Windows / WebView2** gives every frame a `chrome.webview` object, but raises the message event of the view for its top-level document only, and posts the messages of the host to that document only.
- **Android / System WebView** injects the transport listener only for matching origins in a `NeoApp` view. The native library also checks the main-frame flag and sender origin.
- **macOS and iOS / WKWebView** give every frame the private message handler and tell the frame of each message: the native library refuses every message that is not of the main frame, before it checks the origin.
- **Linux / WebKitGTK** tells neither the frame nor the origin of a message. The native library registers the private handler in a script world of its own, whose only script is a relay injected into the top-level document; the bootstrap of the page hands each envelope to that relay through an event of its window, which a frame of another origin cannot reach. A frame, or an empty frame that a frame creates, has no handler to post to.

The bootstrap of the transport itself only runs in the top-level document. A frame of the same origin as the page can still reach the objects of the page, as any same-origin document can: give content that is not the application an origin of its own.

An application can show content that it does not trust, such as the view of an extension, in an `<iframe>` of its page, served from another custom scheme by a provider of its own. An environment takes any number of such schemes, each with its own provider:

```csharp
CustomSchemes =
[
    NeoCustomScheme.Application("app", applicationAssets),
    NeoCustomScheme.Create("mcpapp", viewProvider),
    NeoCustomScheme.Create("ui", widgetProvider),
],
```

```html
<iframe src="mcpapp://3f9c2a/view/index.html" sandbox="allow-scripts allow-same-origin allow-forms"></iframe>
```

- Each host of such a scheme is an origin of its own, distinct from the application origin: a different host for each untrusted source keeps them from reaching each other. Without `allow-same-origin` the frame has an opaque origin and no storage.
- The page allows the scheme in its content security policy (`frame-src mcpapp:`), and talks with the frame only through `window.postMessage`, checking `event.source` and `event.origin` of what it receives.
- The provider sets the policy of the frame with the headers of its response: `NeoResourceResponse.FromBytes(bytes, "text/html; charset=utf-8", headers)` with, for example, `Content-Security-Policy`, `Cache-Control: no-store`, and `X-Content-Type-Options: nosniff`. Headers apply on every backend as the headers of an HTTP response.
- The provider of a scheme only receives the requests of that scheme. What a backend tells of a frame document differs: see [known limitations](known-limitations.md#custom-schemes-and-the-managed-bridge). Tell the requests apart by their URI.
- A frame can navigate itself to another address, such as an `https:` page, within the limits of its sandbox and of the `frame-src` of the page. Such a page reaches no more of the bridge than the frame did. A host navigation policy can also refuse the request: see [embedding HTTPS pages](#embedding-https-pages).

### Peer connections of untrusted content

A content security policy closes the routes of a frame to the network, except one: no engine applies its `webrtc` directive, so a frame under `webrtc 'block'` still creates an `RTCPeerConnection`, and reaches the STUN and TURN servers that it names. `NeoBrowserFeatures.PeerConnections = false` turns peer connections off for the whole view, in the engine:

```csharp
var view = await environment.CreateWebViewAsync(
    NeoAstraHost.FillWindow(window),
    new NeoAstraOptions { ViewLabel = "main", BrowserFeatures = new NeoBrowserFeatures { PeerConnections = false } });
if (!view.ArePeerConnectionsOff)
{
    // The engine kept them: do not show here what must not reach the network.
}
```

| Engine | With `PeerConnections = false` |
| --- | --- |
| macOS and iOS / WKWebView | No document of the view has `RTCPeerConnection`, `RTCDataChannel`, or another interface that makes or carries a connection: not a frame of any scheme or sandbox, an `about:blank` document, a document that a script writes, or a worker. A few interfaces that only transform media frames stay (`RTCRtpScriptTransform`, `RTCEncodedAudioFrame`, `RTCEncodedVideoFrame`); they reach nothing without a connection. It is the `PeerConnectionEnabled` preference of WebKit, which is not part of the public interface of WKWebView; a WebKit without it leaves `ArePeerConnectionsOff` at `false`. |
| Linux / WebKitGTK | The same, through the `enable-webrtc` setting. Without `PeerConnections`, its default is the one of the build of WebKitGTK. |
| Windows / WebView2, Android / WebView | Not available. WebView2 and the Android WebView have no setting for peer connections, and Chromium has no command-line switch or feature that removes them: every document keeps them, and `ArePeerConnectionsOff` is `false`. |

- The switch is applied when the view is created, before its first document, and is the one of its view: another view of the same environment keeps its own. A popup view starts with the switch of its opener, and keeps it unless its own `BrowserFeatures` set `PeerConnections`. No engine has a switch for one frame, origin, or scheme.
- Nothing is injected in the page, so a page cannot get the interfaces back from a new frame or a worker.
- `NeoRuntimeInfo.ControlsPeerConnections` (`environment.RuntimeInfo`) tells before a view exists whether the native library is built for an engine with the switch, and `NeoAstra.ArePeerConnectionsOff` whether the engine took it for a view. An application that shows untrusted content checks the second, and on Windows and Android shows that content only if it accepts that it can send out what it reads through a peer connection.
- The main view of a `NeoApp` application (`NeoAppBuilder.BrowserFeatures`) loads its first document whatever the engine answered: keep untrusted content out of that document, and check the view before showing any.
- Capturing a camera or a microphone is not a peer connection, and still asks `PermissionRequested`.

## An isolated view beside the application

A view that shows content the application does not control, such as a browser pane, is placed over the page with
`NeoAstraHost.BoundedInWindow` and `NeoAstra.PlaceOver`. See the [embedded view sample](../samples/NeoAstra.Sample.EmbeddedView/readme.md).

- Give it an **environment of its own with both its own `UserDataRoot` and `IsPrivate`**. Cookies, storage, and the custom schemes of the application then stay apart. Each is needed: before macOS 14 a root is not used, so an environment that is not private shares the default store of the application, and on Windows `IsPrivate` alone is refused beside an environment with other options on the same data folder.
- Never isolate with a profile of the application's environment: it shares that environment's schemes, and on macOS and Linux a profile that is not ephemeral is that environment's store.
- Leave its bridge at `NeoBridgePolicy.Disabled`, the default.
- Decide its permissions, downloads, file choosers, and popups in the host.
- It is a native view above the page: a menu, tooltip, dialog, or drag preview of the page that overlaps it is drawn behind it. A host can show a picture of the page from `CaptureAsync` meanwhile. On Windows, capture before hiding the view.

## Script bindings of isolated worlds

A script of the host can run in an isolated world with a binding that only that world reaches, for content that the
application does not control, such as a toolbar over any page. The page and the world share the document but not their
globals: the page sees neither the binding nor the script, and cannot post through it.

```csharp
if (environment.GetCapability(NeoCapability.ScriptWorldChannel).IsSupported)
{
    var toolbar = await view.AddScriptAsync(source, new NeoScriptOptions
    {
        IsolatedWorld = true,
        WorldName = "example.toolbar",
        BindingName = "exampleToolbar",
        MainFrameOnly = true,
        InjectAtDocumentEnd = true,
    });
    // The script posts first in each document; the host answers it there.
    toolbar.MessageReceived += async (_, message) =>
    {
        if (Handle(message.Message, message.Origin)) await toolbar.PostMessageAsync("sent");
    };
}
```

The script finds `exampleToolbar` as a global of its world, with `postMessage(string)`, `onmessage`, and
`addEventListener("message", ...)`. What it posts raises `MessageReceived` of the `NeoUserScript`, never
`NeoAstra.MessageReceived`, and names the world and the binding that the native library registered for the script, not
anything that the message says. `PostMessageAsync` delivers a string as the data of a `message` event, never as script.
Disposing the script removes the binding, also from a document that is still shown: the object stays in that document, but
nothing it posts reaches the host, and nothing the host posts reaches it. A script added later with the same world and
binding gets its object from the next document.

- A binding needs `IsolatedWorld`, a `WorldName`, and `MainFrameOnly`: only the main frame posts through it, and a world of a
  view has one script with a given binding at a time. The bridge policy of the view does not apply to it.
- The world shares the DOM of the page: an event that the page dispatches has `isTrusted` set to `false`, and a click of the
  user `true`. The page can still restyle or cover the elements of the world, and what the script reports of the document
  comes from the page.
- A message of the previous document can arrive around a navigation; `Origin` is the origin of the document that posted it.

| Backend | Script bindings of isolated worlds |
| --- | --- |
| macOS / WKWebView | Available from macOS 11, with a content world (`WKContentWorld`) of each name |
| iOS / WKWebView | Available |
| Android / System WebView | Available where the WebView reports `JS_INJECTION_IN_FRAME_AND_WORLD` (AndroidX WebKit 1.16 or later in the application). The host answers a world only through the last message of its main frame in the current document, so the script posts first in each document |
| Windows / WebView2 | Available, through the DevTools protocol of the view: a named world and a binding scoped to it. The host accepts a message only from that world in the top-level frame. A view starts the `Page` and `Runtime` domains with its first such script, and a script that runs at document end runs inside a function, so its top-level `var` and function declarations are not globals of the world |
| Linux / WebKitGTK | Available, with a script world of each name and a message handler registered in that world only. WebKitGTK does not tell the frame of a message, so the script is injected into the top-level frame only, and a world with a binding takes no script that runs in all frames, nor a world with such a script a binding: `AddScriptAsync` fails with `NotSupportedException`, since a script of that world in a frame could post through the handler |

Where the capability is not supported, `AddScriptAsync` with a `BindingName`, or with `IsolatedWorld`, fails with
`NotSupportedException`: the script never runs in the page instead.

## Scope families

Scopes are immutable normalized records. Unknown fields fail validation. Runtime matching parses bounded typed command arguments and never consults ambient process state.

| Family | Required policy | Runtime invariants |
| --- | --- | --- |
| Filesystem | absolute roots with opaque tokens; operations; symlink policy | fully qualified canonical paths, boundary-safe containment, traversal rejection; final symlink/reparse protection must also be enforced at OS handle open |
| URL opener | `http`/`https`, canonical hosts, ports, path prefixes | absolute hierarchical URL; user-info/fragment rejected; exact host (no substring/wildcard) |
| Process | absolute executable, exact argument vector, optional exact working directory and environment-name allowlist | no PATH lookup, shell, argument concatenation, inherited working directory, or undeclared environment variables |
| Clipboard | format and operation allowlists | exact normalized enum values |
| Notifications | app identity, categories, payload bound, persistence, urgency | bounded payload and exact category/urgency |
| Dialogs | kinds, approved initial-location tokens, extensions | no arbitrary renderer-selected initial path |
| Network | URL restrictions plus methods, headers, redirect policy, request/response byte limits | exact method/header set; redirect and size policy remain native-side responsibilities |
| Persistence | identities, grant kinds, maximum duration | explicit identity/kind and bounded duration; no ambient browser persistence grant |

Path canonicalization is platform-sensitive. Windows comparisons are ordinal-ignore-case and reject device/UNC roots; macOS/Linux comparisons are ordinal. Normalization is lexical; secure filesystem implementations must additionally open handles without following disallowed links and verify final handles beneath approved roots to avoid TOCTOU races.

## Profiles and release validation

`ProductionLocalApp` is the default: no development server, no view patterns unless explicitly allowed, no detailed renderer errors, and release-safe capability resolution. The conventional `NeoApp` host also allows only the exact `app://neoastra` origin, including its local routes, and denies unexpected new windows. `DevelopmentLocalApp` requires `Release = false` and an explicit loopback HTTP(S) origin; `NeoApp` accepts only the exact configured `127.0.0.1` or `::1` origin and port. Development mode must never be selected by renderer input. Release validation rejects development-only grants, view patterns that were not explicitly allowed, development origins, and detailed error output.

Profiles expose resolved navigation, popup, DevTools, asset, bridge, and error posture. `NeoApp` applies the conventional local-app navigation and popup policy, but applications using the low-level API must install equivalent handlers themselves. Applications must also apply CSP when serving assets. Trusted RPC assumes that this controlled-content boundary is intact; capability policy is not a browser sandbox and cannot protect a privileged command from script already executing in the same trusted document.

## Embedding HTTPS pages

A page of a `NeoApp` shows a web page of another origin in an `<iframe>`, such as a video player or a map, only when the application lists that origin: call `AllowFrameOrigins("https://www.youtube-nocookie.com")` once on the builder, and allow the same origin in the `frame-src` directive of the content security policy of the page. Use 1 to 128 distinct HTTPS origins without credentials, paths, queries, fragments or wildcards. A single trailing slash is optional. Matching uses the IDN host and effective port, so case and an explicit `:443` make no difference, but a trailing dot does; the path, the query and the length of an address play no part.

By default, `NeoApp` cancels reported subframe navigations away from the application origin. The list admits additional **subframe targets** only. It does not change bridge trust or top-level navigation. Keep a restrictive CSP: the host checks only requests the engine reports, not the contents, nested frame policies, subresources, cookies, storage or service workers of a remote site.

A packaged application also serves its own documents with a second content security policy, `frame-src 'self'` followed by the listed origins, with or without the call. A browser applies every policy of a response, so this one can only restrict what the policy of the project allows, and the engine enforces it for the frames of those documents on every platform, redirects included. It is what limits the frames on Android. It has two limits: a development server serves the documents without it, and it does not reach the frames that an embedded page opens inside itself. An IPv6 literal cannot be written in a content security policy, so `AllowFrameOrigins` refuses an origin with one.

| Engine | What the host can check |
| --- | --- |
| Windows / WebView2 | Frame loads, script navigations and redirects reach `NavigationRequested` with `IsMainFrame` false. Each target is checked separately. |
| macOS and iOS / WKWebView | The navigation delegate checks the target frame of each reported action, including redirect actions. There is no independent check of the final response URL. |
| Linux / WebKitGTK | WebKitGTK tells the frame of a navigation with its response, not when it asks about the navigation. `NeoApp` answers a listed origin with `AllowSubframe`: the request is sent in any frame, and the view refuses the response as the document of the main frame, so a listed page never becomes the top-level document of a view with whole-view trust. The error page of such a request that failed is refused too. The server of a listed origin therefore sees the request of a top-level navigation that is then refused. A link that the user activates opens in the system browser when the external-link policy has its address, also from inside a frame; any other navigation of the main frame to a listed origin, such as a form or a script that runs on a click, opens nothing. |
| Android / System WebView | The WebView does not ask the host about the HTTP(S) navigations of a subframe, redirects included, and does not tell such a request apart from another request of the frame. The host cannot check them: the `frame-src` policy that the packaged application adds is what limits them. |

Sandbox third-party frames. Omit top navigation, popups, downloads and modals unless needed. A frame that targets the top window can request an application URL, and a user-initiated top navigation or popup can reach the external-link policy. Neither policy authenticates the initiating frame. Check both source and origin before acting on `postMessage`; never forward arbitrary messages to RPC.

- **Files.** Windows and iOS show their own pickers. Android, macOS and Linux ask the host, which cancels by default. `UseSystemFileChooser()` enables Android's picker (or camera for image capture); on macOS and Linux the default answer cancels. `OnFileChooser` has no requesting origin. A file selected by a handler can go to an embedded page: never return local paths automatically.
- **Permissions.** `NeoApp` denies browser permission requests unless configured with `AllowPermissions` or `OnPermissionRequest` and the reported origin matches the application or development server. Do not delegate capture to embedded pages: WebKitGTK reports the top document for capture. See [permission requests and capture](known-limitations.md#permission-requests-and-capture).

## Links that open outside the web view

External navigation in `NeoApp` is blocked unless the application calls `OpenExternalLinksInSystemBrowser` with exact HTTP(S) origins, or says that its content links anywhere with `OpenAnyWebLinkInSystemBrowser()`, which is `OpenExternalLinksInSystemBrowser(NeoUrlScope.AnyWebAddress)`. That scope accepts an absolute HTTP or HTTPS address with a host, without credentials, without a control or white-space character, and of at most 4096 characters; it is the validation an application would otherwise write itself, and it says nothing about where an address leads. The native navigation and new-window handlers compare parsed scheme, host, and port components against the origins, or check the address against that scope, require a user action, cancel the WebView navigation, and then open matching links in the system browser. Renderer JavaScript is not the policy boundary. Credentials, non-HTTP(S) schemes, requests that the engine does not attribute to the user, and requests identified as subframe navigations are not forwarded to an OS opener.

A view asks its host about a link in one of two requests: `NavigationRequested` when the link would replace a document of the view, and `NewWindowRequested` when it asks for a new window, as a link with `target="_blank"` or `window.open` does. Either can be answered with `OpenExternal`. Both carry `IsUserInitiated`, which is what "a user action" means above, and `IsLinkActivation`. The browser engines do not tell the same, so the two values are separate:

| What happened | Windows / WebView2 | macOS / WKWebView | Linux / WebKitGTK 6.0 |
| --- | --- | --- | --- |
| The user clicks a link, or presses Enter on it | User-initiated | User-initiated; link activation | User-initiated; link activation |
| A script navigates or opens a window while it handles a click or a key press (`location.href`, `window.open`, `click()` on a link, `submit()` on a form) | User-initiated, also from a timer for about five seconds after the click | Not user-initiated; link activation for `click()` on a link | User-initiated; link activation for `click()` on a link |
| A script does the same on its own, from a timer or while the page loads | Not user-initiated | Not user-initiated; link activation for `click()` on a link | Not user-initiated; link activation for `click()` on a link |
| A script that the host runs with `EvaluateScriptAsync` does the same, or the page does after such a script | User-initiated, for about five seconds after the script | Not user-initiated; link activation for `click()` on a link | Not run |
| The server redirects a navigation that was user-initiated | Not user-initiated | Reported like the navigation it redirects | Not user-initiated |
| `IsLinkActivation` | `null`: not reported | Reported | Reported |

The macOS column was observed on macOS 26, and the Windows column on Windows 11 with the WebView2 Runtime 154, where the clicks and the key presses were sent to the view as input. The Linux column is what WebKitGTK documents for the values NeoAstra passes on; it has not been run.

- **Windows.** `IsUserInitiated` is the `IsUserInitiated` of WebView2 for a request that is not a redirect: the user gesture of the engine. WebView2 does not tell that a request comes from a link. Three things are wider than a click on a link there:
  - The gesture outlives the click. A timer that a click handler starts navigates as the user one second later, and no longer seven seconds later.
  - A script that the host runs with `EvaluateScriptAsync` counts as an action of the user, whatever the script does: for about five seconds a navigation or a new window that the page asks for by itself is user-initiated. `PostMessageAsync` does not count as one. An application that evaluates scripts in a view whose content it does not control cannot take `IsUserInitiated` for a click of its user on Windows.
  - A navigation that the host starts with `NavigateAsync` is user-initiated.

- **Linux.** `IsUserInitiated` is the user gesture that WebKitGTK reports (`webkit_navigation_action_is_user_gesture`) for a request that is not a redirect, and `IsLinkActivation` is its navigation type.
- **macOS.** The public interface of WKWebView has no user-gesture flag. `IsUserInitiated` is `true` only when a link was activated with a trusted click or key press, which WKWebView tells by the mouse button of the request: a link that a script clicks comes without one. It is therefore the strictest of the three, and a page that opens its links with `window.open` or `location.href` from a click handler does not pass for user-initiated on macOS; use a link (`<a href>`) for an address that should open outside the view. WKWebView does not tell the redirect of a clicked link from the link either.
- **iOS.** WKWebView has neither a user-gesture flag nor a mouse button there. `IsUserInitiated` is `true` only for an activated link that comes within a second after the user touched the view, as a tapped link does; `IsLinkActivation` is reported. A link that a script clicks on its own later, one that a hardware keyboard activates, and a navigation that a script starts are not user-initiated, while a script that clicks a link within that second passes for the tap.
- **Android.** `IsUserInitiated` is the gesture that the WebView reports for the request (`WebResourceRequest.hasGesture`); the WebView does not tell that a request comes from a link, so `IsLinkActivation` is `null`.

An application that decides for itself and wants every activated link, whoever activated it, reads `IsLinkActivation` where it is not `null`. That is a weaker test: a script can click a link.

A navigation request also carries its `Kind`: a new document, a reload, or an entry of the history, and `Unknown` where the engine does not tell. The address does not tell a history navigation from a reload, so a host that refuses to go back to a document decides by the kind. A view whose `NeoBrowserFeatures.HistoryNavigation` is `false`, which `NeoBrowserFeatures.ApplicationShell()` selects, refuses every history navigation itself and does not raise the request; see [history navigation](chromeless-windows.md#history-navigation). `NeoApp` navigates its view once, to the document of the application, so its history holds no earlier document to go back to; an application that moves between several documents of its origin keeps the history navigation of the engine unless `NeoAppBuilder.BrowserFeatures` turns it off.

A navigation that a handler refuses, with `Cancel` or with `OpenExternal`, is not requested by the view. WebView2 would request it: it starts the request of a navigation while it asks its host about the navigation, and drops the response when the host refuses, so a link that works once would be used up before the system browser asked for it, and the server would see the application before the browser. NeoAstra answers that request itself on Windows, with an empty response, and the address leaves the machine only when the system opens it. WebView2 may still connect to the server of a link while the pointer is pressed on it, without sending a request. A new-window request has no request of its own on any platform.

`OpenExternal` leaves the view where it is and hands the requested address to the system, which opens it in the default browser. The native library checks the address a second time, behind the policy of the host: it hands over only an absolute `http` or `https` address with a host, without credentials, and without a control or white-space character. Anything else, such as `mailto:`, `file:`, or the scheme of another application, is not opened whatever the handler decided, because the system could start a program for it instead of showing a page. Use `NeoExternalOpener` for the other intents an application has.

The view then raises `ExternalOpenCompleted`, on the UI thread, with the address and what became of it:

| `NeoExternalOpenStatus` | Meaning |
| --- | --- |
| `Opened` | The system took the address. It does not say that a page was shown. |
| `Refused` | The address is not a web address, and the system was not asked. |
| `Failed` | The system did not open the address, for example because no application handles web addresses. `NativeCode` is the error of `ShellExecute` on Windows and of GLib on Linux, and zero on macOS, where the system gives none. |

On Windows the address is handed over as WebView2 wrote it: the host of an internationalized address in its ASCII form, and the other characters outside ASCII as percent escapes. `ShellExecute` took an address of 32,000 characters, and the default browser requested all of it.

```csharp
view.ExternalOpenCompleted += (_, outcome) =>
{
    if (outcome.Status != NeoExternalOpenStatus.Opened) ShowLinkCouldNotBeOpened(outcome.Uri);
};
```

A `NeoApp` application registers the same callback with `NeoAppBuilder.OnExternalLinkOpenCompleted`.

The check and the event are the work of the native library. `NeoEnvironment.RuntimeInfo.ChecksExternalOpen` is `false` for a library from before them, which hands any address to the system and reports nothing: a handler that may run with one validates the address itself, with `NeoUrlScope.AnyWebAddress.TryAuthorize` for example, before it answers `OpenExternal`.

## Abuse controls and diagnostics

`NeoRpcOptions` bounds payload, parse depth, request-ID retention, global/session/command concurrency (`DefaultCommandMaximumConcurrency` for commands without their own limit), an optional token-bucket request rate/burst (off by default: see the [default limits](rpc-and-bindings.md#default-limits) of a trusted desktop application) and its abuse closure threshold, resources, resource bytes, channels, channel buffers, and default/permission timeouts. Counters are synchronized; reservations are released in `finally`; cancellation/disposal races yield one terminal response and reclaim resources. Policy exhaustion returns stable retryable errors, and flooding over a configured rate for `AbuseClosureThreshold` seconds in a row closes the session; a single burst never does.

Session and host disposal are idempotent shared operations: every concurrent caller awaits the same teardown task. Abuse-triggered closure also awaits that operation, so resource and scoped-service cleanup cannot be observed as complete early by another disposer.

`INeoCapabilityDiagnosticSink` receives structured allow/deny events containing timestamp, view label, a bounded document-session suffix, operation, permission, stable decision code, origin-presence/trust flags, platform, and correlation ID. It does not receive renderer arguments, scope values, URLs, paths, or response bodies. Labels, permission/operation names, correlation IDs, and the session suffix are still operational identifiers—not anonymized data—so applications must avoid secrets in identifiers and apply retention/access controls. `GetDiagnosticSnapshot()` exposes bounded counts, manifest hash/profile, and grant count summaries; capability IDs are included but exact scope values are not.

See [the threat model](security-threat-model.md) for trust boundaries and review its deployment checklist before enabling renderer authority.
