// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using NeoAstra.Interop;
using NeoAstra.Interop.Generated;

namespace NeoAstra;

/// <summary>Describes a key chord that a view is about to give to its page.</summary>
public sealed class NeoKeyChordEventArgs : EventArgs
{
    /// <summary>Initializes the arguments of a key chord.</summary>
    /// <param name="chord">The chord, such as <c>Ctrl+Shift+P</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="chord"/> is <see langword="null"/>, empty, or white space.</exception>
    public NeoKeyChordEventArgs(string chord)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chord);
        Chord = chord;
    }

    /// <summary>Gets the chord: its modifiers in the order <c>Ctrl</c>, <c>Alt</c>, <c>Shift</c>, <c>Meta</c>, then the key.</summary>
    /// <remarks><c>Meta</c> is the Command key on macOS and the Windows key on Windows.</remarks>
    public string Chord { get; }

    /// <summary>Gets or sets whether the host takes the chord, so that the page gets neither its press nor its release.</summary>
    public bool Handled { get; set; }
}

/// <summary>Provides bounded, non-sensitive frontend transport diagnostic information.</summary>
public sealed class NeoTransportDiagnosticEventArgs : EventArgs
{
    /// <summary>Initializes a transport diagnostic without a correlation identifier.</summary>
    /// <param name="level">Diagnostic severity.</param>
    /// <param name="code">Stable machine-readable code.</param>
    /// <param name="message">Non-sensitive human-readable description.</param>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> or <paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> or <paramref name="message"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a defined <see cref="NeoTransportDiagnosticLevel"/> value.</exception>
    public NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel level, string code, string message)
        : this(level, code, message, null)
    {
    }

    /// <summary>Initializes a transport diagnostic with an optional correlation identifier.</summary>
    /// <param name="level">Diagnostic severity.</param>
    /// <param name="code">Stable machine-readable code.</param>
    /// <param name="message">Non-sensitive human-readable description.</param>
    /// <param name="correlationId">Optional opaque correlation identifier.</param>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> or <paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/>, <paramref name="message"/>, or a non-null <paramref name="correlationId"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a defined <see cref="NeoTransportDiagnosticLevel"/> value.</exception>
    public NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel level, string code, string message, string? correlationId)
    {
        if (!Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(level));
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("A diagnostic code is required.", nameof(code));
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("A diagnostic message is required.", nameof(message));
        if (correlationId is not null && string.IsNullOrWhiteSpace(correlationId))
        {
            throw new ArgumentException("A nonempty correlation identifier is required when one is supplied.", nameof(correlationId));
        }
        Level = level;
        Code = code;
        Message = message;
        CorrelationId = correlationId;
    }

    /// <summary>Gets the diagnostic severity.</summary>
    public NeoTransportDiagnosticLevel Level { get; }

    /// <summary>Gets the stable machine-readable code.</summary>
    public string Code { get; }

    /// <summary>Gets the non-sensitive human-readable description.</summary>
    public string Message { get; }

    /// <summary>Gets the optional opaque correlation identifier.</summary>
    public string? CorrelationId { get; }
}

/// <summary>Represents a browser cookie.</summary>
public sealed class NeoCookie
{
    /// <summary>Initializes a cookie.</summary>
    /// <param name="name">The cookie name.</param>
    /// <param name="value">The cookie value.</param>
    /// <param name="domain">The cookie domain.</param>
    /// <param name="path">The cookie path.</param>
    /// <exception cref="ArgumentException">A required value is empty or invalid.</exception>
    public NeoCookie(string name, string value, string domain, string path = "/")
    {
        Name = name;
        Value = value;
        Domain = domain;
        Path = path;
        Validate();
    }

    /// <summary>Gets the cookie name.</summary>
    public string Name { get; }

    /// <summary>Gets or sets the cookie value.</summary>
    public string Value { get; set; }

    /// <summary>Gets the cookie domain.</summary>
    public string Domain { get; }

    /// <summary>Gets the cookie path.</summary>
    public string Path { get; }

    /// <summary>Gets or sets the expiration instant, or <see langword="null"/> for a session cookie.</summary>
    public DateTimeOffset? Expires { get; set; }

    /// <summary>Gets or sets whether the cookie is restricted to secure transports.</summary>
    public bool IsSecure { get; set; }

    /// <summary>Gets or sets whether scripts are prevented from reading the cookie.</summary>
    public bool IsHttpOnly { get; set; }

    /// <summary>Gets or sets the SameSite policy.</summary>
    public NeoCookieSameSite SameSite { get; set; }

    /// <summary>Gets whether this is a session cookie.</summary>
    public bool IsSession => Expires is null;

    internal void Validate()
    {
        if (string.IsNullOrEmpty(Name) || Name.Any(static c => char.IsControl(c) || c is ';' or '='))
        {
            throw new ArgumentException("The cookie name is invalid.", nameof(Name));
        }

        ArgumentNullException.ThrowIfNull(Value);
        if (string.IsNullOrWhiteSpace(Domain))
        {
            throw new ArgumentException("The cookie domain must not be empty.", nameof(Domain));
        }

        if (string.IsNullOrEmpty(Path) || Path[0] != '/')
        {
            throw new ArgumentException("The cookie path must start with '/'.", nameof(Path));
        }

        if (!Enum.IsDefined(SameSite))
        {
            throw new ArgumentOutOfRangeException(nameof(SameSite));
        }
    }
}

