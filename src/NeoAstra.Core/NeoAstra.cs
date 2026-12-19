// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using NeoAstra.Interop;
using NeoAstra.Interop.Generated;

namespace NeoAstra;

/// <summary>Represents one browser view hosted by an owned window or borrowed native parent.</summary>
public sealed class NeoAstra : IAsyncDisposable
{
    private readonly SafeViewHandle _handle;
    private readonly NeoAstraHost _host;
    private readonly bool _fillsParent;
    private NeoWindow? _window;
    private NeoRect _bounds;
    private bool _isVisible = true;
    private EventHandler<NeoKeyChordEventArgs>? _keyChordPressed;
    private bool _keyChordsRegistered;
    // Orders the registration of key chords with disposal, which frees the context that the native callback receives.
    private readonly Lock _keyChordSync = new();
    private readonly TimeSpan _decisionTimeout;
    private readonly string? _viewLabel;
    private readonly Dictionary<ulong, NeoDownload> _downloads = [];
    private readonly NeoTransportCoordinator? _transport;
    private GCHandle _eventRoot;
    private Func<NeoScriptDialogRequest, ValueTask<NeoScriptDialogDecision>>? _scriptDialogRequested;
    private NeoUserScript? _transportScript;
    // The scripts with a binding, by the world and the binding that the native library registered for them.
    private readonly NeoScriptChannelRegistry<NeoUserScript> _scriptChannels = new();
    private NeoMessagePost? _postMessages;
    private DecodedUri? _lastUri;
    private bool _postsBatches;
    private Uri? _source;
    private string _title = string.Empty;
    private bool _isLoading;
    private bool _canGoBack;
    private bool _canGoForward;
    private bool _historyNavigationOff;
    private bool _peerConnectionsOff;
    private int _disposed;
    private object? _rpcServiceScope;

    internal NeoAstra(NeoEnvironment environment, SafeViewHandle handle, NeoAstraHost host, NeoAstraOptions options, NeoAstra? opener = null)
    {
        Environment = environment;
        _handle = handle;
        _host = host;
        _fillsParent = host.FillsParent(options);
        _window = host.Window;
        _bounds = options.Bounds;
        _decisionTimeout = options.DecisionTimeout;
        _viewLabel = options.ViewLabel;
        Profile = options.Profile;
        TransportLimits = (options.MaximumMessageSize, options.Transport.MaximumJsonDepth);
        _postsBatches = environment.RuntimeInfo.PostsMessageBatches;
        RegisterEventCallback();
        if (options.BridgePolicy != NeoBridgePolicy.Disabled)
        {
            _transport = new NeoTransportCoordinator(
                options,
                environment.RuntimeInfo,
                SendRawMessage,
                RaiseTransportDiagnostic,
                environment.Application.Dispatcher,
                sessionChanged: OnTransportSessionChanged);
        }
        // Applied before the view is known to anything that could navigate it, so no document ever sees the engine defaults.
        ApplyBrowserFeatures(options.BrowserFeatures);
        // A popup of a view without peer connections has none either, unless its own features say otherwise.
        if (opener is { ArePeerConnectionsOff: true } && options.BrowserFeatures.PeerConnections is null)
        {
            ApplyBrowserFeatures(new NeoBrowserFeatures { PeerConnections = false });
        }

        environment.Application.RegisterView(this);
    }

    // The limits the transport advertises to the page in its hello_ack, snapshotted as the transport does: the largest
    // envelope a message may be, and the deepest frame the page accepts. An RPC session refuses frames beyond them.
    internal (uint MaximumMessageSize, int MaximumJsonDepth) TransportLimits { get; }

    /// <summary>Gets the last source URI reported by the backend.</summary>
    public Uri? Source => _source;

    /// <summary>Gets the last document title reported by the backend.</summary>
    public string Title => _title;

    /// <summary>Gets whether a main-frame navigation is in progress.</summary>
    public bool IsLoading => _isLoading;

    /// <summary>Gets whether backward history navigation is available.</summary>
    /// <remarks>It is <see langword="false"/> while <see cref="NeoBrowserFeatures.HistoryNavigation"/> is off for the view.</remarks>
    public bool CanGoBack => _canGoBack && !_historyNavigationOff;

    /// <summary>Gets whether forward history navigation is available.</summary>
    /// <remarks>It is <see langword="false"/> while <see cref="NeoBrowserFeatures.HistoryNavigation"/> is off for the view.</remarks>
    public bool CanGoForward => _canGoForward && !_historyNavigationOff;

    /// <summary>Gets whether the browser engine has turned peer connections (WebRTC) off for the documents of this view.</summary>
    /// <remarks>
    /// It is <see langword="true"/> once the engine has taken <see cref="NeoBrowserFeatures.PeerConnections"/> set to
    /// <see langword="false"/>, which the view applies when it is created, before its first navigation; a popup of
    /// such a view takes it from its opener unless its own features say otherwise. It stays <see langword="false"/> for
    /// a view that did not ask, and where the engine has no such switch (WebView2, the Android WebView), the installed
    /// WebKit lacks it, or the native library predates it: the documents of the view then have what the engine gives
    /// them by default. This property, and not <see cref="NeoRuntimeInfo.ControlsPeerConnections"/>, tells for a view.
    /// </remarks>
    public bool ArePeerConnectionsOff => _peerConnectionsOff;

