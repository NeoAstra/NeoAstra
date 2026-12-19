# Application lifecycle, launch routing, and hosting

NeoAstra uses a versioned `NEOASTRA_DECISION_WINDOW_CLOSE` decision for window close. User and programmatic requests default to **cancel** after 30 seconds; repeated requests coalesce while one decision is pending. Windows `WM_QUERYENDSESSION` is reported separately as a non-cancelable best-effort lifecycle event and is never blocked for asynchronous work. macOS window close and GTK delete events are deferred without blocking their UI thread. An approved managed quit uses the internal `neoastra_window_force_close` path only after application and window policy has completed. That function is backend API, is absent from browser transport/RPC, and should not be used for ordinary close.

## Lifecycle policy in the simple host

`NeoAppBuilder.ConfigureMainWindow` provides one synchronous, backend-only configuration callback.
It runs on the native UI thread after `application.MainWindow` is assigned, while the window is
hidden, before RPC/browser creation or navigation. Register existing close/quit/launch handlers or
set window properties here without rebuilding the secure host. For example, with an application-owned
`editor` that implements saving and launch handling:

```csharp
app.ConfigureMainWindow((application, window) =>
{
    window.CloseRequested += async request =>
    {
        if (request.CanCancel && !await editor.ConfirmAndSaveAsync(request.DeadlineToken))
            request.Cancel();
    };
    application.LaunchReceived += editor.HandleLaunchAsync;
});
```

The configuration callback itself must not be `async void` or block the UI loop; asynchronous work
belongs in the typed lifecycle handlers. Duplicate/null registration fails early. A callback exception
fails startup, closes application-owned native windows through normal application teardown, and
propagates from `NeoApp.Run`. Bridge, capability, and navigation policies remain unchanged.
For custom application options, single-instance acquisition before window creation, multiple views,
or independently owned backend services, use explicit `NeoApplication` composition instead.

## Browser permissions in the simple host

The main view of a `NeoApp` application denies every browser permission request, as a view without a `PermissionRequested`
handler does, so `navigator.mediaDevices.getUserMedia` fails with `NotAllowedError`. An application whose documents record
voice notes or take pictures names the permissions they may use:

```csharp
app.AllowPermissions(NeoPermissionKind.Microphone, NeoPermissionKind.Camera);
```

Each such request is allowed for that request only. An application that decides at the time of the request registers its own
answer instead, such as one that allows the microphone only while a setting of the application is on:

```csharp
app.OnPermissionRequest(request => ValueTask.FromResult(
    request.Kind == NeoPermissionKind.Microphone && settings.DictationEnabled
        ? NeoPermissionDecision.AllowOnce
        : NeoPermissionDecision.DenyOnce));
```