/// <summary>Provides data for a cancelable window close request.</summary>
public sealed class NeoWindowClosingEventArgs : EventArgs
{
    /// <summary>Gets or sets whether the close request should be canceled when supported by the backend.</summary>
    public bool Cancel { get; set; }
}

/// <summary>Provides data when the bounds of a window change, in the units of <see cref="NeoWindow.ClientSize"/>.</summary>
/// <param name="oldBounds">The previous bounds.</param>
/// <param name="newBounds">The new bounds.</param>
public sealed class NeoWindowBoundsChangedEventArgs(NeoRect oldBounds, NeoRect newBounds) : EventArgs
{
    /// <summary>Gets the previous bounds.</summary>
    public NeoRect OldBounds { get; } = oldBounds;
    /// <summary>Gets the new bounds.</summary>
    public NeoRect NewBounds { get; } = newBounds;
}

/// <summary>Provides data when the position of a window changes, in the units of <see cref="NeoWindow.Position"/>.</summary>
/// <param name="oldPosition">The previous position.</param>
/// <param name="newPosition">The new position.</param>
public sealed class NeoWindowPositionChangedEventArgs(NeoPoint oldPosition, NeoPoint newPosition) : EventArgs
{
    /// <summary>Gets the previous position.</summary>
    public NeoPoint OldPosition { get; } = oldPosition;
    /// <summary>Gets the new position.</summary>
    public NeoPoint NewPosition { get; } = newPosition;
}

/// <summary>Provides data when the client size of a window changes, in the units of <see cref="NeoWindow.ClientSize"/>.</summary>
/// <param name="oldSize">The previous client size.</param>
/// <param name="newSize">The new client size.</param>
public sealed class NeoWindowClientSizeChangedEventArgs(NeoSize oldSize, NeoSize newSize) : EventArgs
{
    /// <summary>Gets the previous client size.</summary>
    public NeoSize OldSize { get; } = oldSize;
    /// <summary>Gets the new client size.</summary>
    public NeoSize NewSize { get; } = newSize;
}

/// <summary>Provides data when a window scale factor changes.</summary>
/// <param name="oldScaleFactor">The previous scale factor.</param>
/// <param name="newScaleFactor">The new scale factor.</param>
public sealed class NeoWindowScaleFactorChangedEventArgs(double oldScaleFactor, double newScaleFactor) : EventArgs
{
    /// <summary>Gets the previous scale factor.</summary>
    public double OldScaleFactor { get; } = oldScaleFactor;
    /// <summary>Gets the new scale factor.</summary>
    public double NewScaleFactor { get; } = newScaleFactor;
}

/// <summary>Provides data when a window's effective presentation state changes.</summary>
/// <param name="oldState">The previous state.</param>
/// <param name="newState">The effective native state.</param>
public sealed class NeoWindowStateChangedEventArgs(NeoWindowState oldState, NeoWindowState newState) : EventArgs
{
    /// <summary>Gets the previous state.</summary>
    public NeoWindowState OldState { get; } = oldState;
    /// <summary>Gets the effective native state.</summary>
    public NeoWindowState NewState { get; } = newState;
}

/// <summary>Identifies what a navigation request asks a frame to load.</summary>
/// <remarks>
/// <para>
/// The browser engine tells the kind. WebView2 tells it from the WebView2 Runtime 115 on. WKWebView and WebKitGTK name
/// the reload and the history navigation of a document that a form submission produced with one type, which is
/// reported as <see cref="Unknown"/>. A native library from before the kind was reported leaves every request
/// <see cref="Unknown"/>; <see cref="NeoRuntimeInfo.ControlsHistoryNavigation"/> tells which library is loaded.
/// </para>
/// <para>
/// An engine asks about a navigation that loads a document. A move within a document, to a fragment or to an entry that
/// the page added with <c>history.pushState</c>, raises no request, whether a link, a script, or the history starts it.
/// </para>
/// </remarks>
public enum NeoNavigationKind
{
    /// <summary>The engine, or the native library, does not tell the kind of the request.</summary>
    Unknown = 0,

    /// <summary>An address that the host, a link, a form, or a script asks for. It becomes a new entry of the history, or replaces the current one.</summary>
    NewDocument = 1,

    /// <summary>The document of the frame is loaded again, by <see cref="NeoAstra.Reload()"/>, a key, a menu, or <c>location.reload()</c>.</summary>
    Reload = 2,

    /// <summary>
    /// An entry of the history is loaded: <see cref="NeoAstra.GoBack"/> and <see cref="NeoAstra.GoForward"/>, the back and
    /// forward buttons of a mouse or a keyboard, a swipe, a menu, and <c>history.back()</c>, <c>history.forward()</c>, or
    /// <c>history.go(n)</c> of a page.
    /// </summary>
    BackForward = 3,
}