    /// <summary>Gets or sets the page zoom factor, where <c>1.0</c> is 100 percent.</summary>
    /// <remarks>
    /// The zoom lays the page out again, as the zoom of a browser does: the page gets a viewport of the size of the view
    /// divided by the zoom, and fills the view. The zoom belongs to the view: it can be set before the first document,
    /// and a new document or a reload keeps it. On macOS a pinch of the user magnifies the picture of a page that keeps
    /// its layout, and is not part of this value; <see cref="NeoBrowserFeatures.ZoomControls"/> turns the pinch off.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is outside the portable range from 0.25 through 5.0.</exception>
    public unsafe double ZoomFactor
    {
        get
        {
            ThrowIfDisposed();
            double factor;
            NativeError.ThrowIfFailed(NativeMethods.neoastra_view_get_zoom_factor(NativeHandle, &factor), default, "get zoom factor");
            return factor;
        }
        set
        {
            if (!double.IsFinite(value) || value < 0.25 || value > 5d)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The zoom factor must be from 0.25 through 5.0.");
            }

            ThrowIfDisposed();
            NativeError.ThrowIfFailed(NativeMethods.neoastra_view_set_zoom_factor(NativeHandle, value), default, "set zoom factor");
        }
    }

    /// <summary>Gets the explicit bounds of the view in the client area of its parent, from the top-left corner.</summary>
    /// <remarks>
    /// The unit is that of the platform: physical pixels on Windows, points on macOS and iOS, GTK logical pixels on Linux, and
    /// physical pixels on Android. A view that fills its parent reports the bounds of its options, which it does not use.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The view has been disposed.</exception>
    public NeoRect Bounds
    {
        get
        {
            ThrowIfDisposed();
            return _bounds;
        }
    }

    /// <summary>Moves and resizes a view that has explicit bounds, in the client area of its parent, from the top-left corner.</summary>
    /// <param name="bounds">The new bounds, in the unit that <see cref="Bounds"/> describes, with a positive size.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bounds"/> does not have a positive size.</exception>
    /// <exception cref="InvalidOperationException">The view fills its parent, or the call is not on the UI thread.</exception>
    /// <exception cref="ObjectDisposedException">The view has been disposed.</exception>
    /// <exception cref="NeoAstraException">The backend refuses the bounds.</exception>
    public void SetBounds(NeoRect bounds)
    {
        ThrowIfDisposed();
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bounds), "View bounds must have positive dimensions.");
        }

        if (_fillsParent)
        {
            throw new InvalidOperationException("A view that fills its parent has no explicit bounds. Create it with NeoAstraHost.BoundedInWindow.");
        }

        var native = new NativeMethods.neoastra_rect { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height };
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_set_bounds(NativeHandle, new NativeMethods.neoastra_rect_t(native), 0), default, "set view bounds");
        _bounds = bounds;
    }

    /// <summary>Gets or sets whether the host shows this view.</summary>
    /// <remarks>
    /// A hidden view keeps its page and its state, and its page reports <c>document.visibilityState</c> as <c>hidden</c>.
    /// A view stays hidden when its window is hidden and shown again. A view that is shown is still not on screen while its window is hidden.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call is not on the UI thread.</exception>
    /// <exception cref="ObjectDisposedException">The view has been disposed.</exception>
    /// <exception cref="NeoAstraException">The backend refuses the change.</exception>
    /// <exception cref="NotSupportedException">The loaded native library cannot show or hide a view.</exception>
    public bool IsVisible
    {
        get
        {
            ThrowIfDisposed();
            return _isVisible;
        }
        set
        {
            ThrowIfDisposed();
            if (value == _isVisible)
            {
                return;
            }

            try
            {
                NativeError.ThrowIfFailed(NativeMethods.neoastra_view_set_visible(NativeHandle, value ? 1u : 0u), default, "set view visibility");
            }
            catch (EntryPointNotFoundException exception)
            {
                throw new NotSupportedException("The loaded native library cannot show or hide a view.", exception);
            }

            _isVisible = value;
        }
    }

    /// <summary>Shows this view over a rectangle of another view, moving it to the window of that view first when needed.</summary>
    /// <param name="anchor">The view whose page gives the rectangle, in a window of the same application.</param>
    /// <param name="x">The left of the rectangle, in the CSS pixels of <paramref name="anchor"/>.</param>
    /// <param name="y">The top of the rectangle, in the CSS pixels of <paramref name="anchor"/>.</param>
    /// <param name="width">The positive width of the rectangle, in the CSS pixels of <paramref name="anchor"/>.</param>
    /// <param name="height">The positive height of the rectangle, in the CSS pixels of <paramref name="anchor"/>.</param>
    /// <remarks>
    /// The conversion takes the page zoom, a pinch, and the scale of the display of <paramref name="anchor"/> into account. A move to another
    /// window does not reload the page: its state and typed text stay. Call this again when the layout or the zoom of the anchor changes.
    /// <see cref="NeoCapability.ViewPlacement"/> tells whether the backend supports it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="anchor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="anchor"/> is this view, or belongs to another application.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, or the size is not positive.</exception>
    /// <exception cref="InvalidOperationException">This view fills its parent, a view is not in a window, the window of the anchor is closed, or the call is not on the UI thread.</exception>
    /// <exception cref="NotSupportedException">The backend cannot place views.</exception>
    /// <exception cref="ObjectDisposedException">This view or <paramref name="anchor"/> has been disposed.</exception>
    public unsafe void PlaceOver(NeoAstra anchor, double x, double y, double width, double height)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(anchor);
        anchor.ThrowIfDisposed();
        if (ReferenceEquals(anchor, this))
        {
            throw new ArgumentException("A view cannot be placed over itself.", nameof(anchor));
        }

        if (!ReferenceEquals(anchor.Environment.Application, Environment.Application))
        {
            throw new ArgumentException("The anchor must belong to the application of this view.", nameof(anchor));
        }

        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(x), "The position must be finite.");
        }

        if (!double.IsFinite(width) || width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The width must be positive and finite.");
        }

        if (!double.IsFinite(height) || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "The height must be positive and finite.");
        }

        if (_fillsParent)
        {
            throw new InvalidOperationException("A view that fills its parent cannot be placed. Create it with NeoAstraHost.BoundedInWindow.");
        }

        NativeMethods.neoastra_rect_t placed = default;
        try
        {
            NativeError.ThrowIfFailed(NativeMethods.neoastra_view_place_over(NativeHandle, anchor.NativeHandle, x, y, width, height, &placed), default, "place view");
        }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("The loaded native library cannot place views.", exception);
        }

        var rect = placed.Value;
        _bounds = new NeoRect(rect.x, rect.y, rect.width, rect.height);
        var previous = _window;
        _window = anchor._window;
        if (!ReferenceEquals(previous, _window))
        {
            WindowMoved?.Invoke(previous, _window);
        }
    }

    // Raised on the UI thread after PlaceOver moved the view to another window.
    private event Action<NeoWindow?, NeoWindow?>? WindowMoved;

    /// <summary>Follows the window that hosts this view, which <see cref="PlaceOver"/> can change.</summary>
    /// <param name="closed">Called when the window that hosts the view at that moment closes.</param>
    /// <param name="moved">Called after the view moved to another window, or <see langword="null"/>.</param>
    /// <returns>An action that ends the observation.</returns>
    internal Action ObserveWindow(Action closed, Action? moved = null)
    {
        var gate = new object();
        var current = _window;
        EventHandler handler = (_, _) => closed();
        if (current is not null)
        {
            current.Closed += handler;
        }

        Action<NeoWindow?, NeoWindow?> follow = (previous, next) =>
        {
            lock (gate)
            {
                if (previous is not null) previous.Closed -= handler;
                if (next is not null) next.Closed += handler;
                current = next;
            }

            moved?.Invoke();
        };
        WindowMoved += follow;
        return () =>
        {
            WindowMoved -= follow;
            lock (gate)
            {
                if (current is not null) current.Closed -= handler;
                current = null;
            }
        };
    }

    /// <summary>Occurs on the UI thread before the page gets a key chord, while this view holds the keyboard.</summary>
    /// <remarks>
    /// A chord is a key pressed with Ctrl, Alt or Meta, or a function key. Setting <see cref="NeoKeyChordEventArgs.Handled"/> keeps
    /// its press and its release from the page; any other key reaches the page unchanged. AltGr on Windows is not a chord. The event
    /// is available on Windows, macOS and Linux. Handlers must return quickly, because the keyboard waits for them.
    /// </remarks>
    /// <exception cref="NotSupportedException">A handler is added and the loaded native library has no key chords.</exception>
    public event EventHandler<NeoKeyChordEventArgs>? KeyChordPressed
    {
        add
        {
            ThrowIfDisposed();
            if (!Environment.RuntimeInfo.HasKeyChords)
            {
                throw new NotSupportedException("The loaded native library has no key chords.");
            }

            lock (_keyChordSync) _keyChordPressed += value;
            UpdateKeyChordRegistration();
        }
        remove
        {
            lock (_keyChordSync) _keyChordPressed -= value;
            UpdateKeyChordRegistration();
        }
    }

    // Registered only while a handler listens, so that a view without one has no call on each key. The registration belongs to
    // the UI thread, where the view raises its chords, while a handler may be added or removed on any thread.
    private void UpdateKeyChordRegistration()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var dispatcher = Environment.Application.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            ApplyKeyChordRegistration();
            return;
        }

        try
        {
            dispatcher.Post(() =>
            {
                try { ApplyKeyChordRegistration(); }
                catch (NeoAstraException) { /* Only a view that is being released refuses the registration. */ }
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The application is shutting down; no chord will be raised for this view.
        }
    }

    // Runs on the UI thread, under the lock that DisposeAsync takes: a registration either sees the disposal or comes before it,
    // and disposal then removes it before it frees the context of the callback. The native call does not wait here, because the
    // chords that it waits for are raised on this thread.
    private unsafe void ApplyKeyChordRegistration()
    {
        lock (_keyChordSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var listening = _keyChordPressed is not null;
            if (listening == _keyChordsRegistered) return;
            var result = listening
                ? NativeMethods.neoastra_view_set_key_chord_callback(NativeHandle, new((delegate* unmanaged[Cdecl]<void*, NativeMethods.neoastra_string_view_t, uint>)&KeyChord), (void*)GCHandle.ToIntPtr(_eventRoot))
                : NativeMethods.neoastra_view_set_key_chord_callback(NativeHandle, default, null);
            NativeError.ThrowIfFailed(result, default, "register key chords");
            _keyChordsRegistered = listening;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe uint KeyChord(void* context, NativeMethods.neoastra_string_view_t chord)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)context).Target is not NeoAstra view || view._keyChordPressed is not { } handlers)
            {
                return 0;
            }

            var arguments = new NeoKeyChordEventArgs(Utf8String.Decode(chord));
            handlers(view, arguments);
            return arguments.Handled ? 1u : 0u;
        }
        catch
        {
            // No managed exception may cross the unmanaged callback boundary: a chord that fails goes to the page.
            return 0;
        }
    }

    /// <summary>Gives the keyboard to this view.</summary>
    /// <remarks>
    /// A window gives the keyboard back to the view that held it last when it is activated again. When a view that holds the
    /// keyboard is hidden, the keyboard goes to another visible view of its window.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is hidden or cannot take the keyboard, or the call is not on the UI thread.</exception>
    /// <exception cref="ObjectDisposedException">The view has been disposed.</exception>
    /// <exception cref="NeoAstraException">The backend fails to move the keyboard.</exception>
    /// <exception cref="NotSupportedException">The loaded native library cannot give the keyboard to a view.</exception>
    public void Focus()
    {
        ThrowIfDisposed();
        try
        {
            NativeError.ThrowIfFailed(NativeMethods.neoastra_view_focus(NativeHandle), default, "focus view");
        }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("The loaded native library cannot give the keyboard to a view.", exception);
        }
    }

    /// <summary>Converts a point of the view, in CSS pixels as a page reports <c>clientX</c> and <c>clientY</c>, to the coordinates and units of <see cref="NeoWindow.Position"/>.</summary>
    /// <param name="point">The point in the CSS pixels of the main viewport of the view; it may be outside the view, as during a drag.</param>
    /// <returns>
    /// The screen point, rounded to the nearest unit, a half unit away from zero, or <see langword="null"/> where the backend does
    /// not know where its windows are on screen.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The bounds of the view in its window, the place of the client area of the window on screen, the scale of its display, and
    /// <see cref="ZoomFactor"/> are counted in, so a page that tracks a pointer with <c>setPointerCapture</c> can tell where the
    /// pointer is among the windows and displays: give the result to <see cref="NeoApplication.GetWindowAt(NeoPoint, NeoWindow?)"/>
    /// or <see cref="NeoApplication.GetDisplayAt(NeoPoint)"/>. On Windows the scale is the rasterization scale of the browser and
    /// the units those of the window; on macOS a pinch magnification is counted in as well.
    /// </para>
    /// <para>
    /// The result is <see langword="null"/> with GTK, which does not tell where a window is, for a view that is not in a window on
    /// macOS, and with a native library from before this member.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate of <paramref name="point"/> is not finite.</exception>
    /// <exception cref="ObjectDisposedException">The view is disposed.</exception>
    /// <exception cref="InvalidOperationException">The method was called on another thread than the UI thread, or the view is not ready.</exception>
    public unsafe NeoPoint? ClientToScreen(NeoViewPoint point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) throw new ArgumentOutOfRangeException(nameof(point), "The coordinates of a point must be finite.");
        if (!TryConvertPoint(toScreen: true, point.X, point.Y, out var x, out var y)) return null;
        return new NeoPoint(Whole(x), Whole(y));

        static int Whole(double value) => (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
    }

    /// <summary>Converts a point in the coordinates and units of <see cref="NeoWindow.Position"/> to a point of the view in CSS pixels, as a page reports <c>clientX</c> and <c>clientY</c>.</summary>
    /// <param name="point">The screen point.</param>
    /// <returns>The point of the view, outside its viewport when the screen point is, or <see langword="null"/> where the backend does not know where its windows are on screen.</returns>
    /// <remarks>This is the reverse of <see cref="ClientToScreen(NeoViewPoint)"/>, and is exact: converting its result back gives <paramref name="point"/>.</remarks>
    /// <exception cref="ObjectDisposedException">The view is disposed.</exception>
    /// <exception cref="InvalidOperationException">The method was called on another thread than the UI thread, or the view is not ready.</exception>
    public NeoViewPoint? ScreenToClient(NeoPoint point)
        => TryConvertPoint(toScreen: false, point.X, point.Y, out var x, out var y) ? new NeoViewPoint(x, y) : null;

    private unsafe bool TryConvertPoint(bool toScreen, double x, double y, out double convertedX, out double convertedY)
    {
        ThrowIfDisposed();
        double outX, outY;
        NativeMethods.neoastra_result_t result;
        try
        {
            result = toScreen
                ? NativeMethods.neoastra_view_point_to_screen(NativeHandle, x, y, &outX, &outY)
                : NativeMethods.neoastra_view_point_from_screen(NativeHandle, x, y, &outX, &outY);
        }
        catch (EntryPointNotFoundException)
        {
            // An older native library does not convert points.
            convertedX = convertedY = 0;
            return false;
        }

        convertedX = outX;
        convertedY = outY;
        // A backend that does not know where windows are, or a view without a window, has no screen point.
        if (NativeError.Code(result) is NeoErrorCode.NotSupported or NeoErrorCode.InvalidState) return false;
        NativeError.ThrowIfFailed(result, default, toScreen ? "convert view point to screen" : "convert screen point to view");
        return true;
    }

    /// <summary>Gets or sets the single asynchronous navigation policy handler.</summary>
    public Func<NeoNavigationRequest, ValueTask<NeoNavigationDecision>>? NavigationRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous permission policy handler.</summary>
    public Func<NeoPermissionRequest, ValueTask<NeoPermissionDecision>>? PermissionRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous download policy handler.</summary>
    public Func<NeoDownloadRequest, ValueTask<NeoDownloadDecision>>? DownloadRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous new-window policy handler.</summary>
    public Func<NeoNewWindowRequest, ValueTask<NeoNewWindowDecision>>? NewWindowRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous JavaScript-dialog policy handler.</summary>
    /// <remarks>
    /// Assigning a handler turns the engine's own dialogs off for this view, as
    /// <see cref="NeoBrowserFeatures.ScriptDialogs"/> does, so that <c>alert</c>, <c>confirm</c>, <c>prompt</c>, and
    /// <c>beforeunload</c> reach the handler: WebView2 does not raise the request while it shows its own dialogs.
    /// Assign the handler before navigating, because WebView2 applies the switch to the documents it loads afterwards.
    /// The dialogs stay off after the handler is removed; a view without a handler then accepts an alert and
    /// cancels the others.
    /// </remarks>
    public Func<NeoScriptDialogRequest, ValueTask<NeoScriptDialogDecision>>? ScriptDialogRequested
    {
        get => _scriptDialogRequested;
        set
        {
            _scriptDialogRequested = value;
            if (value is not null) RouteScriptDialogsToHost();
        }
    }

    /// <summary>Gets or sets the single asynchronous file-chooser policy handler.</summary>
    public Func<NeoFileChooserRequest, ValueTask<NeoFileChooserDecision>>? FileChooserRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous HTTP-authentication policy handler.</summary>
    public Func<NeoAuthenticationRequest, ValueTask<NeoAuthenticationDecision>>? AuthenticationRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous client-certificate policy handler.</summary>
    public Func<NeoClientCertificateRequest, ValueTask<NeoClientCertificateDecision>>? ClientCertificateRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous TLS-error policy handler.</summary>
    public Func<NeoTlsErrorRequest, ValueTask<NeoTlsErrorDecision>>? TlsErrorRequested { get; set; }

    /// <summary>Gets or sets the single asynchronous web-content fullscreen policy handler.</summary>
    public Func<NeoFullscreenRequest, ValueTask<NeoFullscreenDecision>>? FullscreenRequested { get; set; }

    /// <summary>Occurs after a navigation succeeds or fails.</summary>
    public event EventHandler<NeoNavigationCompletedEventArgs>? NavigationCompleted;

    /// <summary>
    /// Occurs after a navigation or new-window decision answered <see cref="NeoDecisionAction.OpenExternal"/>, and tells
    /// what became of the address.
    /// </summary>
    /// <remarks>
    /// The event is raised on the UI thread, once for each such decision. An application uses it to tell its user
    /// that a link could not be opened: <see cref="NeoExternalOpenStatus.Refused"/> when the address is not a web
    /// address, which the native library does not hand to the system whatever the handler decided, and
    /// <see cref="NeoExternalOpenStatus.Failed"/> when the system did not open it. A native library from before this
    /// event existed opens the address and raises nothing; <see cref="NeoRuntimeInfo.ChecksExternalOpen"/> tells
    /// which one is loaded.
    /// </remarks>
    public event EventHandler<NeoExternalOpenCompletedEventArgs>? ExternalOpenCompleted;

    /// <summary>Occurs when web content sends a bridge message.</summary>
    public event EventHandler<NeoWebMessageReceivedEventArgs>? MessageReceived;

    /// <summary>Occurs when bounded frontend transport lifecycle or validation information is available.</summary>
    public event EventHandler<NeoTransportDiagnosticEventArgs>? TransportDiagnostic;

    /// <summary>Occurs when a browser or web-content process exits or becomes unresponsive.</summary>
    /// <remarks>
    /// A failure that ended the main document closes the frontend transport session of the view; the document that
    /// <see cref="Reload()"/> or a navigation loads next connects again. With WebView2, the exit of a GPU, utility,
    /// sandbox, or plugin process, or of a renderer of subframes only, leaves the document running: it is reported with
    /// <see cref="NeoProcessRecoveryAction.None"/>, and the session stays open. So does a renderer that stops answering,
    /// for which <see cref="NeoProcessRecoveryAction.RecreateView"/> is recommended in case it does not recover.
    /// </remarks>
    public event EventHandler<NeoProcessFailedEventArgs>? ProcessFailed;

    /// <summary>Occurs when a drag that started in the page of this view ends, and tells how it ended and where.</summary>
    /// <remarks>
    /// The event is raised on the UI thread, once for each drag of the page, after the page that received the drop got
    /// it (NeoAstra waits for that for at most two seconds). It tells apart what the <c>dragend</c> of the page cannot: a drop
    /// on a view of another window of the application, a release outside every window, and a cancel with the Escape key.
    /// The Windows backend raises it; with WebKit on macOS and Linux the engine runs the drag itself and the event is not
    /// raised.
    /// </remarks>
    public event EventHandler<NeoPageDragEndedEventArgs>? PageDragEnded;

    /// <summary>Occurs when an accepted download starts.</summary>
    public event EventHandler<NeoDownloadEventArgs>? DownloadStarted;

    /// <summary>Occurs when native download progress changes.</summary>
    public event EventHandler<NeoDownloadEventArgs>? DownloadProgressChanged;

    /// <summary>Occurs once when a download completes, fails, or is canceled.</summary>
    public event EventHandler<NeoDownloadEventArgs>? DownloadCompleted;

    /// <summary>Navigates the main frame to an absolute URI.</summary>
    /// <param name="uri">The destination URI.</param>
    /// <param name="cancellationToken">Cancels the call before it is submitted.</param>
    /// <returns>A completed task after the backend accepts the navigation.</returns>
    public unsafe ValueTask NavigateAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateAbsoluteUri(uri, nameof(uri));
        cancellationToken.ThrowIfCancellationRequested();
        using var nativeUri = new Utf8String(uri.AbsoluteUri);
        NativeMethods.neoastra_error_t error = default;
        var result = NativeMethods.neoastra_view_navigate(NativeHandle, nativeUri.View, &error);
        NativeError.ThrowIfFailed(result, error, "navigate", cancellationToken);
        _source = uri;
        _isLoading = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>Loads an HTML document with an optional base URI.</summary>
    /// <param name="html">The HTML source.</param>
    /// <param name="baseUri">An optional absolute base URI.</param>
    /// <param name="cancellationToken">Cancels the call before it is submitted.</param>
    /// <returns>A completed task after the backend accepts the document.</returns>
    public unsafe ValueTask LoadHtmlAsync(string html, Uri? baseUri = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(html);
        if (baseUri is not null) ValidateAbsoluteUri(baseUri, nameof(baseUri));
        cancellationToken.ThrowIfCancellationRequested();
        using var nativeHtml = new Utf8String(html);
        using var nativeBase = new Utf8String(baseUri?.AbsoluteUri);
        NativeMethods.neoastra_error_t error = default;
        var result = NativeMethods.neoastra_view_load_html(NativeHandle, nativeHtml.View, nativeBase.View, &error);
        NativeError.ThrowIfFailed(result, error, "load HTML", cancellationToken);
        _source = baseUri;
        _isLoading = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>Evaluates JavaScript and returns the backend's JSON-encoded result.</summary>
    /// <param name="script">The JavaScript source.</param>
    /// <param name="cancellationToken">Cancels the managed wait and requests native cancellation.</param>
    /// <returns>The JSON-encoded result, or <see langword="null"/> for JavaScript null.</returns>
    public unsafe ValueTask<string?> EvaluateScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(script);
        cancellationToken.ThrowIfCancellationRequested();
        using var nativeScript = new Utf8String(script);
        var operation = new NativeOperation<string?>(cancellationToken, "evaluate script");
        NativeMethods.neoastra_operation_t nativeOperation = default;
        NativeMethods.neoastra_error_t error = default;
        NativeMethods.neoastra_result_t result;
        try
        {
            result = NativeMethods.neoastra_view_evaluate_script_async(
                NativeHandle,
                nativeScript.View,
                (delegate* unmanaged[Cdecl]<void*, NativeMethods.neoastra_result_t, NativeMethods.neoastra_string_view_t, NativeMethods.neoastra_error_t, void>)&ScriptEvaluated,
                (void*)operation.Context,
                &nativeOperation,
                &error);
        }
        catch (Exception ex)
        {
            operation.FailStart(ex);
            return operation.ValueTask;
        }

        if (NativeError.Code(result) != NeoErrorCode.Success)
        {
            var info = NativeError.Read(NativeError.Code(result), error.Handle);
            if (error.Handle != 0) new SafeErrorHandle(error.Handle).Dispose();
            operation.FailStart(NativeError.CreateException(info, "evaluate script", cancellationToken));
        }
        else
        {
            operation.AttachOperation(nativeOperation.Handle);
        }

        return operation.ValueTask;
    }

    /// <summary>Adds a script that is injected into future matching documents.</summary>
    /// <param name="script">The JavaScript source.</param>
    /// <param name="options">Injection options, or <see langword="null"/> for document-start injection.</param>
    /// <param name="cancellationToken">Cancels the managed wait and requests native cancellation.</param>
    /// <returns>A removable script registration.</returns>
    public unsafe ValueTask<NeoUserScript> AddScriptAsync(string script, NeoScriptOptions? options = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(script);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new NeoScriptOptions();
        options.Validate();
        if (CheckScriptChannelSupport(Environment.RuntimeInfo, options) is { } unsupported) return ValueTask.FromException<NeoUserScript>(unsupported);
        using var nativeScript = new Utf8String(script);
        using var worldName = new Utf8String(options.WorldName);
        using var bindingName = new Utf8String(options.BindingName);
        var raw = new NativeMethods.neoastra_script_options
        {
            size = (uint)sizeof(NativeMethods.neoastra_script_options),
            // Version 2 only for a binding: a library from before it reads version 1 of any size and refuses version 2.
            version = options.BindingName is null ? 1u : 2u,
            injection_time = options.InjectAtDocumentEnd
                ? NativeMethods.neoastra_script_injection_time.NEOASTRA_SCRIPT_DOCUMENT_END
                : NativeMethods.neoastra_script_injection_time.NEOASTRA_SCRIPT_DOCUMENT_START,
            main_frame_only = options.MainFrameOnly ? 1u : 0u,
            isolated_world = options.IsolatedWorld ? 1u : 0u,
            world_name = worldName.View,
            binding_name = bindingName.View,
        };
        var nativeOptions = new NativeMethods.neoastra_script_options_t(raw);
        var world = options.IsolatedWorld ? (string.IsNullOrEmpty(options.WorldName) ? DefaultScriptWorld : options.WorldName) : null;
        // The binding is reserved before the native library can run the script, which may post before it is added.
        object? reservation = null;
        if (options.BindingName is { } binding && (reservation = _scriptChannels.Reserve(world!, binding)) is null)
        {
            return ValueTask.FromException<NeoUserScript>(new InvalidOperationException("The world of the view already has a script with this binding."));
        }

        var operation = new NativeOperation<NeoUserScript>(cancellationToken, new ScriptRequest(this, world, options.BindingName, options.MessageHandler, reservation));
        NativeMethods.neoastra_operation_t nativeOperation = default;
        NativeMethods.neoastra_error_t error = default;
        NativeMethods.neoastra_result_t result;
        try
        {
            result = NativeMethods.neoastra_view_add_script_async(
                NativeHandle,
                nativeScript.View,
                &nativeOptions,
                (delegate* unmanaged[Cdecl]<void*, NativeMethods.neoastra_result_t, NativeMethods.neoastra_string_view_t, NativeMethods.neoastra_error_t, void>)&ScriptAdded,
                (void*)operation.Context,
                &nativeOperation,
                &error);
        }
        catch (Exception ex)
        {
            if (reservation is not null) _scriptChannels.Cancel(reservation);
            operation.FailStart(ex);
            return operation.ValueTask;
        }

        if (NativeError.Code(result) != NeoErrorCode.Success)
        {
            if (reservation is not null) _scriptChannels.Cancel(reservation);
            var info = NativeError.Read(NativeError.Code(result), error.Handle);
            if (error.Handle != 0) new SafeErrorHandle(error.Handle).Dispose();
            operation.FailStart(NativeError.CreateException(info, "add persistent script", cancellationToken));
        }
        else
        {
            operation.AttachOperation(nativeOperation.Handle);
        }

        return operation.ValueTask;
    }

    // The world of an isolated script whose options name none (neo_default_script_world of the native library).
    private const string DefaultScriptWorld = "neoastra.default";

    // Reservation is the binding that NeoScriptChannelRegistry reserved for the script, when it has one.
    private sealed record ScriptRequest(NeoAstra View, string? WorldName, string? BindingName,
        EventHandler<NeoScriptMessageReceivedEventArgs>? MessageHandler, object? Reservation);

    // A binding needs a native library that reads it: an older one would refuse its options as invalid, and must never be
    // asked to run the script without it.
    internal static NotSupportedException? CheckScriptChannelSupport(NeoRuntimeInfo runtime, NeoScriptOptions options) =>
        options.BindingName is not null && !runtime.HasScriptWorldChannels
            ? new NotSupportedException("The loaded native library has no script bindings of isolated worlds (NeoCapability.ScriptWorldChannel).")
            : null;

    internal void UnregisterScriptChannel(NeoUserScript script)
    {
        if (script.WorldName is { } world && script.BindingName is { } binding) _scriptChannels.Remove(world, binding, script);
    }

    // Must run on the UI thread.
    internal unsafe void PostScriptMessage(string identifier, string message)
    {
        ThrowIfDisposed();
        using var nativeIdentifier = new Utf8String(identifier);
        using var nativeMessage = new Utf8String(message);
        NativeMethods.neoastra_error_t error = default;
        NativeMethods.neoastra_result_t result;
        try
        {
            result = NativeMethods.neoastra_view_post_script_message(NativeHandle, nativeIdentifier.View, nativeMessage.View, &error);
        }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("The loaded native library has no script bindings of isolated worlds.", exception);
        }

        NativeError.ThrowIfFailed(result, error, "post script message", CancellationToken.None);
    }

    private void DispatchScriptMessage(NativeMethods.neoastra_event value, Uri? origin)
    {
        // The world and the binding are those of the native registration, which names the one script that owns them.
        var world = Utf8String.Decode(value.text2);
        var binding = Utf8String.Decode(value.text3);
        if (string.IsNullOrEmpty(world) || string.IsNullOrEmpty(binding) || (value.value & 1) == 0) return;
        var message = new NeoScriptMessageReceivedEventArgs(Utf8String.Decode(value.text), origin, world, binding);
        if (_scriptChannels.Route(world, binding, message) is { } script) script.RaiseMessageReceived(message);
    }

    /// <summary>Posts a JSON value to web content.</summary>
    /// <param name="json">A complete JSON value.</param>
    /// <param name="cancellationToken">Cancels the call before it is submitted.</param>
    /// <returns>A completed task after the backend accepts the message.</returns>
    /// <exception cref="JsonException"><paramref name="json"/> is not valid JSON, or, while the page has a transport session, not a JSON object no deeper than <see cref="NeoTransportOptions.MaximumJsonDepth"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="json"/> is not valid UTF-16, or its transport envelope exceeds <see cref="NeoAstraOptions.MaximumMessageSize"/>.</exception>
    /// <exception cref="ObjectDisposedException">The view was disposed.</exception>
    /// <exception cref="NeoAstraException">The backend refused the message.</exception>
    public ValueTask PostMessageAsync(string json, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(json);
        cancellationToken.ThrowIfCancellationRequested();
        // The JSON is validated once, as UTF-8, and its envelope is written around it in the same pooled buffer.
        var frame = NeoTransportFrame.FromString(json);
        try
        {
            var message = _transport is { } transport ? transport.WrapOutbound(frame) : Validated(frame);
            PostNativeMessages(NativeHandle, new ReadOnlySpan<ReadOnlyMemory<byte>>(in message), "post web message", cancellationToken);
        }
        finally
        {
            frame.Release();
        }
        return ValueTask.CompletedTask;

        static ReadOnlyMemory<byte> Validated(NeoTransportFrame frame)
        {
            NeoTransportCoordinator.ValidateJson(frame.Span);
            return frame.Memory;
        }
    }

    /// <summary>
    /// Posts frames that a transport document session of this view wrote itself to its document, in order, in one turn
    /// of the UI thread: an RPC session sends what it has queued this way instead of one dispatcher round trip per frame.
    /// The frames are valid JSON objects already, so they are not parsed again here: their envelope is written around
    /// them in their own buffers, and the native library reads them there. Runs on the UI thread.
    /// </summary>
    /// <param name="documentSessionId">The document session that wrote the frames.</param>
    /// <param name="frames">Complete JSON objects, in the order they are posted. They stay the caller's, who releases them.</param>
    /// <returns>
    /// Whether the session is closed, in which case nothing was posted; otherwise, the frames that were not posted
    /// because their envelope exceeds <see cref="NeoAstraOptions.MaximumMessageSize"/>. Every other frame was posted.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The view was disposed.</exception>
    /// <exception cref="NeoAstraException">The backend refused a message; the frames before it were posted.</exception>
    internal NeoTrustedPostResult PostTrustedMessages(string documentSessionId, IReadOnlyList<NeoTransportFrame> frames)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(documentSessionId);
        ArgumentNullException.ThrowIfNull(frames);
        return PostTrustedFrames(_transport, documentSessionId, frames, _postMessages ??= messages => PostNativeMessages(NativeHandle, messages, "post web message", CancellationToken.None));
    }

    // Posts complete messages in order; a failure throws, and the messages before it were posted.
    internal delegate void NeoMessagePost(ReadOnlySpan<ReadOnlyMemory<byte>> messages);

    internal static NeoTrustedPostResult PostTrustedFrames(NeoTransportCoordinator? transport, string documentSessionId, IReadOnlyList<NeoTransportFrame> frames, NeoMessagePost post)
    {
        if (transport is null) return new(SessionClosed: true, null);
        List<int>? rejected = null;
        var envelopes = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(Math.Max(frames.Count, 1));
        var count = 0;
        try
        {
            for (var index = 0; index < frames.Count; index++)
            {
                switch (transport.WrapOutboundTrusted(documentSessionId, frames[index], out var envelope))
                {
                    case NeoTransportOutboundStatus.Wrapped:
                        envelopes[count++] = envelope;
                        break;
                    case NeoTransportOutboundStatus.TooLarge:
                        (rejected ??= []).Add(index);
                        break;
                    default:
                        post(envelopes.AsSpan(0, count));
                        return new(SessionClosed: true, rejected);
                }
            }
            post(envelopes.AsSpan(0, count));
            return new(SessionClosed: false, rejected);
        }
        finally
        {
            // The pooled array keeps no reference to the frames.
            envelopes.AsSpan(0, count).Clear();
            ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(envelopes);
        }
    }

    /// <summary>Reloads the current document.</summary>
    public void Reload() => Reload(ignoreCache: false);

    /// <summary>Reloads the current document, optionally without using the cache.</summary>
    /// <param name="ignoreCache">Whether the document and its resources are fetched again instead of being taken from the cache.</param>
    /// <exception cref="ObjectDisposedException">The view was disposed.</exception>
    /// <exception cref="NeoAstraException">The backend refused the reload.</exception>
    public void Reload(bool ignoreCache)
    {
        ThrowIfDisposed();
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_reload(NativeHandle, ignoreCache ? 1u : 0u), default, "reload");
    }

    /// <summary>Stops the current navigation.</summary>
    public void Stop()
    {
        ThrowIfDisposed();
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_stop(NativeHandle), default, "stop navigation");
    }

    /// <summary>Navigates backward in history.</summary>
    /// <exception cref="ObjectDisposedException">The view was disposed.</exception>
    /// <exception cref="InvalidOperationException"><see cref="NeoBrowserFeatures.HistoryNavigation"/> is off for the view.</exception>
    public void GoBack()
    {
        ThrowIfDisposed();
        ThrowIfHistoryNavigationOff();
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_go_back(NativeHandle), default, "go back");
    }

    /// <summary>Navigates forward in history.</summary>
    /// <exception cref="ObjectDisposedException">The view was disposed.</exception>
    /// <exception cref="InvalidOperationException"><see cref="NeoBrowserFeatures.HistoryNavigation"/> is off for the view.</exception>
    public void GoForward()
    {
        ThrowIfDisposed();
        ThrowIfHistoryNavigationOff();
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_go_forward(NativeHandle), default, "go forward");
    }

    // Whether the view refuses to load the documents of its history, as NeoBrowserFeatures.HistoryNavigation asked.
    internal bool IsHistoryNavigationOff => _historyNavigationOff;

    private void ThrowIfHistoryNavigationOff()
    {
        if (_historyNavigationOff) throw new InvalidOperationException("History navigation is turned off for this view (NeoBrowserFeatures.HistoryNavigation).");
    }

    /// <summary>Resets page zoom to 100 percent.</summary>
    public void ResetZoom() => ZoomFactor = 1d;

    /// <summary>Moves the engine's pointer over a point of the main viewport, in CSS pixels, without moving the system cursor.</summary>
    /// <returns><see langword="false"/> where the engine takes no such input or the view cannot take it now.</returns>
    internal bool TryMovePointer(double x, double y)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        try { return NativeMethods.neoastra_view_move_pointer(NativeHandle, x, y).Value == NativeMethods.neoastra_result.NEOASTRA_OK; }
        catch (EntryPointNotFoundException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>Opens the engine's DevTools for this view.</summary>
    /// <remarks>
    /// WKWebView on macOS has no public inspector-opening API, so this method throws <see cref="NotSupportedException"/>.
    /// Opt in with <see cref="NeoBrowserFeatures.DevTools"/> and use Safari's Develop menu (macOS 13.3 or later),
    /// or the local Inspect Element context-menu item where WebKit provides it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">DevTools are disabled for this view.</exception>
    /// <exception cref="NotSupportedException">The active engine offers no way to open DevTools programmatically.</exception>
    public void OpenDevTools()
    {
        ThrowIfDisposed();
        try
        {
            NativeError.ThrowIfFailed(NativeMethods.neoastra_view_open_devtools(NativeHandle), default, "open DevTools");
        }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("The loaded native library cannot open DevTools.", exception);
        }
    }

    /// <summary>Captures an image of what this view currently shows.</summary>
    /// <param name="options">The capture options, or <see langword="null"/> for a PNG image of the visible viewport.</param>
    /// <param name="cancellationToken">Cancels the managed wait and requests native cancellation.</param>
    /// <returns>The encoded image.</returns>
    /// <remarks>
    /// The view has to be drawn to be captured: on Windows a view whose window is hidden fails with
    /// <see cref="InvalidOperationException"/>, as does a view on Android that is not laid out yet, and other backends may
    /// not complete for such a view, so pass a cancellation token that bounds the wait.
    /// </remarks>
    /// <exception cref="ArgumentException">The options are inconsistent, or the region is outside the visible viewport.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The format or the quality of the options is out of range.</exception>
    /// <exception cref="InvalidOperationException">The view cannot be captured in its current state.</exception>
    /// <exception cref="NotSupportedException">The active backend or the loaded native library has no such capture.</exception>
    /// <exception cref="NeoAstraException">The browser engine failed to capture or encode the view.</exception>
    public unsafe ValueTask<NeoCapturedImage> CaptureAsync(NeoCaptureOptions? options = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        options ??= new NeoCaptureOptions();
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var region = options.Region ?? default;
        var raw = new NativeMethods.neoastra_capture_options
        {
            size = (uint)sizeof(NativeMethods.neoastra_capture_options),
            version = 1,
            format = (NativeMethods.neoastra_capture_format)options.Format,
            quality = options.Format == NeoCaptureFormat.Jpeg ? (uint)(options.Quality ?? 0) : 0u,
            full_page = options.FullPage ? 1u : 0u,
            region = new NativeMethods.neoastra_rect { x = region.X, y = region.Y, width = region.Width, height = region.Height },
        };
        var nativeOptions = new NativeMethods.neoastra_capture_options_t(raw);
        var operation = new NativeOperation<NeoCapturedImage>(cancellationToken, options.Format);
        NativeMethods.neoastra_operation_t nativeOperation = default;
        NativeMethods.neoastra_error_t error = default;
        NativeMethods.neoastra_result_t result;
        try
        {
            result = NativeMethods.neoastra_view_capture_async(
                NativeHandle,
                &nativeOptions,
                (delegate* unmanaged[Cdecl]<void*, NativeMethods.neoastra_result_t, NativeMethods.neoastra_buffer_t, NativeMethods.neoastra_error_t, void>)&CaptureCompleted,
                (void*)operation.Context,
                &nativeOperation,
                &error);
        }
        catch (EntryPointNotFoundException exception)
        {
            operation.FailStart(new NotSupportedException("The loaded native library cannot capture a view.", exception));
            return operation.ValueTask;
        }
        catch (Exception ex)
        {
            operation.FailStart(ex);
            return operation.ValueTask;
        }

        if (NativeError.Code(result) != NeoErrorCode.Success)
        {
            var info = NativeError.Read(NativeError.Code(result), error.Handle);
            if (error.Handle != 0) new SafeErrorHandle(error.Handle).Dispose();
            operation.FailStart(NativeError.CreateException(info, "capture view", cancellationToken));
        }
        else
        {
            operation.AttachOperation(nativeOperation.Handle);
        }

        return operation.ValueTask;
    }

    /// <summary>Gets a typed borrowed native browser handle.</summary>
    /// <param name="kind">The requested backend handle kind.</param>
    /// <returns>A borrowed native handle valid while this view remains alive.</returns>
    public unsafe NeoNativeHandle GetNativeHandle(NeoNativeHandleKind kind)
    {
        ThrowIfDisposed();
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var raw = new NativeMethods.neoastra_native_handle
        {
            size = (uint)sizeof(NativeMethods.neoastra_native_handle),
            version = 1,
            kind = (NativeMethods.neoastra_native_handle_kind)kind,
        };
        var native = new NativeMethods.neoastra_native_handle_t(raw);
        NativeError.ThrowIfFailed(
            NativeMethods.neoastra_view_get_native_handle(NativeHandle, (NativeMethods.neoastra_native_handle_kind)kind, &native),
            default,
            "get web view native handle");
        return new NeoNativeHandle((NeoNativeHandleKind)native.Value.kind.Value, (nint)native.Value.value);
    }

    /// <summary>Unregisters events and releases the native view reference.</summary>
    /// <returns>A completed value task.</returns>
    public unsafe ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _transport?.Close("view_disposed");
        _scriptChannels.Clear();
        try { Disposing?.Invoke(); } catch { }
        NativeDropReceived = null;
        NativeNavigationStarted = null;
        Disposing = null;
        WindowMoved = null;
        Environment.Application.UnregisterView(this);
        try
        {
            bool unregisterKeyChords;
            lock (_keyChordSync)
            {
                _keyChordPressed = null;
                unregisterKeyChords = _keyChordsRegistered;
                _keyChordsRegistered = false;
            }

            // Outside the lock: on another thread, this waits for a chord that the UI thread is raising, whose handler may take it.
            if (unregisterKeyChords) NativeMethods.neoastra_view_set_key_chord_callback(new(_handle.DangerousGetHandle()), default, null);
            NativeMethods.neoastra_view_set_event_callback(new(_handle.DangerousGetHandle()), default, null);
        }
        catch
        {
            // Release remains required if the backend is shutting down.
        }

        if (_eventRoot.IsAllocated) _eventRoot.Free();
        _handle.Dispose();
        return ValueTask.CompletedTask;
    }

    internal NeoEnvironment Environment { get; }

    internal NeoProfile? Profile { get; }

    /// <summary>Gets the immutable application-unique label assigned at creation, or <see langword="null"/> when none was assigned.</summary>
    public string? ViewLabel => _viewLabel;

    /// <summary>Gets the window that hosts this view, or <see langword="null"/> when the view was created in a native parent of the application (<see cref="NeoAstraHost.FromNativeParent"/> and the other <c>From</c> methods of <see cref="NeoAstraHost"/>).</summary>
    /// <remarks>
    /// A view keeps its window until <see cref="PlaceOver"/> moves it to the window of another view, so a view reported by an event,
    /// such as the <see cref="NeoPageDragEndedEventArgs.TargetView"/> of a page drag dropped on another window, leads to that window.
    /// </remarks>
    public NeoWindow? Window => _window;

    internal NeoTransportSessionSnapshot? TransportSession => _transport?.CurrentSession;

    internal TimeSpan DecisionTimeout => _decisionTimeout;

    // Identifies the per-view RPC services of this view instance, without keeping the view alive: a view created later
    // with the same label gets services of its own.
    internal object RpcServiceScope => Volatile.Read(ref _rpcServiceScope) ?? Interlocked.CompareExchange(ref _rpcServiceScope, new object(), null) ?? _rpcServiceScope!;

    // Browser automation answers the dialogs of the views it drives; the handler of the application stays in place
    // and gets the dialogs back when automation lets go of the view.
    internal Func<NeoScriptDialogRequest, ValueTask<NeoScriptDialogDecision>>? AutomationScriptDialogRequested { get; set; }

    internal bool TransportEnabled => _transport is not null;

    internal event Action<NeoTransportApplicationMessage>? TransportApplicationMessageReceived;

    internal event Action<NeoTransportSessionSnapshot?>? TransportSessionChanged;

    internal event Action<int, IReadOnlyList<string>, NeoPoint>? NativeDropReceived;

    internal event Action? NativeNavigationStarted;

    internal event Action? Disposing;

    internal void ApplyBrowserFeatures(NeoBrowserFeatures features)
    {
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_BROWSER_ACCELERATOR_KEYS, features.AcceleratorKeys);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_DEFAULT_CONTEXT_MENUS, features.ContextMenus);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_DEVTOOLS, features.DevTools);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_STATUS_BAR, features.StatusBar);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_ZOOM_CONTROLS, features.ZoomControls);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_DEFAULT_SCRIPT_DIALOGS, features.ScriptDialogs);
        Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS, features.TabFocusesLinks);
        // The view counts its history navigation as off only once the native library has taken the setting.
        if (Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION, features.HistoryNavigation))
        {
            _historyNavigationOff = features.HistoryNavigation == false;
        }

        // The view counts its peer connections as off only once the engine has taken the setting; a refusal leaves them as they were.
        if (Apply(NativeMethods.neoastra_view_setting.NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS, features.PeerConnections))
        {
            _peerConnectionsOff = features.PeerConnections == false;
        }

        bool Apply(NativeMethods.neoastra_view_setting setting, bool? enabled)
        {
            if (enabled is not { } value) return false;
            try
            {
                NativeError.ThrowIfFailed(NativeMethods.neoastra_view_set_setting(NativeHandle, setting, value ? 1u : 0u), default, "set browser feature");
                return true;
            }
            catch (Exception exception) when (exception is NotSupportedException or ArgumentException or EntryPointNotFoundException)
            {
                // The engine has no such feature to switch, or the native library predates the setting.
                return false;
            }
        }
    }

    // Turns the engine's own script dialogs off so that every dialog reaches the decision event. The setting belongs to
    // the UI thread, while a handler may be assigned from any thread.
    internal void RouteScriptDialogsToHost()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var dispatcher = Environment.Application.Dispatcher;
        if (dispatcher.CheckAccess()) Apply();
        else
        {
            try { dispatcher.Post(Apply); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // The application is shutting down; no dialog will be raised for this view.
            }
        }

        void Apply()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                ApplyBrowserFeatures(new NeoBrowserFeatures { ScriptDialogs = false });
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or NeoAstraException)
            {
                // The view is going away, or the engine refused the switch; its own dialogs then stay as they are.
            }
        }
    }

    internal async ValueTask InitializeTransportAsync(CancellationToken cancellationToken)
    {
        if (_transport is null) return;
        using var stream = typeof(NeoAstra).Assembly.GetManifestResourceStream("NeoAstra.Transport.transport-bootstrap.js")
            ?? throw new InvalidOperationException("The NeoAstra transport bootstrap resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        cancellationToken.ThrowIfCancellationRequested();
        var source = reader.ReadToEnd();
        _transportScript = await AddScriptAsync(_transport.CreateBootstrapScript(source), new NeoScriptOptions { MainFrameOnly = false }, cancellationToken);
    }

    internal void NotifyApplicationShutdown() => _transport?.Close("application_shutdown");

    // Must run on the UI thread, like every other transport entry point.
    internal bool CloseTransportSession(string documentSessionId, string reason) => _transport?.CloseSession(documentSessionId, reason) ?? false;

    internal NativeMethods.neoastra_view_t NativeHandle
    {
        get
        {
            ThrowIfDisposed();
            return new(_handle.DangerousGetHandle());
        }
    }

    private unsafe void RegisterEventCallback()
    {
        _eventRoot = GCHandle.Alloc(this);
        var result = NativeMethods.neoastra_view_set_event_callback(
            new(_handle.DangerousGetHandle()),
            (delegate* unmanaged[Cdecl]<void*, NativeMethods.neoastra_event_t*, void>)&ViewEvent,
            (void*)GCHandle.ToIntPtr(_eventRoot));
        if (NativeError.Code(result) != NeoErrorCode.Success)
        {
            _eventRoot.Free();
            _handle.Dispose();
            NativeError.ThrowIfFailed(result, default, "register web view events");
        }
    }

    private void DispatchEvent(NativeMethods.neoastra_event value)
    {
        var type = value.header.Value.type.Value;
        var uri = DecodeUri(value.uri);
        switch (type)
        {
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NAVIGATION_REQUESTED:
                HandleNavigationDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_PERMISSION_REQUESTED:
                HandlePermissionDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_DOWNLOAD_REQUESTED:
                HandleDownloadDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NEW_WINDOW_REQUESTED:
                HandleNewWindowDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_SCRIPT_DIALOG_REQUESTED:
                HandleScriptDialogDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_FILE_CHOOSER_REQUESTED:
                HandleFileChooserDecision(value);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_AUTHENTICATION_REQUESTED:
                HandleAuthenticationDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_CLIENT_CERTIFICATE_REQUESTED:
                HandleClientCertificateDecision(value);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_CERTIFICATE_ERROR:
                HandleTlsErrorDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_FULLSCREEN_REQUESTED:
                HandleFullscreenDecision(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_DOWNLOAD_STARTED:
                RaiseDownloadEvent(value, DownloadStarted, false);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_DOWNLOAD_PROGRESS_CHANGED:
                RaiseDownloadEvent(value, DownloadProgressChanged, false);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_DOWNLOAD_COMPLETED:
                RaiseDownloadEvent(value, DownloadCompleted, true);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NAVIGATION_STARTED:
                _transport?.NavigationStarted();
                NotifyNativeNavigationStarted();
                _source = uri ?? _source;
                _isLoading = true;
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NAVIGATION_COMMITTED:
                _transport?.NavigationCommitted();
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NAVIGATION_COMPLETED:
                _source = uri ?? _source;
                _isLoading = false;
                _transport?.NavigationCompleted(succeeded: true);
                RaiseNavigationCompleted(new NeoNavigationCompletedEventArgs(_source, true, NeoErrorCode.Success, value.native_code, value.header.Value.sequence));
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_NAVIGATION_FAILED:
                _isLoading = false;
                _transport?.NavigationCompleted(succeeded: false);
                RaiseNavigationCompleted(new NeoNavigationCompletedEventArgs(uri ?? _source, false, (NeoErrorCode)(int)value.value, value.native_code, value.header.Value.sequence));
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_SOURCE_CHANGED:
                _source = uri;
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_TITLE_CHANGED:
                _title = Utf8String.Decode(value.text);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_HISTORY_CHANGED:
                _canGoBack = (value.value & 1) != 0;
                _canGoForward = (value.value & 2) != 0;
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_MESSAGE_RECEIVED:
                if ((value.value & (1UL << 63)) != 0)
                {
                    if (((value.value >> 56) & 0x7f) == PageDragEndedKind)
                    {
                        RaisePageDragEnded(value);
                        break;
                    }
                    var count = value.value & 0x00ff_ffff_ffff_ffffUL;
                    if (count is < 1 or > 256 || value.text.Value.length is 0 or > 1024 * 1024) break;
                    var nativePaths = Utf8String.Decode(value.text).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    if ((ulong)nativePaths.Length != count || nativePaths.Any(static path => Encoding.UTF8.GetByteCount(path) > 32768)) break;
                    DispatchNativeDrop((int)((value.value >> 56) & 0x7f), nativePaths, new NeoPoint(value.bounds.Value.x, value.bounds.Value.y));
                }
                else DispatchWebMessage(Utf8String.Bytes(value.text), uri, (value.value & 1) != 0);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED:
                DispatchScriptMessage(value, uri);
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED:
                try { ExternalOpenCompleted?.Invoke(this, DecodeExternalOpen(uri, value.value, value.native_code)); } catch { }
                break;
            case NativeMethods.neoastra_event_type.NEOASTRA_EVENT_WEB_PROCESS_TERMINATED:
                NotifyTransportOfProcessFailure(_transport, value.value);
                try { ProcessFailed?.Invoke(this, DecodeProcessFailure(value.value, value.native_code, Utf8String.Decode(value.text))); } catch { }
                break;
        }
    }

    internal void DispatchNativeFileDrop(IReadOnlyList<string> paths, NeoPoint position) => DispatchNativeDrop(2, paths, position);

    internal void DispatchNativeDrop(int kind, IReadOnlyList<string> values, NeoPoint position)
    {
        if (kind is < 0 or > 2 || values.Count is < 1 or > 256) return;
        try { NativeDropReceived?.Invoke(kind, values, position); } catch { }
    }

    internal void NotifyNativeNavigationStarted() { try { NativeNavigationStarted?.Invoke(); } catch { } }

    // The end of a page drag is a native drop of its own kind: the outcome in bits 0-3 of the value, the effect in bits
    // 4-7, the data of the drag as text, the pointer as position, and the native view that took the drop as second value.
    private const ulong PageDragEndedKind = 3;

    private void RaisePageDragEnded(NativeMethods.neoastra_event value) =>
        RaisePageDragEnded(value.value, value.value2, new NeoPoint(value.bounds.Value.x, value.bounds.Value.y), Utf8String.Decode(value.text));

    internal void RaisePageDragEnded(ulong value, ulong nativeTargetView, NeoPoint screenPosition, string data)
    {
        if (PageDragEnded is not { } handler) return;
        var args = new NeoPageDragEndedEventArgs(
            DecodePageDragOutcome(value),
            DecodeDropEffect(value),
            nativeTargetView == 0 ? null : FindRegisteredView(nativeTargetView),
            screenPosition,
            DecodePageDragItems(data));
        try { handler(this, args); } catch { }
    }

    // The address of the native view, by which the native library names the view that took the drop of a page drag.
    internal ulong NativeViewIdentity => (ulong)_handle.DangerousGetHandle();

    private NeoAstra? FindRegisteredView(ulong nativeView)
    {
        foreach (var view in Environment.Application.GetRegisteredViews())
        {
            if (view.NativeViewIdentity == nativeView) return view;
        }
        return null;
    }

    internal static NeoPageDragOutcome DecodePageDragOutcome(ulong value) =>
        (value & 15) switch
        {
            0 => NeoPageDragOutcome.Canceled,
            2 => NeoPageDragOutcome.DroppedOnView,
            3 => NeoPageDragOutcome.DroppedOnOtherApplication,
            _ => NeoPageDragOutcome.NotDropped,
        };

    // The effect is the one of OLE, DROPEFFECT_COPY, _MOVE, or _LINK; a target that answered several is taken by the first.
    internal static NeoDropEffect DecodeDropEffect(ulong value)
    {
        var effect = (value >> 4) & 15;
        return (effect & 1) != 0 ? NeoDropEffect.Copy : (effect & 2) != 0 ? NeoDropEffect.Move : (effect & 4) != 0 ? NeoDropEffect.Link : NeoDropEffect.None;
    }

    // The "data" of the DevTools drag event that reported the drag: its items, each a MIME type and its data.
    internal static IReadOnlyList<NeoPageDragItem> DecodePageDragItems(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
            var result = new List<NeoPageDragItem>(items.GetArrayLength());
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("mimeType", out var type) && type.ValueKind == JsonValueKind.String &&
                    item.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                {
                    result.Add(new NeoPageDragItem(type.GetString()!, data.GetString()!));
                }
            }
            return result.AsReadOnly();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A message of the page, as the UTF-8 of the native event, which lives until this returns. The transport authenticates
    // it in place; an application frame is copied once, into a pooled buffer that its consumer owns and parses off the UI
    // thread. A string is made only for the handlers of MessageReceived, when there are any.
    internal void DispatchWebMessage(ReadOnlySpan<byte> message, Uri? sourceOrigin, bool isMainFrame)
    {
        // The native library gives the UTF-8 it checked or encoded itself. Anything else is read as a string of it read,
        // with replacement characters, so that no consumer meets bytes that are not UTF-8.
        if (!Utf8.IsValid(message)) message = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(message));
        var result = _transport?.Receive(message) ?? new NeoTransportReceiveResult(NeoTransportReceiveKind.Legacy);
        if (result.Kind == NeoTransportReceiveKind.Consumed) return;
        var delivered = result.Kind == NeoTransportReceiveKind.Application ? message.Slice(result.FrameStart, result.FrameLength) : message;
        if (result.Kind == NeoTransportReceiveKind.Application && _transport?.CurrentSession is { } session && TransportApplicationMessageReceived is { } received)
        {
            if (received.HasSingleTarget) Deliver(received, delivered, session, sourceOrigin, isMainFrame);
            else foreach (var consumer in received.GetInvocationList()) Deliver((Action<NeoTransportApplicationMessage>)consumer, delivered, session, sourceOrigin, isMainFrame);
        }
        if (MessageReceived is { } handler)
        {
            try { handler(this, new NeoWebMessageReceivedEventArgs(Encoding.UTF8.GetString(delivered), sourceOrigin, isMainFrame)); } catch { }
        }

        // Each consumer gets a frame of its own, which it releases.
        static void Deliver(Action<NeoTransportApplicationMessage> consumer, ReadOnlySpan<byte> frame, NeoTransportSessionSnapshot session, Uri? sourceOrigin, bool isMainFrame)
        {
            try { consumer(new NeoTransportApplicationMessage(NeoTransportFrame.CopyOf(frame), session, sourceOrigin, isMainFrame)); }
            catch
            {
                // Internal protocol consumers are isolated from the native callback boundary.
            }
        }
    }

    private void OnTransportSessionChanged(NeoTransportSessionSnapshot? session)
    {
        try { TransportSessionChanged?.Invoke(session); } catch { }
    }

    // The transport also posts the close of its session while the view is being disposed, before the native view is
    // released, so it checks the native handle rather than the disposal of the view.
    private void SendRawMessage(string json)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        PostNativeMessage(new(_handle.DangerousGetHandle()), json, "post transport message");
    }

    private static unsafe void PostNativeMessage(NativeMethods.neoastra_view_t view, string json, string operation)
    {
        using var nativeJson = new Utf8String(json);
        NativeMethods.neoastra_error_t error = default;
        var result = NativeMethods.neoastra_view_post_message(view, nativeJson.View, 1, &error);
        NativeError.ThrowIfFailed(result, error, operation, CancellationToken.None);
    }

    // The native library reads each message where it lies, during the call, and keeps no pointer to it. One that has
    // neoastra_view_post_messages takes them in batches, which WebKit dispatches with one script each: a batch holds at most
    // MaximumPostedBatch messages and MaximumPostedBatchBytes of them, or one larger message, so that the script WebKit
    // builds stays bounded. Any other native library takes them one by one.
    private void PostNativeMessages(NativeMethods.neoastra_view_t view, ReadOnlySpan<ReadOnlyMemory<byte>> messages, string operation, CancellationToken cancellationToken)
    {
        if (!_postsBatches)
        {
            PostNativeMessagesOneByOne(view, messages, operation, cancellationToken);
            return;
        }
        while (!messages.IsEmpty)
        {
            var count = 1;
            var bytes = (long)messages[0].Length;
            while (count < messages.Length && count < MaximumPostedBatch && bytes + messages[count].Length <= MaximumPostedBatchBytes) bytes += messages[count++].Length;
            try
            {
                PostNativeBatch(view, messages[..count], operation, cancellationToken);
            }
            catch (EntryPointNotFoundException)
            {
                // The library said it has the batch export and has not: nothing of this batch was posted.
                _postsBatches = false;
                PostNativeMessagesOneByOne(view, messages, operation, cancellationToken);
                return;
            }
            messages = messages[count..];
        }
    }

    private const int MaximumPostedBatch = 256;
    private const long MaximumPostedBatchBytes = 4 * 1024 * 1024;

    private static unsafe void PostNativeBatch(NativeMethods.neoastra_view_t view, ReadOnlySpan<ReadOnlyMemory<byte>> messages, string operation, CancellationToken cancellationToken)
    {
        var views = stackalloc NativeMethods.neoastra_string_view_t[messages.Length];
        var handles = ArrayPool<System.Buffers.MemoryHandle>.Shared.Rent(messages.Length);
        var pinned = 0;
        try
        {
            for (; pinned < messages.Length; pinned++)
            {
                handles[pinned] = messages[pinned].Pin();
                views[pinned] = Utf8String.ViewOf((byte*)handles[pinned].Pointer, messages[pinned].Length);
            }
            NativeMethods.neoastra_error_t error = default;
            uint posted;
            var result = NativeMethods.neoastra_view_post_messages(view, views, (uint)messages.Length, 1, &posted, &error);
            NativeError.ThrowIfFailed(result, error, operation, cancellationToken);
        }
        finally
        {
            for (var index = 0; index < pinned; index++) handles[index].Dispose();
            handles.AsSpan(0, pinned).Clear();
            ArrayPool<System.Buffers.MemoryHandle>.Shared.Return(handles);
        }
    }

    private static unsafe void PostNativeMessagesOneByOne(NativeMethods.neoastra_view_t view, ReadOnlySpan<ReadOnlyMemory<byte>> messages, string operation, CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            fixed (byte* data = message.Span)
            {
                NativeMethods.neoastra_error_t error = default;
                var result = NativeMethods.neoastra_view_post_message(view, Utf8String.ViewOf(data, message.Length), 1, &error);
                NativeError.ThrowIfFailed(result, error, operation, cancellationToken);
            }
        }
    }

    private void RaiseTransportDiagnostic(NeoTransportDiagnosticEventArgs value)
    {
        try { TransportDiagnostic?.Invoke(this, value); } catch { }
    }

    // A status this version does not know is one that did not open the address.
    internal static NeoExternalOpenCompletedEventArgs DecodeExternalOpen(Uri? uri, ulong value, long nativeCode) =>
        new(uri, value <= (ulong)NeoExternalOpenStatus.Failed ? (NeoExternalOpenStatus)(int)value : NeoExternalOpenStatus.Failed, nativeCode);

    // NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT of native/include/neoastra.h: the failed process was not the one of the
    // main document (a GPU or other helper process, or the renderer of subframes only), or that renderer only stopped
    // answering. A native library from before the bit reports every failure as one that ended the document.
    private const ulong ProcessFailureDocumentIntact = 1UL << 35;

    // A failure that ended the main document ends its transport session, and the view stays ready for the document of a
    // reload; any other failure leaves the running document and its session alone.
    internal static void NotifyTransportOfProcessFailure(NeoTransportCoordinator? transport, ulong value)
    {
        if ((value & ProcessFailureDocumentIntact) == 0) transport?.RendererLost();
    }

    internal static NeoProcessFailedEventArgs DecodeProcessFailure(ulong value, long nativeCode, string? description)
    {
        const ulong kindMask = 0xffff_ffff;
        const ulong crashed = 1UL << 32;
        const ulong recreateView = 1UL << 33;
        const ulong restartApplication = 1UL << 34;
        var rawKind = (uint)(value & kindMask);
        var candidate = (NeoProcessFailureKind)rawKind;
        var kind = Enum.IsDefined(candidate) ? candidate : NeoProcessFailureKind.Unknown;
        var recovery = (value & restartApplication) != 0
            ? NeoProcessRecoveryAction.RestartApplication
            : (value & recreateView) != 0 ? NeoProcessRecoveryAction.RecreateView : NeoProcessRecoveryAction.None;
        return new NeoProcessFailedEventArgs(
            kind,
            (value & crashed) != 0,
            recovery,
            nativeCode,
            string.IsNullOrEmpty(description) ? null : description);
    }

    // The bits of the value of a navigation or new-window request, as native/include/neoastra.h defines them.
    private const ulong NavigationRequestMainFrame = 1UL << 0;
    private const ulong NavigationRequestUserInitiated = 1UL << 1;
    private const ulong NewWindowRequestUserInitiated = 1UL << 0;
    private const ulong RequestLinkActivated = 1UL << 2;
    private const ulong RequestLinkActivationReported = 1UL << 3;
    private const ulong NavigationRequestFrameUnknown = 1UL << 8;

    // WebKitGTK sets the bit, because it does not tell the frame of a navigation request. A native library from before the
    // bit reports the main frame there without it.
    internal static bool DecodeMainFrameKnown(ulong value) => (value & NavigationRequestFrameUnknown) == 0;

    // A backend, or a native library from before the bit existed, that does not report link activation leaves it unknown.
    internal static bool? DecodeLinkActivation(ulong value) =>
        (value & RequestLinkActivationReported) != 0 ? (value & RequestLinkActivated) != 0 : null;

    // The kind of a navigation request is a number in four bits, zero where the backend or an older native library does not
    // tell it. A number that this version does not know is a kind it cannot name.
    private const int NavigationRequestKindShift = 4;
    private const ulong NavigationRequestKindMask = 15UL << NavigationRequestKindShift;

    internal static NeoNavigationKind DecodeNavigationKind(ulong value) =>
        ((value & NavigationRequestKindMask) >> NavigationRequestKindShift) switch
        {
            1 => NeoNavigationKind.NewDocument,
            2 => NeoNavigationKind.Reload,
            3 => NeoNavigationKind.BackForward,
            _ => NeoNavigationKind.Unknown,
        };

    private void HandleNavigationDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        var handler = NavigationRequested;
        if (handler is null || value.decision.Handle == 0 || uri is null) return;
        StartDecision(value.decision.Handle, () => handler(new NeoNavigationRequest(uri, (value.value & NavigationRequestMainFrame) != 0, (value.value & NavigationRequestUserInitiated) != 0) { IsLinkActivation = DecodeLinkActivation(value.value), Kind = DecodeNavigationKind(value.value), IsMainFrameKnown = DecodeMainFrameKnown(value.value) }),
            static decision => new DecisionResponse(decision.Action), new DecisionResponse(NeoDecisionAction.Default));
    }

    // The bits of the native code of a permission request, as the native header names them.
    private const long PermissionRequestUserInitiated = 1L << 0;
    private const long PermissionRequestCanPersist = 1L << 1;

    private void HandlePermissionDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        var handler = PermissionRequested;
        if (value.decision.Handle == 0) return;
        if (handler is null)
        {
            CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Deny));
            return;
        }

        StartDecision(value.decision.Handle,
            () => handler(new NeoPermissionRequest((NeoPermissionKind)(int)value.value, uri, (value.native_code & PermissionRequestUserInitiated) != 0, (value.native_code & PermissionRequestCanPersist) != 0)),
            static decision => new DecisionResponse(decision.Action, null, decision.Persist),
            new DecisionResponse(NeoDecisionAction.Deny));
    }

    private void HandleDownloadDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = DownloadRequested;
        if (handler is null || uri is null)
        {
            CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Cancel));
            return;
        }

        var download = GetOrCreateDownload(value);
        if (download is null)
        {
            CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Cancel));
            return;
        }

        StartDecision(value.decision.Handle,
            () => handler(new NeoDownloadRequest(uri, NullIfEmpty(Utf8String.Decode(value.text)), NullIfEmpty(Utf8String.Decode(value.text2)), value.value == ulong.MaxValue ? null : checked((long)value.value), download)),
            static decision => new DecisionResponse(decision.Action, decision.DestinationPath),
            new DecisionResponse(NeoDecisionAction.Cancel));
    }

    private void HandleNewWindowDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = NewWindowRequested;
        if (handler is null)
        {
            CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Cancel));
            return;
        }

        StartDecision(value.decision.Handle,
            () => handler(new NeoNewWindowRequest(this, value.decision.Handle, uri, NullIfEmpty(Utf8String.Decode(value.text)), (value.value & NewWindowRequestUserInitiated) != 0, DecodeLinkActivation(value.value), null)),
            static decision => new DecisionResponse(decision.Action, TargetView: decision.TargetView),
            new DecisionResponse(NeoDecisionAction.Cancel));
    }

    private void HandleScriptDialogDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = AutomationScriptDialogRequested ?? ScriptDialogRequested;
        var kind = (NeoScriptDialogKind)(int)value.value;
        var safe = kind == NeoScriptDialogKind.Alert ? NeoDecisionAction.Allow : NeoDecisionAction.Cancel;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(safe)); return; }
        StartDecision(value.decision.Handle,
            () => handler(new NeoScriptDialogRequest(kind, Utf8String.Decode(value.text), NullIfEmpty(Utf8String.Decode(value.text2)), uri)),
            static decision => new DecisionResponse(decision.Action, decision.Text), new DecisionResponse(safe));
    }

    private void HandleFileChooserDecision(NativeMethods.neoastra_event value)
    {
        if (value.decision.Handle == 0) return;
        var handler = FileChooserRequested;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Cancel)); return; }
        var accepted = Utf8String.Decode(value.text).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        StartDecision(value.decision.Handle,
            () => handler(new NeoFileChooserRequest(accepted, (value.value & 1) != 0)),
            static decision => new DecisionResponse(decision.Action, Paths: decision.Paths), new DecisionResponse(NeoDecisionAction.Cancel));
    }

    private void HandleAuthenticationDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = AuthenticationRequested;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Default)); return; }
        var realm = NullIfEmpty(Utf8String.Decode(value.text2));
        var scheme = NullIfEmpty(Utf8String.Decode(value.text3));
        if (scheme is null && realm is not null)
        {
            var separator = realm.IndexOf(' ');
            scheme = separator > 0 ? realm[..separator] : realm;
        }
        StartDecision(value.decision.Handle,
            () => handler(new NeoAuthenticationRequest(uri?.Host ?? Utf8String.Decode(value.text), value.native_code != 0 ? checked((int)value.native_code) : uri?.Port ?? 0, realm, scheme, uri)),
            static decision => new DecisionResponse(decision.Action, decision.UserName, SecondaryText: decision.Password), new DecisionResponse(NeoDecisionAction.Default));
    }

    private void HandleClientCertificateDecision(NativeMethods.neoastra_event value)
    {
        if (value.decision.Handle == 0) return;
        var handler = ClientCertificateRequested;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Default)); return; }
        StartDecision(value.decision.Handle,
            () => handler(new NeoClientCertificateRequest(Utf8String.Decode(value.text), checked((int)value.native_code), checked((int)value.value), (value.value2 & 1) != 0)),
            static decision => new DecisionResponse(decision.Action, SelectedIndex: decision.SelectedIndex), new DecisionResponse(NeoDecisionAction.Default));
    }

    private void HandleTlsErrorDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = TlsErrorRequested;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Deny)); return; }
        StartDecision(value.decision.Handle,
            () => handler(new NeoTlsErrorRequest(uri, NullIfEmpty(Utf8String.Decode(value.text2)), value.native_code)),
            static decision => new DecisionResponse(decision.Action), new DecisionResponse(NeoDecisionAction.Deny));
    }

    private void HandleFullscreenDecision(NativeMethods.neoastra_event value, Uri? uri)
    {
        if (value.decision.Handle == 0) return;
        var handler = FullscreenRequested;
        if (handler is null) { CompleteImmediate(value.decision.Handle, new DecisionResponse(NeoDecisionAction.Deny)); return; }
        StartDecision(value.decision.Handle,
            () => handler(new NeoFullscreenRequest((value.value & 1) != 0, uri)),
            static decision => new DecisionResponse(decision.Action), new DecisionResponse(NeoDecisionAction.Deny));
    }

    private void StartDecision<T>(nint nativeDecision, Func<ValueTask<T>> handler, Func<T, DecisionResponse> convert, DecisionResponse safeDefault)
    {
        NativeMethods.neoastra_decision_retain(new(nativeDecision));
        var handle = new SafeDecisionHandle(nativeDecision);
        var result = NativeMethods.neoastra_decision_defer(new(nativeDecision));
        if (NativeError.Code(result) != NeoErrorCode.Success)
        {
            handle.Dispose();
            return;
        }

        _ = RunDecisionAsync(handle, handler, convert, safeDefault);
    }

    private async Task RunDecisionAsync<T>(SafeDecisionHandle decision, Func<ValueTask<T>> handler, Func<T, DecisionResponse> convert, DecisionResponse safeDefault)
    {
        var response = await ResolveDecisionAsync(handler, convert, safeDefault, _decisionTimeout).ConfigureAwait(false);

        try
        {
            if (Environment.Application.Dispatcher.CheckAccess())
            {
                CompleteDecision(decision, response);
            }
            else
            {
                await Environment.Application.Dispatcher.InvokeAsync(() => CompleteDecision(decision, response));
            }
        }
        catch
        {
            // Expired decisions and application shutdown are safely contained.
        }
        finally
        {
            decision.Dispose();
        }
    }

    internal static async Task<TResult> ResolveDecisionAsync<T, TResult>(Func<ValueTask<T>> handler, Func<T, TResult> convert, TResult safeDefault, TimeSpan timeout)
    {
        try
        {
            var pending = handler();
            var value = pending.IsCompletedSuccessfully
                ? pending.Result
                : await pending.AsTask().WaitAsync(timeout).ConfigureAwait(false);
            return convert(value);
        }
        catch
        {
            // Timeouts and application-policy failures deliberately use the safe default.
            return safeDefault;
        }
    }

    private static void CompleteImmediate(nint decision, DecisionResponse response)
    {
        using var handle = new SafeDecisionHandle(decision);
        NativeMethods.neoastra_decision_retain(new(decision));
        CompleteDecision(handle, response);
    }

    private static unsafe void CompleteDecision(SafeDecisionHandle decision, DecisionResponse response)
    {
        if (response.Paths is { Count: 0 } || response.Paths?.Any(string.IsNullOrWhiteSpace) == true)
        {
            response = new DecisionResponse(NeoDecisionAction.Cancel);
        }

        NativeMethods.neoastra_view_t targetView = default;
        try { if (response.TargetView is not null) targetView = response.TargetView.NativeHandle; }
        catch (ObjectDisposedException) { response = new DecisionResponse(NeoDecisionAction.Cancel); }

        using var text = new Utf8String(response.Text);
        using var secondaryText = new Utf8String(response.SecondaryText);
        NativeMethods.neoastra_string_view_t* paths = null;
        byte** pathBuffers = null;
        var pathCount = response.Paths?.Count ?? 0;
        try
        {
            if (pathCount != 0)
            {
                paths = (NativeMethods.neoastra_string_view_t*)NativeMemory.Alloc((nuint)pathCount, (nuint)sizeof(NativeMethods.neoastra_string_view_t));
                pathBuffers = (byte**)NativeMemory.AllocZeroed((nuint)pathCount, (nuint)sizeof(byte*));
                for (var index = 0; index < pathCount; index++)
                {
                    var path = response.Paths![index];
                    var length = System.Text.Encoding.UTF8.GetByteCount(path);
                    var buffer = (byte*)NativeMemory.Alloc((nuint)length);
                    pathBuffers[index] = buffer;
                    System.Text.Encoding.UTF8.GetBytes(path, new Span<byte>(buffer, length));
                    paths[index] = new NativeMethods.neoastra_string_view_t(new NativeMethods.neoastra_string_view { data = buffer, length = (ulong)length });
                }
            }

            var raw = new NativeMethods.neoastra_decision_response
            {
                size = (uint)sizeof(NativeMethods.neoastra_decision_response),
                version = 1,
                action = (NativeMethods.neoastra_decision_action)response.Action,
                text = text.View,
                paths = paths,
                path_count = checked((uint)pathCount),
                persist = response.Persist ? 1u : 0u,
                secondary_text = secondaryText.View,
                target_view = targetView,
                selected_index = response.SelectedIndex < 0 ? uint.MaxValue : checked((uint)response.SelectedIndex),
            };
            var native = new NativeMethods.neoastra_decision_response_t(raw);
            NativeMethods.neoastra_error_t error = default;
            var result = NativeMethods.neoastra_decision_complete(new(decision.DangerousGetHandle()), &native, &error);
            if (error.Handle != 0) new SafeErrorHandle(error.Handle).Dispose();
            if (NativeError.Code(result) is not (NeoErrorCode.Success or NeoErrorCode.InvalidState or NeoErrorCode.TimedOut))
            {
                var fallback = new NativeMethods.neoastra_decision_response_t(new NativeMethods.neoastra_decision_response
                {
                    size = (uint)sizeof(NativeMethods.neoastra_decision_response),
                    version = 1,
                    action = NativeMethods.neoastra_decision_action.NEOASTRA_DECISION_CANCEL,
                    selected_index = uint.MaxValue,
                });
                NativeMethods.neoastra_decision_complete(new(decision.DangerousGetHandle()), &fallback, null);
            }
        }
        finally
        {
            if (pathBuffers is not null)
            {
                for (var index = 0; index < pathCount; index++)
                {
                    if (pathBuffers[index] is not null)
                    {
                        NativeMemory.Clear(pathBuffers[index], (nuint)paths[index].Value.length);
                        NativeMemory.Free(pathBuffers[index]);
                    }
                }
                NativeMemory.Free(pathBuffers);
            }
            NativeMemory.Free(paths);
        }
    }

    private NeoDownload? GetOrCreateDownload(NativeMethods.neoastra_event value)
    {
        if (value.download.Handle == 0) return null;
        if (_downloads.TryGetValue(value.object_id, out var existing)) return existing;
        var created = new NeoDownload(value.download.Handle);
        _downloads[value.object_id] = created;
        return created;
    }

    private void RaiseDownloadEvent(NativeMethods.neoastra_event value, EventHandler<NeoDownloadEventArgs>? handler, bool terminal)
    {
        var download = GetOrCreateDownload(value);
        if (download is null) return;
        try { download.Refresh(); } catch { }
        try { handler?.Invoke(this, new NeoDownloadEventArgs(download)); } catch { }
        if (terminal) _downloads.Remove(value.object_id);
    }

    private void RaiseNavigationCompleted(NeoNavigationCompletedEventArgs args)
    {
        try { NavigationCompleted?.Invoke(this, args); } catch { }
    }

    // The address of the last event is kept: the messages of a page, and most events of a view, come from the address of
    // the event before them, which is then neither decoded nor parsed again. A Uri does not change.
    private Uri? DecodeUri(NativeMethods.neoastra_string_view_t value)
    {
        var text = Utf8String.Bytes(value);
        if (text.IsEmpty) return null;
        var last = Volatile.Read(ref _lastUri);
        if (last is not null && text.SequenceEqual(last.Text)) return last.Uri;
        var uri = Uri.TryCreate(Encoding.UTF8.GetString(text), UriKind.Absolute, out var parsed) ? parsed : null;
        Volatile.Write(ref _lastUri, new DecodedUri(text.ToArray(), uri));
        return uri;
    }

    private sealed class DecodedUri(byte[] text, Uri? uri)
    {
        internal byte[] Text { get; } = text;
        internal Uri? Uri { get; } = uri;
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static void ValidateAbsoluteUri(Uri? uri, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(uri, parameterName);
        if (!uri.IsAbsoluteUri) throw new ArgumentException("An absolute URI is required.", parameterName);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void ViewEvent(void* context, NativeMethods.neoastra_event_t* nativeEvent)
    {
        try
        {
            if (nativeEvent is null) return;
            var root = GCHandle.FromIntPtr((nint)context);
            (root.Target as NeoAstra)?.DispatchEvent(nativeEvent->Value);
        }
        catch
        {
            // No managed exception may cross the unmanaged callback boundary.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void ScriptEvaluated(void* context, NativeMethods.neoastra_result_t result, NativeMethods.neoastra_string_view_t value, NativeMethods.neoastra_error_t error)
    {
        try
        {
            var operation = NativeOperation.Get<string?>(context);
            if (operation is null) return;
            if (NativeError.Code(result) == NeoErrorCode.Success)
            {
                var text = Utf8String.Decode(value);
                operation.Complete(string.Equals(text, "null", StringComparison.Ordinal) ? null : text);
            }
            else
            {
                operation.Fail(NativeError.CreateException(NativeError.Read(NativeError.Code(result), error.Handle), "evaluate script"));
            }
        }
        catch (Exception ex)
        {
            NativeOperation.Get<string?>(context)?.Fail(ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void ScriptAdded(void* context, NativeMethods.neoastra_result_t result, NativeMethods.neoastra_string_view_t value, NativeMethods.neoastra_error_t error)
    {
        try
        {
            var operation = NativeOperation.Get<NeoUserScript>(context);
            if (operation is null) return;
            if (NativeError.Code(result) == NeoErrorCode.Success)
            {
                var identifier = Utf8String.Decode(value);
                if (string.IsNullOrEmpty(identifier)) throw new InvalidDataException("The native backend returned an empty script identifier.");
                var request = (ScriptRequest)operation.Owner!;
                var script = new NeoUserScript(request.View, identifier, request.WorldName, request.BindingName, request.MessageHandler);
                // The script owns its binding before the caller gets it, and a script that the caller no longer waits for is
                // removed with its binding. A reservation is gone only when the view was disposed meanwhile.
                IReadOnlyList<NeoScriptMessageReceivedEventArgs>? waiting = request.Reservation is { } reservation ? request.View._scriptChannels.Complete(reservation, script) : [];
                if (waiting is null)
                {
                    try { request.View.RemoveScript(identifier); } catch { /* The view went away, and its scripts with it. */ }
                    operation.Fail(new ObjectDisposedException(nameof(NeoAstra)));
                }
                else if (!operation.TryComplete(script))
                {
                    request.View.UnregisterScriptChannel(script);
                    try { request.View.RemoveScript(identifier); } catch { /* The view went away, and its scripts with it. */ }
                }
                else
                {
                    // What the script posted before it was added, as soon as the handlers of the caller listen.
                    foreach (var message in waiting) script.RaiseMessageReceived(message);
                }
            }
            else
            {
                CancelReservation(operation);
                operation.Fail(NativeError.CreateException(NativeError.Read(NativeError.Code(result), error.Handle), "add persistent script"));
            }
        }
        catch (Exception ex)
        {
            var operation = NativeOperation.Get<NeoUserScript>(context);
            if (operation is not null) CancelReservation(operation);
            operation?.Fail(ex);
        }

        static void CancelReservation(NativeOperation<NeoUserScript> operation)
        {
            if (operation.Owner is ScriptRequest { Reservation: { } reservation } request) request.View._scriptChannels.Cancel(reservation);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void CaptureCompleted(void* context, NativeMethods.neoastra_result_t result, NativeMethods.neoastra_buffer_t buffer, NativeMethods.neoastra_error_t error)
    {
        SafeBufferHandle? bufferHandle = buffer.Handle == 0 ? null : new SafeBufferHandle(buffer.Handle);
        try
        {
            var operation = NativeOperation.Get<NeoCapturedImage>(context);
            if (operation is null) return;
            if (NativeError.Code(result) != NeoErrorCode.Success)
            {
                operation.Fail(NativeError.CreateException(NativeError.Read(NativeError.Code(result), error.Handle), "capture view"));
                return;
            }

            var length = buffer.Handle == 0 ? 0 : NativeMethods.neoastra_buffer_get_length(buffer);
            var data = buffer.Handle == 0 ? null : NativeMethods.neoastra_buffer_get_data(buffer);
            if (length == 0 || data is null) throw new InvalidDataException("The native backend returned an empty capture.");
            if (length > (ulong)Array.MaxLength) throw new InvalidDataException("The native capture is too large.");
            operation.Complete(new NeoCapturedImage((NeoCaptureFormat)operation.Owner!, new ReadOnlySpan<byte>(data, (int)length).ToArray()));
        }
        catch (Exception ex)
        {
            NativeOperation.Get<NeoCapturedImage>(context)?.Fail(ex);
        }
        finally
        {
            bufferHandle?.Dispose();
        }
    }

    internal void RemoveScript(string identifier)
    {
        ThrowIfDisposed();
        using var nativeIdentifier = new Utf8String(identifier);
        NativeError.ThrowIfFailed(NativeMethods.neoastra_view_remove_script(NativeHandle, nativeIdentifier.View), default, "remove persistent script");
    }

    private readonly record struct DecisionResponse(
        NeoDecisionAction Action,
        string? Text = null,
        bool Persist = false,
        string? SecondaryText = null,
        IReadOnlyList<string>? Paths = null,
        NeoAstra? TargetView = null,
        int SelectedIndex = -1);
}

// The consumer of the message owns its frame, and releases it once it parsed it.
internal readonly record struct NeoTransportApplicationMessage(
    NeoTransportFrame Frame,
    NeoTransportSessionSnapshot Session,
    Uri? SourceOrigin,
    bool IsMainFrame)
{
    internal NeoTransportApplicationMessage(string json, NeoTransportSessionSnapshot session, Uri? sourceOrigin, bool isMainFrame)
        : this(NeoTransportFrame.FromString(json, reserve: 0), session, sourceOrigin, isMainFrame)
    {
    }
}