Either way, only a request whose reported origin matches `app://neoastra` or the development server of `dotnet neoastra dev`
reaches the handler. A missing or different origin is denied. WebKitGTK reports the top document's origin for capture;
do not delegate capture to [embedded pages](capabilities-and-security.md#embedding-https-pages).
No answer is kept in the profile of the view, not even one that asks to
persist: a later version of the application that answers otherwise is asked, and an application that remembers a choice of
its user keeps it in its own settings. The answer decides the requests that the engine makes, and WKWebView and WebKitGTK may
let a document use a device again without asking: a setting turned off stops the capture of the next documents, not that of
a document that has it. `NeoPermissionDecision.Default` leaves a request to the engine: WebView2 shows its prompt, WebKit on
macOS and iOS asks the user, and Android grants it once the application holds the runtime permission. The system still
applies its own rules to a camera or a microphone: the
privacy settings of Windows, the `NSMicrophoneUsageDescription` or `NSCameraUsageDescription` of the application on macOS and
iOS, and on Android the `android.permission.RECORD_AUDIO` or `android.permission.CAMERA` that the manifest declares, which
NeoAstra asks the user for when the application does not hold it yet.

## The simple host on iOS and Android (preview)

iOS and Android own the run loop of their main thread, so a mobile application calls `NeoApp.AttachAsync` instead of
`NeoApp.Run`: on the main thread once a window scene is connected on iOS, or in `OnCreate` of an activity on Android. The first
call attaches NeoAstra to the run loop of the platform, runs the configuration, and shows the main window, a window of NeoAstra
that fills the scene or the activity; the application reports itself ready then. A later call, such as for a new activity after
back closed the previous window, shows the same application in a new main window and does not run the configuration again,
while `ConfigureMainWindow` runs for each main window. The application, its RPC host, and its browser environment live as long
as the process; a closed main window releases only its own view.

```csharp
await NeoApp.AttachAsync(app =>
{
    app.Title = "NeoAstra Hello";
    app.UseRpc(rpc => rpc.AddGreetingService(new GreetingService()));
});
```

A `NeoApp` application reaches the desktop services and the plugins through `UsePlugins` and `UseCapabilities`. `UsePlugins`
adds the plugins on the UI thread with the application, whose dispatcher their services take, before the generated `UseRpc`
callback registers their renderer handlers, and starts them once the RPC host is built, so that the tap of a notification that
launched the application reaches handlers that already listen; they stop with the application. `UseCapabilities` takes the
capability document that grants the page the permissions of the contract and of the plugins, with their scopes, resolved for the
platform that runs it; it replaces `GrantMainView`, which grants only unscoped permissions of the contract. The RPC host of a `NeoApp` application takes only requests that name the contract hash of its generated bindings, the commands of the plugins included, so a page passes `neoRpcContractHash` of its generated module as the `contractHash` of the call options, for example in an adapter that it gives `createDesktopClient`.

```csharp
NeoDesktopServices? desktop = null;
INeoPush? push = null;
await NeoApp.AttachAsync(app =>
{
    app.UsePlugins((application, plugins) =>
    {
        desktop = NeoDesktopServices.CreateSystem("com.example.notes", "Notes", "1.0", dataDirectory,
            ["https://example.com"], [dataDirectory], [dataDirectory], [NeoOpenFileIntent.TextDocument], application.Dispatcher);
        push = NeoPush.CreateSystem(desktop.Notifications, application.Dispatcher);
        plugins.AddNeoAstraDesktop(desktop).AddNeoAstraPush(push);
    });
    app.UseCapabilities(capabilitiesJson);
    app.UseRpc(rpc =>
    {
        rpc.AddNeoAstraDesktopHandlers(desktop!, new NeoDesktopRendererOptions());
        rpc.AddNeoAstraPushHandlers(push!);
    });
});
```

## Managed ordering

`NeoApplication.State` transitions through `Created`, `Starting`, `Ready`, `QuitRequested`, `ClosingWindows`, `Stopping`, and `Stopped`. `Run` enters `Ready` after its startup callback; attached hosts call `NotifyReady`. State changes and launch delivery are serialized by the application dispatcher.

`NeoWindow.CloseRequested` handlers run in registration order. `Cancel()` by any handler cancels an ordinary close; exceptions, renderer loss, and deadline expiration also cancel. The legacy synchronous `Closing` event runs first and now has an effective `Cancel` value. `NeoQuitRequest.CanCancel` and `Deadline` describe the particular request: normal AppKit termination is cancelable and deferred, while Windows' query notification is non-cancelable because Windows cannot wait for asynchronous policy. Final/forced phases ignore cancellation.

## Automated processes

A program that starts and stops the application, such as a bot that restarts it after an update, has no person to answer a prompt. Set the `NEOASTRA_AUTOMATED` environment variable to any value other than empty, `0` or `false`, or pass `--automated` on the command line, and `NeoApplication.IsAutomated` is true. `NeoApplicationOptions.Automated` reads the same signals by default and can be set explicitly.

While the application is automated, a window close that would report `NeoWindowCloseReason.User` (the window chrome) or `NeoWindowCloseReason.ApplicationQuit` (an approved quit) reports `NeoWindowCloseReason.Automated` instead. `Owner`, `SessionEnd`, `System` and `Programmatic` are unchanged, and `CanCancel` keeps its value: the application decides what a graceful stop means, such as skipping the unsaved-work prompt and waiting for running work to end.

```csharp
window.CloseRequested += async request =>
{
    if (request.Reason == NeoWindowCloseReason.Automated)
    {
        await editor.SaveAsync(request.DeadlineToken); // no prompt
        return;
    }
    if (request.CanCancel && !await editor.ConfirmAndSaveAsync(request.DeadlineToken))
        request.Cancel();
};
```

`Automated` exists only in managed code; the native close reasons are unchanged. The renderer receives it as `"Automated"` in `DesktopWindowCloseReason`.

`RequestQuitAsync` coalesces reentrant/concurrent callers. `BeforeQuit` runs first. Windows are snapshotted child-before-owner and then either:

- preflighted completely before any destruction (the default), or
- negotiated and closed one at a time, where already closed windows remain closed if a later window cancels.

No new window is accepted once quit negotiation starts. A canceled normal negotiation returns to `Ready`. Approved windows are closed according to the selected preflight/partial policy; quit then raises `Stopping`, revokes bound RPC document sessions/capabilities, coordinates hosted-service stop, and exits. `ForceShutdown` is an urgent backend escape hatch. It is not renderer-accessible.

Directly closing an owner snapshots its current descendant tree, preflights that snapshot child-first, rejects descendants created under that tree during negotiation, and, only after every request is approved, explicitly closes descendants child-before-owner. This does not depend on incidental native owner-destruction behavior.

The native application's window registry is non-owning. Releasing a window's final reference removes
it from lookup and window counts before destruction, including when a worker-thread release queues
platform teardown on the UI thread. Application shutdown also unregisters windows whose handles are
still retained; retaining a handle does not keep its platform window available after shutdown.

## Windows and their views

An application with several windows names them. `NeoWindowOptions.Label` gives a window an application-unique label when it is
created; it never changes, a second open window cannot take it, and a window that closed gives it back.
`NeoApplication.TryGetWindow(label, out window)` finds an open window by its label, and `NeoWindow.Id` is a stable number. A view
has its own label, `NeoAstraOptions.ViewLabel`, which RPC and capabilities also go by.

`NeoAstra.Window` leads from a view to the window that hosts it, for example from the `TargetView` of a page drag dropped on
another window (see [drag and drop](desktop-services.md)); it is `null` for a view created in a native parent of the application.

`NeoApplication.GetDisplays()` tells the displays in the units of `NeoWindow.Position`, `NeoWindow.Display` the display of a
window, and `NeoWindow.Bounds` and `NeoWindow.MoveToDisplay` put a window on a display; `NeoApplication.GetWindowAt` finds the
window at a point. See [displays and window placement](displays-and-window-placement.md).

`NeoWindow.Title` changes the title of a window at any time, and a page with the `window:management` permission changes the title
of its own window with `desktop.window.setTitle`. Keep it meaningful in a [chromeless window](chromeless-windows.md) as well: the
title bar does not show it, but the system does, in the taskbar, the window switcher, and to assistive technology.

## Reentrant native callbacks

Event handlers may unsubscribe and dispose their view or window synchronously. Native event delivery
and the surrounding platform operation retain their owners until callback bookkeeping and any
post-event work have finished. This also applies to application launch delivery and download events;
a download's view is otherwise a non-owning reference. Explicit application detach can still destroy
platform resources immediately, so operations that resume after a callback revalidate those resources.

Native event strings are immutable snapshots valid until that callback returns, even when a nested
navigation or title event changes the view. Event handles remain borrowed: retain a decision or
download explicitly if it must outlive delivery. A deferred download remains requested until its
destination policy accepts it; canceling or disposing its view settles the pending destination without
publishing a premature started event.

## Launch events and single instance

`NeoLaunchEvent` is immutable and bounded: at most 256 arguments/files/URLs, 4 KiB per value, 32 metadata entries, and no environment block. Paths must be absolute and URLs must be absolute non-file URIs. Initial process activation is queued once by managed core. macOS reopen/open-file/open-URL and Windows session end enter the same queue. Linux desktop activation varies by launcher and is normally supplied by the single-instance endpoint. Before `Ready`, at most `MaximumPendingLaunchEvents` (128 by default) are retained. Overflow returns `false`, raises `LaunchQueueOverflow`, and is never silent. Ready delivery is one event at a time in monotonic `Order`.

`NeoSingleInstance` derives an opaque endpoint from an explicit application identifier, OS user identity, and Windows session. It uses an OS-abandonable named mutex whose ownership remains on one dedicated thread plus a non-network `NamedPipe` restricted with `CurrentUserOnly`. On macOS and Linux the mutex is shared by all the user's terminal and desktop sessions, and the pipe is a socket at `/tmp/<endpoint>`: it does not depend on `TMPDIR` and stays within the length of a socket path. Envelopes use an explicit version and request identity, a four-byte bounded frame, strict known fields, validated paths/URIs/counts, and a deterministic one-byte acknowledgement. The primary retains a bounded replay table so retry after a lost acknowledgement returns the original result without enqueueing twice. Explicit rejection is not retried; only transport unreachability is eligible for the bounded retry policy. Envelopes cannot encode environment data or capability grants. A stale mutex is recovered by the OS, and an unreachable primary never causes a competing normal instance to start silently.

Elevated and unelevated Windows processes may be separated by pipe ACL/integrity policy even for one user. Sandboxed macOS/Linux apps may require platform container/app-group routing supplied by a future plugin; core does not weaken the local-user boundary to cross a sandbox.

## Optional Generic Host package

The `NeoAstra.Hosting` namespace is included in `NeoAstra.dll`, which depends on `NeoAstra.Core` and `Microsoft.Extensions.Hosting.Abstractions`. Registration is static and NativeAOT-safe:

```csharp
Host.CreateApplicationBuilder(args)
    .UseNeoAstra(options => options.Application.ApplicationName = "Editor")
    .Services.AddNeoAstraRpc(builder => GeneratedRpcRegistration.Register(builder))
    .AddNeoAstraApplication<EditorApplication>();
```

Configuration under `NeoAstra` binds before the native UI thread starts. `NeoHostedService` starts the native loop, makes `INeoUiDispatcher` available, invokes `INeoHostedApplication.StartAsync` on that dispatcher, and only publishes host readiness after successful startup. Startup code may therefore await injected services that dispatch UI work without waiting on its own completion. Dispatchability is not application readiness: launch delivery and `Ready` still wait for the startup callback. Native-creation failures complete pending dispatcher and startup waits with the failure; startup failure or cancellation does not publish successful host readiness, even when the callback returns normally after handling cancellation. Callers that manage `IHost.StartAsync` directly must still stop/dispose their host after failed or canceled startup.

Services must use injectable `INeoUiDispatcher`; hosted services do not otherwise run on the UI thread. Startup callbacks must observe their cancellation token, preserve the UI context when accessing native objects after an await, and avoid blocking the native loop. Native categories are sent through `ILoggerFactory` without adding a provider. `NeoViewScopeFactory`, `NeoDocumentSessionScopeFactory`, and `NeoInvocationScopeFactory` make scope ownership explicit; callers dispose each returned `AsyncServiceScope` at the named boundary.

Host `ApplicationStopping` requests normal NeoAstra quit. A stop recorded before the native application exists is replayed when it becomes dispatchable; an already-completed host stop instead requests urgent shutdown. NeoAstra `Stopping` calls `StopApplication` exactly once. Native teardown then waits, within the configured quit deadline, for the host's authoritative `ApplicationStopped` signal, which is raised only after the host has invoked all hosted-service stop methods regardless of their registration position. The NeoAstra hosted service therefore does not block reverse-order service traversal in its own `StopAsync`. On the stopped signal, a canceled quit is escalated to urgent shutdown and the native UI thread is joined with bounded fallback waits. Startup failures remain observable through host startup tasks rather than being rethrown from the host's stopped callback. Unexpected native-loop failures after successful startup emit an `ILogger` error; logging-provider exceptions remain contained. An exit during unfinished startup also completes its pending readiness wait instead of leaving it suspended.

The native hosting tests exercise this path on Windows with staged native assets; unsupported hosts or missing assets are inconclusive, not passing native validation. The Generic Host integration still creates its own UI thread. macOS/AppKit main-thread ownership and Linux startup/shutdown behavior require separate target-host qualification; these Windows checks do not establish those guarantees. Use explicit native-main-loop ownership where the Generic Host path has not been qualified.

## Native dispatch drain

The native UI thread runs queued dispatcher callbacks and ready completions in order, in slices:
one wake-up runs them for about 8 ms (and at least one callback), then returns to the platform
message loop and wakes itself again for the rest. A busy queue, such as many RPC frames posted
to the UI thread, therefore no longer holds back window input, painting, timers, or the next
message of the browser, and Windows does not report the window as not responding. Nothing is
dropped, reordered, or run twice, and an empty queue asks for no further wake-up.

Only one wake-up waits at a time for the whole queue: a Windows dispatch message (or timer), a
GLib idle source, or a block on the main dispatch queue of macOS. On Windows, posted messages are
taken before input and painting, so when input, painting, or a timer waits at the end of a slice,
the rest of the queue waits for a timer of the dispatcher window instead: a dispatch message that
is already posted then only sets that timer when it arrives. While a slice runs with work queued
behind the next callback, a dispatch message stays posted, so a nested message loop of a callback
(a menu, a dialog) still runs the queued callbacks. On Linux the idle source runs after input and
drawing; on macOS each slice is a new block on the main queue, after the events of the run loop.
Once quit is requested the drain runs to the end before shutdown, and shutdown itself still drains
the whole queue, as before; the queue limit (`MaximumPendingDispatches`) is unchanged. A single
callback that does not return still blocks the UI thread: work that takes long belongs on another
thread.

## Native asynchronous completion ownership

Accepted native environment/view creation and Windows script operations reserve their terminal
completion before starting browser work. These completions do not consume the bounded public
dispatcher queue (`MaximumPendingDispatches`), so saturating that queue cannot drop a completion
or strand its managed callback context. Normal completion remains deferred to the owning UI
thread; synchronous popup-target creation retains its existing backend-required exception.

Shutdown delivers a canceled terminal callback for unfinished registered operations on that UI
thread before destroying native UI objects. A late browser result only releases its retained
native state and cannot call the terminal context again. Windows script handlers released by
WebView2 without a result also queue a canceled completion. A rejected start does not transfer
terminal-callback ownership. Canceling a managed token cancels the wait and requests native
cancellation, but **does not free its `GCHandle`**: only native terminal delivery or failed-start
cleanup can safely release that context.

The GUI-free native completion tests inject public-queue saturation, shutdown, callback-driven detach,
late results, handler release, failures, and cancellation using the production common/Windows completion
helpers. They verify UI affinity, exact-once callback/context release, and native reference
cleanup without claiming WebView2 runtime validation on non-Windows hosts.

## Platform shutdown limitations

- **Windows:** `WM_QUERYENDSESSION` cannot wait for asynchronous save. NeoAstra reports one non-cancelable query phase with a two-second managed deadline and returns success to Windows immediately. The hook may perform best-effort flush work while the process remains alive, but Windows does not guarantee that time. `WM_ENDSESSION` is a separate exact-once final phase and forces teardown; an aborted end-session resets query delivery.
- **macOS:** normal AppKit termination is chained through the pre-existing application delegate and returns `NSTerminateLater`. NeoAstra supplies a cancelable request and a 30-second internal decision deadline, then calls `replyToApplicationShouldTerminate:`. AppKit or the OS may impose a shorter external deadline, so this is not a persistence guarantee. Other delegate selectors continue to the pre-existing delegate. Dock reopen and file/URL activation remain authoritative native events.
- **Linux:** window close is deferred through GTK. Desktop session-end and activation protocols differ by compositor/session manager and may not be observable; single-instance launch routing remains available.

Window activation is a best-effort request. In particular, Windows foreground-stealing policy can reject
`SetForegroundWindow` even though the target window is valid and has been shown; that policy outcome does not
turn the request into an invalid-state failure.

Applications should persist incrementally and treat every session-end hook as best effort.