/// <summary>Describes a navigation policy request.</summary>
/// <param name="Uri">The target URI.</param>
/// <param name="IsMainFrame">
/// Whether the request targets the main frame. It is <see langword="true"/> for every request where
/// <see cref="IsMainFrameKnown"/> is <see langword="false"/>.
/// </param>
/// <param name="IsUserInitiated">
/// Whether the browser engine attributes the request to an action of the user. A redirect is not user-initiated where
/// the engine tells it apart. What the engines tell differs, see the remarks.
/// </param>
/// <remarks>
/// <para>
/// WebView2 and WebKitGTK report the user gesture that a request was made in. A click or a key press on a link has it,
/// and so has a navigation that a script starts while it handles a click, for example with <c>location.href</c> or
/// <c>window.open</c>. A script that runs on its own, from a timer for example, does not have it, even when it calls
/// <c>click()</c> on a link. The redirect of a request is never user-initiated.
/// </para>
/// <para>
/// WebView2 keeps the user gesture for about five seconds, also for a timer that a click handler starts, and counts a
/// script that the host runs with <see cref="NeoAstra.EvaluateScriptAsync"/> as an action of the user: a navigation
/// that the page starts by itself within that time is user-initiated. A navigation that the host starts is
/// user-initiated as well.
/// </para>
/// <para>
/// WKWebView has no public user-gesture flag. On macOS the value is <see langword="true"/> only when the user clicked a
/// link or pressed Enter on it: a navigation that a script starts is never user-initiated, not even from a click
/// handler, and neither is a link that a script clicks. WKWebView does not tell the redirect of a clicked link apart,
/// so such a redirect is reported like the link.
/// </para>
/// <para>
/// On iOS, where WKWebView has no mouse button either, the value is <see langword="true"/> only for a link that
/// activates within a second after the user touched the view, as a tapped link does: a link that a script
/// clicks on its own later is not user-initiated, nor is one that a hardware keyboard activates, nor a navigation that a
/// script starts.
/// </para>
/// </remarks>
public sealed record NeoNavigationRequest(Uri Uri, bool IsMainFrame = true, bool IsUserInitiated = false)
{
    /// <summary>
    /// Gets whether the request comes from the activation of a link, or <see langword="null"/> when the engine does
    /// not tell.
    /// </summary>
    /// <remarks>
    /// WKWebView and WebKitGTK report it, WebView2 does not. A link is activated by the user and also by a script that
    /// calls <c>click()</c> on it, so this value alone does not say that the user acted: use
    /// <see cref="IsUserInitiated"/> for that.
    /// </remarks>
    public bool? IsLinkActivation { get; init; }

    /// <summary>
    /// Gets whether the request asks for a new document, a reload, or an entry of the history, or
    /// <see cref="NeoNavigationKind.Unknown"/> when the engine does not tell.
    /// </summary>
    /// <remarks>
    /// The address does not tell the kind: an entry of the history can have the address of the document that is shown,
    /// and then looks like a reload. A view whose <see cref="NeoBrowserFeatures.HistoryNavigation"/> is
    /// <see langword="false"/> refuses a <see cref="NeoNavigationKind.BackForward"/> request itself and does not raise it.
    /// </remarks>
    public NeoNavigationKind Kind { get; init; }

    /// <summary>Gets whether the engine told the frame of the request, so that <see cref="IsMainFrame"/> is what it told.</summary>
    /// <remarks>
    /// WebKitGTK does not tell the frame when it asks about a navigation, only when the response arrives: on Linux the
    /// value is <see langword="false"/> and <see cref="IsMainFrame"/> is <see langword="true"/> for every request.
    /// Answer <see cref="NeoNavigationDecision.AllowSubframe"/> for an address that only a subframe may load. A native
    /// library from before this value reports <see langword="true"/> on Linux as well.
    /// </remarks>
    public bool IsMainFrameKnown { get; init; } = true;
}

/// <summary>Describes the action to take for a navigation request.</summary>
/// <param name="Action">The requested action.</param>
public readonly record struct NeoNavigationDecision(NeoDecisionAction Action)
{
    /// <summary>Use normal browser handling.</summary>
    public static NeoNavigationDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Allow the navigation.</summary>
    public static NeoNavigationDecision Allow => new(NeoDecisionAction.Allow);
    /// <summary>Cancel the navigation.</summary>
    public static NeoNavigationDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>Leave the view where it is and open the target in the default browser of the system.</summary>
    /// <remarks>
    /// Only a web address is handed to the system: an absolute HTTP or HTTPS address with a host and without
    /// credentials. <see cref="NeoAstra.ExternalOpenCompleted"/> tells what became of it.
    /// </remarks>
    public static NeoNavigationDecision OpenExternal => new(NeoDecisionAction.OpenExternal);
    /// <summary>Allow the navigation in a subframe, and cancel it in the main frame.</summary>
    /// <remarks>
    /// <para>
    /// Where the engine told the frame, this is <see cref="Allow"/> for a subframe and <see cref="Cancel"/> for the main
    /// frame. Use it where <see cref="NeoNavigationRequest.IsMainFrameKnown"/> is <see langword="false"/>, on Linux:
    /// WebKitGTK then sends the request, and the view refuses the response when it turns out to be the document of the
    /// main frame. The address is requested in both cases, so the server sees a request that a canceled navigation
    /// would not have sent.
    /// </para>
    /// <para>
    /// On Linux the view remembers the origin of the address for as long as it lives, and refuses every later response
    /// of that origin as the document of its main frame, also for a navigation that the host then allows. It shows no
    /// error page for a request of that origin that failed. An address without an origin, such as a <c>data:</c>
    /// address, is canceled, as is the address of more than 256 such origins in one view.
    /// </para>
    /// </remarks>
    public static NeoNavigationDecision AllowSubframe => new(NeoDecisionAction.AllowSubframe);
}

/// <summary>Describes a permission request.</summary>
/// <param name="Kind">The portable permission kind.</param>
/// <param name="Origin">
/// The origin that asks, or <see langword="null"/> where the backend does not tell it. WebView2, WKWebView and Android
/// report the requesting document. WebKitGTK gives the origin of the top document for a microphone, camera or screen,
/// even when a frame of another origin asks; it gives no origin for the other kinds.
/// </param>
/// <param name="IsUserInitiated">
/// Whether an action of the user started the request. Only WebView2 tells it: the value is <see langword="false"/> on
/// WKWebView and WebKitGTK whatever started the request.
/// </param>
/// <param name="CanPersist">
/// Whether the backend keeps an answer given with <see cref="NeoPermissionDecision.Persist"/> for the next requests of the
/// origin. Only WebView2 does: on WKWebView and WebKitGTK the value is <see langword="false"/> and every document is asked.
/// </param>
/// <remarks>
/// A request is refused when a view has no <see cref="NeoAstra.PermissionRequested"/> handler. A page can ask for a microphone
/// or a camera in every backend, where it is a secure context, which a page of an application scheme is. A page that asks
/// for both at once makes a request of the kind <see cref="NeoPermissionKind.Microphone"/> and one of the kind
/// <see cref="NeoPermissionKind.Camera"/>, and gets the two devices when both requests are allowed.
/// </remarks>
public sealed record NeoPermissionRequest(NeoPermissionKind Kind, Uri? Origin, bool IsUserInitiated = false, bool CanPersist = false);

/// <summary>Describes the action to take for a permission request.</summary>
/// <param name="Action">The requested action.</param>
/// <param name="Persist">Whether to persist the action.</param>
public readonly record struct NeoPermissionDecision(NeoDecisionAction Action, bool Persist = false)
{
    /// <summary>Use normal browser handling.</summary>
    public static NeoPermissionDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Allows the permission once.</summary>
    public static NeoPermissionDecision AllowOnce => new(NeoDecisionAction.Allow);
    /// <summary>Denies the permission once.</summary>
    public static NeoPermissionDecision DenyOnce => new(NeoDecisionAction.Deny);
    /// <summary>Allows and persists the permission.</summary>
    public static NeoPermissionDecision AllowAndPersist => new(NeoDecisionAction.Allow, true);
    /// <summary>Denies and persists the permission.</summary>
    public static NeoPermissionDecision DenyAndPersist => new(NeoDecisionAction.Deny, true);
}

/// <summary>Describes a download request.</summary>
/// <param name="Source">The source URI.</param>
/// <param name="SuggestedFileName">The suggested destination file name.</param>
/// <param name="MimeType">The MIME type, when known.</param>
/// <param name="ExpectedLength">The expected byte length, or <see langword="null"/>.</param>
/// <param name="Download">The tracked download.</param>
public sealed record NeoDownloadRequest(Uri Source, string? SuggestedFileName, string? MimeType, long? ExpectedLength, NeoDownload Download);

/// <summary>Describes the action to take for a download request.</summary>
/// <param name="Action">The requested action.</param>
/// <param name="DestinationPath">An explicit destination path.</param>
public readonly record struct NeoDownloadDecision(NeoDecisionAction Action, string? DestinationPath = null)
{
    /// <summary>Cancels the download.</summary>
    public static NeoDownloadDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>Uses backend default handling.</summary>
    public static NeoDownloadDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Reports that the host handled the download outside the browser.</summary>
    public static NeoDownloadDecision HandledExternal => new(NeoDecisionAction.HandledExternal);
    /// <summary>Accepts a download at an explicit path.</summary>
    /// <param name="path">The destination path.</param>
    /// <returns>A download decision.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    public static NeoDownloadDecision Accept(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new(NeoDecisionAction.Download, path);
    }
}

/// <summary>Describes a browser request to open a new window.</summary>
public sealed class NeoNewWindowRequest
{
    private readonly NeoAstra _opener;
    private readonly SafeDecisionHandle _nativeDecision;
    private int _creationStarted;

    internal NeoNewWindowRequest(NeoAstra opener, nint nativeDecision, Uri? targetUri, string? frameName, bool isUserInitiated, bool? isLinkActivation, NeoRect? requestedBounds)
    {
        _opener = opener;
        NativeMethods.neoastra_decision_retain(new(nativeDecision));
        _nativeDecision = new SafeDecisionHandle(nativeDecision);
        TargetUri = targetUri;
        FrameName = frameName;
        IsUserInitiated = isUserInitiated;
        IsLinkActivation = isLinkActivation;
        RequestedBounds = requestedBounds;
    }

    /// <summary>Gets the requested target URI, when known.</summary>
    public Uri? TargetUri { get; }
    /// <summary>Gets the requested frame name.</summary>
    public string? FrameName { get; }
    /// <summary>Gets whether the browser engine attributes the request to an action of the user.</summary>
    /// <remarks>
    /// The engines tell the same as for <see cref="NeoNavigationRequest.IsUserInitiated"/>: WebView2 and WebKitGTK report
    /// the user gesture, which <c>window.open</c> has in a click handler, and on macOS the value is
    /// <see langword="true"/> only for a link that the user clicked or activated with the Enter key, and on iOS only for a
    /// link that activates within a second after the user touched the view.
    /// </remarks>
    public bool IsUserInitiated { get; }
    /// <summary>
    /// Gets whether the request comes from the activation of a link, such as one with <c>target="_blank"</c>, or
    /// <see langword="null"/> when the engine does not tell.
    /// </summary>
    /// <remarks>WKWebView and WebKitGTK report it, also for a link that a script clicks; WebView2 does not.</remarks>
    public bool? IsLinkActivation { get; }
    /// <summary>Gets the requested logical bounds, when supplied.</summary>
    public NeoRect? RequestedBounds { get; }

    /// <summary>Creates an opener-compatible view for this popup request. This method may be called only once.</summary>
    /// <param name="host">The host that will own the popup view.</param>
    /// <param name="options">View options, or <see langword="null"/> for defaults.</param>
    /// <param name="cancellationToken">Cancels the native creation operation.</param>
    /// <returns>The tracked popup view.</returns>
    /// <exception cref="InvalidOperationException">Creation was already started, or the popup decision is no longer active.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> specifies a profile other than the opener profile.</exception>
    public ValueTask<NeoAstra> CreateViewAsync(NeoAstraHost host, NeoAstraOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _creationStarted, 1) != 0)
        {
            throw new InvalidOperationException("A popup target has already been created for this request.");
        }

        options ??= new NeoAstraOptions();
        options.Profile ??= _opener.Profile;
        if (!ReferenceEquals(options.Profile, _opener.Profile))
        {
            throw new ArgumentException("A popup view must use the opener's profile.", nameof(options));
        }

        var pending = _opener.Environment.CreatePopupWebViewAsync(host, options, _nativeDecision.DangerousGetHandle(), _opener, cancellationToken);
        GC.KeepAlive(_nativeDecision);
        return pending;
    }
}

/// <summary>Describes the action to take for a new-window request.</summary>
/// <param name="Action">The requested action.</param>
/// <param name="TargetView">An opener-compatible tracked target view.</param>
public readonly record struct NeoNewWindowDecision(NeoDecisionAction Action, NeoAstra? TargetView = null)
{
    /// <summary>Cancels the request. This is the safe default.</summary>
    public static NeoNewWindowDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>Opens the requested URI in the default browser of the system instead of a window of the application.</summary>
    /// <remarks>
    /// Only a web address is handed to the system: an absolute HTTP or HTTPS address with a host and without
    /// credentials. <see cref="NeoAstra.ExternalOpenCompleted"/> tells what became of it.
    /// </remarks>
    public static NeoNewWindowDecision OpenExternal => new(NeoDecisionAction.OpenExternal);
    /// <summary>Navigates the current view.</summary>
    public static NeoNewWindowDecision NavigateCurrent => new(NeoDecisionAction.Allow);
    /// <summary>Associates an opener-compatible tracked view with the request.</summary>
    /// <param name="view">The view created by <see cref="NeoNewWindowRequest.CreateViewAsync"/>.</param>
    /// <returns>A popup decision.</returns>
    public static NeoNewWindowDecision UseView(NeoAstra view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new(NeoDecisionAction.Allow, view);
    }
}

/// <summary>Identifies a JavaScript dialog kind.</summary>
public enum NeoScriptDialogKind
{
    /// <summary>An informational alert.</summary>
    Alert,
    /// <summary>An accept-or-cancel confirmation.</summary>
    Confirm,
    /// <summary>A text-input prompt.</summary>
    Prompt,
    /// <summary>A confirmation before leaving a document.</summary>
    BeforeUnload,
}

/// <summary>Describes a JavaScript dialog request.</summary>
public sealed record NeoScriptDialogRequest(NeoScriptDialogKind Kind, string Message, string? DefaultText, Uri? Origin);

/// <summary>Describes the response to a JavaScript dialog.</summary>
public readonly record struct NeoScriptDialogDecision(NeoDecisionAction Action, string? Text = null)
{
    /// <summary>Accepts the dialog.</summary>
    public static NeoScriptDialogDecision Accept => new(NeoDecisionAction.Allow);
    /// <summary>Accepts a prompt with the supplied text.</summary>
    public static NeoScriptDialogDecision AcceptPrompt(string text) => new(NeoDecisionAction.Allow, text ?? throw new ArgumentNullException(nameof(text)));
    /// <summary>Cancels the dialog.</summary>
    public static NeoScriptDialogDecision Cancel => new(NeoDecisionAction.Cancel);
}

/// <summary>Describes a file chooser request.</summary>
public sealed record NeoFileChooserRequest(IReadOnlyList<string> AcceptedTypes, bool AllowsMultipleSelection);

/// <summary>Describes the response to a file chooser.</summary>
public readonly record struct NeoFileChooserDecision(NeoDecisionAction Action, IReadOnlyList<string>? Paths = null)
{
    /// <summary>Cancels the chooser.</summary>
    public static NeoFileChooserDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>
    /// Lets the platform answer: Android shows the picker of the system, or the camera for an image input with the
    /// <c>capture</c> attribute; a platform without a picker of its own cancels.
    /// </summary>
    public static NeoFileChooserDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Selects one or more local paths.</summary>
    public static NeoFileChooserDecision Select(params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Length == 0 || paths.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("At least one nonempty path is required.", nameof(paths));
        return new(NeoDecisionAction.Allow, paths);
    }
}

/// <summary>Describes an HTTP authentication challenge.</summary>
public sealed record NeoAuthenticationRequest(string Host, int Port, string? Realm, string? Scheme, Uri? Uri);

/// <summary>Describes an HTTP authentication response.</summary>
public readonly record struct NeoAuthenticationDecision(NeoDecisionAction Action, string? UserName = null, string? Password = null)
{
    /// <summary>Uses normal browser handling.</summary>
    public static NeoAuthenticationDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Cancels authentication.</summary>
    public static NeoAuthenticationDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>Supplies credentials for this challenge.</summary>
    public static NeoAuthenticationDecision Credentials(string userName, string password)
        => new(NeoDecisionAction.Allow, userName ?? throw new ArgumentNullException(nameof(userName)), password ?? throw new ArgumentNullException(nameof(password)));
}

/// <summary>Describes a client-certificate selection request.</summary>
public sealed record NeoClientCertificateRequest(string Host, int Port, int CandidateCount, bool IsProxy);

/// <summary>Describes a client-certificate selection response.</summary>
public readonly record struct NeoClientCertificateDecision(NeoDecisionAction Action, int SelectedIndex = -1)
{
    /// <summary>Uses normal browser certificate selection.</summary>
    public static NeoClientCertificateDecision Default => new(NeoDecisionAction.Default);
    /// <summary>Cancels certificate selection.</summary>
    public static NeoClientCertificateDecision Cancel => new(NeoDecisionAction.Cancel);
    /// <summary>Selects a zero-based certificate candidate.</summary>
    public static NeoClientCertificateDecision Select(int index) => index < 0 ? throw new ArgumentOutOfRangeException(nameof(index)) : new(NeoDecisionAction.Allow, index);
}

/// <summary>Describes a server TLS certificate error.</summary>
public sealed record NeoTlsErrorRequest(Uri? Uri, string? CertificateSubject, long NativeErrorCode);

/// <summary>Describes a TLS-error response.</summary>
public readonly record struct NeoTlsErrorDecision(NeoDecisionAction Action)
{
    /// <summary>Rejects the certificate. This is the safe default.</summary>
    public static NeoTlsErrorDecision Deny => new(NeoDecisionAction.Deny);
    /// <summary>Allows this request despite the certificate error.</summary>
    public static NeoTlsErrorDecision Allow => new(NeoDecisionAction.Allow);
}

/// <summary>Describes a web-content fullscreen request.</summary>
public sealed record NeoFullscreenRequest(bool IsEntering, Uri? Source);

/// <summary>Describes a fullscreen response.</summary>
public readonly record struct NeoFullscreenDecision(NeoDecisionAction Action)
{
    /// <summary>Allows fullscreen.</summary>
    public static NeoFullscreenDecision Allow => new(NeoDecisionAction.Allow);
    /// <summary>Denies fullscreen. This is the safe default.</summary>
    public static NeoFullscreenDecision Deny => new(NeoDecisionAction.Deny);
}

/// <summary>Identifies a download lifecycle state.</summary>
public enum NeoDownloadState
{
    /// <summary>The destination decision is pending.</summary>
    Requested,
    /// <summary>The download is transferring data.</summary>
    InProgress,
    /// <summary>The download completed successfully.</summary>
    Completed,
    /// <summary>The download was canceled.</summary>
    Canceled,
    /// <summary>The download failed.</summary>
    Failed,
}

/// <summary>Says what became of an address that a decision sent outside its view.</summary>
public enum NeoExternalOpenStatus
{
    /// <summary>The system took the address and opens it in its default browser.</summary>
    Opened,
    /// <summary>The address is not a web address, so the system was not asked to open it.</summary>
    Refused,
    /// <summary>The system could not open the address, for example because no application handles it.</summary>
    Failed,
}

/// <summary>Provides the outcome of a navigation or new-window decision that sent its address outside the view.</summary>
/// <param name="uri">The address, or <see langword="null"/> when it is not a valid URI.</param>
/// <param name="status">What became of the address.</param>
/// <param name="nativeCode">What the system reported when it could not open the address, or zero.</param>
public sealed class NeoExternalOpenCompletedEventArgs(Uri? uri, NeoExternalOpenStatus status, long nativeCode) : EventArgs
{
    /// <summary>Gets the address, or <see langword="null"/> when it is not a valid URI.</summary>
    public Uri? Uri { get; } = uri;
    /// <summary>Gets what became of the address.</summary>
    public NeoExternalOpenStatus Status { get; } = status;
    /// <summary>Gets what the system reported when it could not open the address, or zero.</summary>
    public long NativeCode { get; } = nativeCode;
}

/// <summary>Identifies a response to a browser decision request.</summary>
public enum NeoDecisionAction
{
    /// <summary>Use documented backend default handling.</summary>
    Default,
    /// <summary>Allow the request.</summary>
    Allow,
    /// <summary>Deny the request.</summary>
    Deny,
    /// <summary>Cancel the request.</summary>
    Cancel,
    /// <summary>Open the target of a navigation or new-window request in the default browser of the system.</summary>
    OpenExternal,
    /// <summary>Accept a download.</summary>
    Download,
    /// <summary>The host handled the request outside the browser.</summary>
    HandledExternal,
    /// <summary>
    /// Allow a navigation request in a subframe and cancel it in the main frame, see
    /// <see cref="NeoNavigationDecision.AllowSubframe"/>. It answers no other request: there it cancels.
    /// </summary>
    AllowSubframe,
}

/// <summary>Provides data when a navigation finishes.</summary>
public sealed class NeoNavigationCompletedEventArgs : EventArgs
{
    /// <summary>Initializes navigation completion data.</summary>
    public NeoNavigationCompletedEventArgs(Uri? uri, bool isSuccess, NeoErrorCode errorCode, long nativeErrorCode, ulong navigationId)
    {
        Uri = uri;
        IsSuccess = isSuccess;
        ErrorCode = errorCode;
        NativeErrorCode = nativeErrorCode;
        NavigationId = navigationId;
    }

    /// <summary>Gets the final URI, when known.</summary>
    public Uri? Uri { get; }
    /// <summary>Gets whether navigation succeeded.</summary>
    public bool IsSuccess { get; }
    /// <summary>Gets the portable error code.</summary>
    public NeoErrorCode ErrorCode { get; }
    /// <summary>Gets the backend-native error code.</summary>
    public long NativeErrorCode { get; }
    /// <summary>Gets the navigation identifier.</summary>
    public ulong NavigationId { get; }
}

/// <summary>Provides data when a browser or web-content process exits or becomes unresponsive.</summary>
public sealed class NeoProcessFailedEventArgs : EventArgs
{
    /// <summary>Initializes process-failure data.</summary>
    /// <param name="kind">The portable failure category.</param>
    /// <param name="isCrash">Whether the backend identified an abnormal crash.</param>
    /// <param name="recoveryAction">The recommended portable recovery action.</param>
    /// <param name="nativeCode">The backend exit code or termination reason, when available.</param>
    /// <param name="processDescription">The backend process description, when available.</param>
    public NeoProcessFailedEventArgs(
        NeoProcessFailureKind kind,
        bool isCrash,
        NeoProcessRecoveryAction recoveryAction,
        long nativeCode,
        string? processDescription)
    {
        Kind = kind;
        IsCrash = isCrash;
        RecoveryAction = recoveryAction;
        NativeCode = nativeCode;
        ProcessDescription = processDescription;
    }

    /// <summary>Gets the portable failure category.</summary>
    public NeoProcessFailureKind Kind { get; }
    /// <summary>Gets whether the backend identified an abnormal crash.</summary>
    public bool IsCrash { get; }
    /// <summary>Gets the recommended recovery action.</summary>
    public NeoProcessRecoveryAction RecoveryAction { get; }
    /// <summary>Gets the backend exit code or termination reason, when available.</summary>
    public long NativeCode { get; }
    /// <summary>Gets the backend process description, when available.</summary>
    public string? ProcessDescription { get; }
}

/// <summary>Says how a drag that started in the page of a view ended.</summary>
public enum NeoPageDragOutcome
{
    /// <summary>The user canceled the drag with the Escape key.</summary>
    Canceled,
    /// <summary>The user released the drag where nothing took it: over the desktop, outside every window, or over a target that refused it.</summary>
    NotDropped,
    /// <summary>The user released the drag over a view of the application, which <see cref="NeoPageDragEndedEventArgs.TargetView"/> names; its page received the drop when it accepted it.</summary>
    DroppedOnView,
    /// <summary>Another application took the drop, with the effect that <see cref="NeoPageDragEndedEventArgs.Effect"/> tells.</summary>
    DroppedOnOtherApplication,
}

/// <summary>Identifies what a drop did with the data of a drag, as its target answered it.</summary>
public enum NeoDropEffect
{
    /// <summary>Nothing took the drop.</summary>
    None,
    /// <summary>The target copied the data.</summary>
    Copy,
    /// <summary>The target moved the data: the source removes what it dragged.</summary>
    Move,
    /// <summary>The target linked to the data.</summary>
    Link,
}

/// <summary>Contains one item of the data of a page drag, as the page set it with <c>dataTransfer.setData</c>.</summary>
/// <param name="MimeType">The type of the item, such as <c>text/plain</c>, <c>text/html</c>, or a custom MIME type.</param>
/// <param name="Data">The data of the item.</param>
public sealed record NeoPageDragItem(string MimeType, string Data);

/// <summary>Provides how a drag that started in the page of a view ended.</summary>
/// <param name="outcome">How the drag ended.</param>
/// <param name="effect">What the drop target answered it did with the data.</param>
/// <param name="targetView">The view of the application that the drag was released over, or <see langword="null"/>.</param>
/// <param name="screenPosition">The position of the pointer on the screen when the drag ended.</param>
/// <param name="items">The data of the drag.</param>
public sealed class NeoPageDragEndedEventArgs(NeoPageDragOutcome outcome, NeoDropEffect effect, NeoAstra? targetView, NeoPoint screenPosition, IReadOnlyList<NeoPageDragItem> items) : EventArgs
{
    /// <summary>Gets how the drag ended.</summary>
    public NeoPageDragOutcome Outcome { get; } = outcome;
    /// <summary>Gets what the drop target answered it did with the data; <see cref="NeoDropEffect.None"/> unless the drag was dropped.</summary>
    /// <remarks>For a drop on a view of the application this is the first effect that the page allowed (copy, then move, then link): the engine does not tell which effect the receiving page chose.</remarks>
    public NeoDropEffect Effect { get; } = effect;
    /// <summary>Gets the view of the application that the drag was released over when <see cref="Outcome"/> is <see cref="NeoPageDragOutcome.DroppedOnView"/>, which can be the source view itself; otherwise, or when that view was disposed since, <see langword="null"/>.</summary>
    public NeoAstra? TargetView { get; } = targetView;
    /// <summary>Gets the position of the pointer on the screen when the drag ended, in the units of <see cref="NeoWindow.Position"/>.</summary>
    public NeoPoint ScreenPosition { get; } = screenPosition;
    /// <summary>Gets the data of the drag, in the order the page set it.</summary>
    public IReadOnlyList<NeoPageDragItem> Items { get; } = items ?? throw new ArgumentNullException(nameof(items));
}

/// <summary>
/// Provides a message that a script of an isolated world posted through its binding (<see cref="NeoScriptOptions.BindingName"/>).
/// The page cannot post one: the binding exists only in the world of the script, and its identity is the one that the native
/// library registered, never one that a message names.
/// </summary>
public sealed class NeoScriptMessageReceivedEventArgs : EventArgs
{
    /// <summary>Initializes the data of a message that a script posted through its binding.</summary>
    /// <param name="message">The message.</param>
    /// <param name="origin">The origin of the main-frame document that the script ran in, when known.</param>
    /// <param name="worldName">The name of the isolated world of the script.</param>
    /// <param name="bindingName">The name of the binding.</param>
    public NeoScriptMessageReceivedEventArgs(string message, Uri? origin, string worldName, string bindingName)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(worldName);
        ArgumentNullException.ThrowIfNull(bindingName);
        Message = message;
        Origin = origin;
        WorldName = worldName;
        BindingName = bindingName;
    }

    /// <summary>Gets the string that the script posted.</summary>
    /// <remarks>The script is the application's, but what it reports of the document, such as text or markup, comes from the page.</remarks>
    public string Message { get; }

    /// <summary>
    /// Gets the origin of the main-frame document that the script ran in, when known. Around a navigation, a message of the
    /// document that the view left can still arrive.
    /// </summary>
    public Uri? Origin { get; }

    /// <summary>Gets the name of the isolated world of the script, as the native library registered it.</summary>
    public string WorldName { get; }

    /// <summary>Gets the name of the binding, as the native library registered it.</summary>
    public string BindingName { get; }
}

/// <summary>Provides a message sent by web content.</summary>
public sealed class NeoWebMessageReceivedEventArgs : EventArgs
{
    /// <summary>Initializes web-message data.</summary>
    public NeoWebMessageReceivedEventArgs(string json, Uri? sourceOrigin, bool isMainFrame)
    {
        Json = json;
        SourceOrigin = sourceOrigin;
        IsMainFrame = isMainFrame;
    }

    /// <summary>Gets the JSON or text payload.</summary>
    public string Json { get; }
    /// <summary>Gets the source origin, when available.</summary>
    public Uri? SourceOrigin { get; }
    /// <summary>Gets whether the main frame sent the message.</summary>
    public bool IsMainFrame { get; }
}
