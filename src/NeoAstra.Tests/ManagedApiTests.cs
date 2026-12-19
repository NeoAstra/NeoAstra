// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using NeoAstra.Interop;

namespace NeoAstra.Tests;

[TestClass]
public sealed class ManagedApiTests
{
    [TestMethod]
    public void Utf8String_UsesPointerAndByteLengthWithoutTerminator()
    {
        const string text = "héllo\0世界";
        using var value = new Utf8String(text);

        Assert.AreEqual(Encoding.UTF8.GetByteCount(text), value.ByteLength);
        Assert.AreEqual(text, Utf8String.Decode(value.View));
    }

    [TestMethod]
    public void Cookie_ValidatesPortableFields()
    {
        var cookie = new NeoCookie("session", "value", "example.test")
        {
            IsSecure = true,
            IsHttpOnly = true,
            SameSite = NeoCookieSameSite.Strict,
        };

        Assert.IsTrue(cookie.IsSession);
        Assert.ThrowsExactly<ArgumentException>(() => new NeoCookie("bad=name", "value", "example.test"));
        Assert.ThrowsExactly<ArgumentException>(() => new NeoCookie("name", "value", "example.test", "relative"));
    }

    [TestMethod]
    public void TransportDiagnostic_ValidatesPublicConstructorArguments()
    {
        var diagnostic = new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, "late_frame", "A late frame was ignored.", "request-1");

        Assert.AreEqual(NeoTransportDiagnosticLevel.Warning, diagnostic.Level);
        Assert.AreEqual("late_frame", diagnostic.Code);
        Assert.AreEqual("A late frame was ignored.", diagnostic.Message);
        Assert.AreEqual("request-1", diagnostic.CorrelationId);
        Assert.IsNull(new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Debug, "code", "message").CorrelationId);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoTransportDiagnosticEventArgs((NeoTransportDiagnosticLevel)int.MaxValue, "code", "message"));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, null!, "message"));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, "code", null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, " ", "message"));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, "code", " "));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoTransportDiagnosticEventArgs(NeoTransportDiagnosticLevel.Warning, "code", "message", " "));
    }

    [TestMethod]
    public void EnvironmentOptions_RejectDuplicateSchemesAndInvalidOrigins()
    {
        var provider = new NullResourceProvider();
        var first = NeoCustomScheme.Application("app", provider);
        var second = NeoCustomScheme.Create("APP");
        second.ResourceProvider = provider;
        var options = new NeoEnvironmentOptions { CustomSchemes = [first, second] };

        Assert.ThrowsExactly<ArgumentException>(options.Validate);

        first.AllowedOrigins = ["not an origin"];
        options.CustomSchemes = [first];
        Assert.ThrowsExactly<ArgumentException>(options.Validate);

        Assert.ThrowsExactly<ArgumentException>(() => NeoCustomScheme.Create("https"));
    }

    [TestMethod]
    public void CustomScheme_CreateWithProviderIsSecureContentThatIsNotTheApplication()
    {
        var provider = new NullResourceProvider();
        var scheme = NeoCustomScheme.Create("McpApp", provider);

        Assert.AreEqual("mcpapp", scheme.Name);
        Assert.AreSame(provider, scheme.ResourceProvider);
        Assert.IsTrue(scheme is { HasAuthority: true, IsSecure: true, IsApplicationScheme: false, IsCorsEnabled: false });
        new NeoEnvironmentOptions { CustomSchemes = [NeoCustomScheme.Application("app", provider), scheme] }.Validate();
        Assert.ThrowsExactly<ArgumentNullException>(() => NeoCustomScheme.Create("mcpapp", null!));
        Assert.ThrowsExactly<ArgumentException>(() => NeoCustomScheme.Create("http", provider));
    }

    [TestMethod]
    public void ResourceResponse_FromBytesWithHeadersCopiesAndValidatesThem()
    {
        var headers = new Dictionary<string, string>
        {
            ["Content-Security-Policy"] = "default-src 'none'",
            ["Cache-Control"] = "no-store",
            ["X-Content-Type-Options"] = "nosniff",
        };
        var response = NeoResourceResponse.FromBytes("<p>view</p>"u8.ToArray(), "text/html; charset=utf-8", headers);
        headers["Cache-Control"] = "changed";

        Assert.AreEqual(200, response.StatusCode);
        Assert.AreEqual("text/html; charset=utf-8", response.MimeType);
        Assert.AreEqual(11L, response.ContentLength);
        Assert.AreEqual("no-store", response.Headers["cache-control"]);
        Assert.AreEqual("default-src 'none'", response.Headers["Content-Security-Policy"]);
        Assert.HasCount(3, response.Headers);

        Assert.ThrowsExactly<ArgumentNullException>(() => NeoResourceResponse.FromBytes(default, "text/plain", null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => NeoResourceResponse.FromBytes(default, null!, headers));
        Assert.ThrowsExactly<ArgumentException>(() => NeoResourceResponse.FromBytes(default, "text/plain", new Dictionary<string, string> { ["content-type"] = "text/html" }));
        Assert.ThrowsExactly<ArgumentException>(() => NeoResourceResponse.FromBytes(default, "text/plain", new Dictionary<string, string> { ["Content-Length"] = "4" }));
        Assert.ThrowsExactly<ArgumentException>(() => NeoResourceResponse.FromBytes(default, "text/plain", new Dictionary<string, string> { ["Bad Name"] = "value" }));
        Assert.ThrowsExactly<ArgumentException>(() => NeoResourceResponse.FromBytes(default, "text/plain", new Dictionary<string, string> { ["X-Header"] = "line\r\nInjected: yes" }));
        Assert.ThrowsExactly<ArgumentException>(() => NeoResourceResponse.FromBytes(default, "text/plain",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Twice"] = "a", ["x-twice"] = "b" }));
    }

    [TestMethod]
    public void ResourceLimitsAndBridgeOrigins_RejectUnsafeConfiguration()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoApplicationOptions { MaximumPendingDispatches = 0 }.Validate());

        var viewOptions = new NeoAstraOptions { MaximumMessageSize = 0 };
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => viewOptions.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { MaximumMessageSize = NeoTransportOptions.HardMaximumFrameBytes + 1 }.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { Transport = new NeoTransportOptions { MaximumJsonDepth = 0 } }.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { Transport = new NeoTransportOptions { MaximumHandshakeAttempts = 0 } }.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { Transport = new NeoTransportOptions { MaximumDiagnosticQueue = 0 } }.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { Transport = new NeoTransportOptions { HandshakeTimeout = TimeSpan.Zero } }.Validate(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => new NeoAstraOptions { BrowserFeatures = null! }.Validate(null!));
        var defaultFeatures = new NeoAstraOptions().BrowserFeatures;
        Assert.IsTrue(defaultFeatures is { AcceleratorKeys: null, ContextMenus: null, DevTools: null, StatusBar: null, ZoomControls: null, ScriptDialogs: null, TabFocusesLinks: null, HistoryNavigation: null, PeerConnections: null });
        var shellFeatures = NeoBrowserFeatures.ApplicationShell();
        Assert.IsTrue(shellFeatures is { AcceleratorKeys: false, ContextMenus: false, DevTools: null, StatusBar: false, ZoomControls: false, ScriptDialogs: null, TabFocusesLinks: true, HistoryNavigation: false, PeerConnections: null });
        Assert.AreNotSame(shellFeatures, NeoBrowserFeatures.ApplicationShell());

        var provider = new NullResourceProvider();
        var scheme = NeoCustomScheme.Application("app", provider);
        scheme.AllowedOrigins = ["https://user@example.test"];
        Assert.ThrowsExactly<ArgumentException>(() => new NeoEnvironmentOptions { CustomSchemes = [scheme] }.Validate());

        var oversizedBody = new byte[64 * 1024 * 1024 + 1];
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            NeoResourceResponse.FromBytes(oversizedBody, "application/octet-stream"));
        Assert.ThrowsExactly<ArgumentException>(() =>
            NeoResourceResponse.Empty(500, new string('x', 32 * 1024 + 1)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            NeoResourceResponse.Empty(500, "Unsafe\u0001reason"));
        Assert.ThrowsExactly<ArgumentException>(() =>
            NeoResourceResponse.CreateEmpty(200, "OK", 0, new Dictionary<string, string> { ["Invalid Name"] = "value" }));
    }

    [TestMethod]
    public void BridgePolicy_RejectsAmbiguousOrUnsafeConfiguration()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions { BridgePolicy = NeoBridgePolicy.TrustedOrigins }.Validate(null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions { BridgeOrigins = ["https://trusted.example"] }.Validate(null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions
            {
                BridgePolicy = NeoBridgePolicy.TrustedOrigins,
                BridgeOrigins = ["https://trusted.example/path"],
            }.Validate(null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions
            {
                BridgePolicy = NeoBridgePolicy.TrustEntireView,
                BridgeOrigins = ["https://trusted.example"],
            }.Validate(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new NeoAstraOptions { BridgePolicy = (NeoBridgePolicy)int.MaxValue }.Validate(null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions { BridgePolicy = NeoBridgePolicy.TrustEntireView }.Validate(null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new NeoAstraOptions { ViewLabel = "bad\nlabel", BridgePolicy = NeoBridgePolicy.TrustEntireView }.Validate(null!));
    }

    [TestMethod]
    public void BridgePolicy_DefaultsToDisabledAndTrustEntireViewNeedsNoOrigins()
    {
        var defaults = new NeoAstraOptions();
        Assert.AreEqual(NeoBridgePolicy.Disabled, defaults.BridgePolicy);
        Assert.HasCount(0, defaults.BridgeOrigins);
        defaults.Validate(null!);

        new NeoAstraOptions { ViewLabel = "main", BridgePolicy = NeoBridgePolicy.TrustEntireView }.Validate(null!);
    }

    [TestMethod]
    public void CustomScheme_ApplicationDefaultsAndResponseShapesMatchPortableContract()
    {
        var provider = new NullResourceProvider();
        var scheme = NeoCustomScheme.Application("Assets", provider);
        var bytes = NeoResourceResponse.FromBytes(new byte[] { 1, 2, 3 }, "application/octet-stream");
        var filePath = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filePath, [4, 5, 6, 7]);
            var file = NeoResourceResponse.FromFile(filePath, "application/octet-stream");

            Assert.AreEqual("assets", scheme.Name);
            Assert.IsTrue(scheme.HasAuthority);
            Assert.IsTrue(scheme.IsSecure);
            Assert.IsTrue(scheme.IsApplicationScheme);
            Assert.AreSame(provider, scheme.ResourceProvider);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, bytes.Bytes.ToArray());
            Assert.AreEqual(3, bytes.ContentLength);
            Assert.IsNull(bytes.FilePath);
            Assert.AreEqual(Path.GetFullPath(filePath), file.FilePath);
            Assert.AreEqual(4, file.ContentLength);
            Assert.IsTrue(file.Bytes.IsEmpty);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [TestMethod]
    public void MacStatusItem_SourceRetainsTheItemUntilItIsRemoved()
    {
        // The status bar does not keep the item it returns. Unretained, the item leaves the menu bar when the
        // autorelease pool drains, and removing it at quit touches freed memory.
        var tray = File.ReadAllText(FindRepositoryFile("src", "NeoAstra", "Desktop", "MacTray.cs"));
        StringAssert.Contains(tray, "Native.SendVoid(item, Native.GetSelector(\"retain\"))");
        StringAssert.Contains(tray, "Native.GetSelector(\"removeStatusItem:\"), item); Native.SendVoid(item, Native.GetSelector(\"release\"))");
        Assert.AreEqual(1, tray.Split("removeStatusItem:").Length - 1, "Every removal goes through the one that releases the item.");
    }

    [TestMethod]
    public void MacDataStore_SourceGivesEachUserDataRootItsOwnStore()
    {
        // WKWebView has one default store per application. A backend that ignores the root makes every instance of an
        // application share cookies and local storage, whatever data root it was started on.
        var cocoa = File.ReadAllText(FindRepositoryFile("native", "src", "macos", "cocoa_backend.mm"));
        StringAssert.Contains(cocoa, "identifier=data_store_identifier(user_data_root_path(root))");
        StringAssert.Contains(cocoa, "persistent_data_store(environment->app,root,identifier)");
        StringAssert.Contains(cocoa, "return [WKWebsiteDataStore dataStoreForIdentifier:identifier]");
        StringAssert.Contains(cocoa, "profile->ephemeral?[WKWebsiteDataStore nonPersistentDataStore]:environment->data_store");
        Assert.AreEqual(2, cocoa.Split("[WKWebsiteDataStore defaultDataStore]").Length - 1,
            "Only an environment without a root, and one on a system older than macOS 14, uses the default store.");
    }

    [TestMethod]
    public void LinuxNetworkSession_SourceGivesEachUserDataRootItsOwnSession()
    {
        // WebKitGTK has one default session, which a process without a program name shares with every other one. A
        // backend that ignores the root makes every instance share local storage, whatever data root it was started on.
        var gtk = File.ReadAllText(FindRepositoryFile("native", "src", "linux", "gtk_backend.cpp"));
        StringAssert.Contains(gtk, "options->private_mode?webkit_network_session_new_ephemeral():persistent_session(options->user_data_root,error)");
        StringAssert.Contains(gtk, "webkit_network_session_new((root/\"data\").c_str(),(root/\"cache\").c_str())");
        StringAssert.Contains(gtk, "(root/\"data\"/\"cookies.sqlite\").c_str(),WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE");
        Assert.AreEqual(1, gtk.Split("webkit_network_session_get_default()").Length - 1,
            "Only an environment without a root uses the default session.");
    }

    [TestMethod]
    public void WindowsPrivateEnvironment_SourceCreatesEveryViewInPrivate()
    {
        // WebView2 has no private environment: InPrivate is an option of each controller. A controller created without
        // options uses the persistent default profile of the user-data folder, whatever the environment asked for.
        var windows = File.ReadAllText(FindRepositoryFile("native", "src", "windows", "windows_backend.cpp"));
        StringAssert.Contains(windows, "state->private_mode = options->private_mode != 0;");
        StringAssert.Contains(windows, "const bool in_private = environment->private_mode || (view->profile && view->profile->ephemeral);");
        StringAssert.Contains(windows, "if (view->profile || in_private) {");
        StringAssert.Contains(windows, "controller_options->put_IsInPrivateModeEnabled(in_private ? TRUE : FALSE)");
        Assert.AreEqual(1, windows.Split("->CreateCoreWebView2Controller(").Length - 1,
            "Only a view that is neither private nor on a profile is created without controller options.");
        Assert.AreEqual(1, windows.Split("->CreateCoreWebView2ControllerWithOptions(").Length - 1,
            "Every view, a popup target included, selects its profile and its private mode in one place.");
    }

    [TestMethod]
    public void WebKitMediaRequestsUseTheInitiatingFramesSecurityOrigin()
    {
        // The delegate's origin argument describes the top document even for a request from an embedded page.
        foreach (var (platform, file) in new[] { ("macos", "cocoa_backend.mm"), ("ios", "uikit_backend.mm") })
        {
            var source = File.ReadAllText(FindRepositoryFile("native", "src", platform, file));
            var capture = source.IndexOf("requestMediaCapturePermissionForOrigin:", StringComparison.Ordinal);
            var dispatch = source.IndexOf("NEOASTRA_EVENT_PERMISSION_REQUESTED", capture, StringComparison.Ordinal);
            StringAssert.Contains(source[capture..dispatch], "frame.securityOrigin");
        }
    }

    [TestMethod]
    public void PlatformBackends_SourcePairSchemeHandlingAndBridgeLimitations()
    {
        var cocoa = File.ReadAllText(FindRepositoryFile("native", "src", "macos", "cocoa_backend.mm"));
        var gtk = File.ReadAllText(FindRepositoryFile("native", "src", "linux", "gtk_backend.cpp"));
        var windows = File.ReadAllText(FindRepositoryFile("native", "src", "windows", "windows_backend.cpp"));
        var common = File.ReadAllText(FindRepositoryFile("native", "src", "common", "neoastra.cpp"));
        var managed = File.ReadAllText(FindRepositoryFile("src", "NeoAstra.Core", "NeoEnvironment.cs"));
        var managedView = File.ReadAllText(FindRepositoryFile("src", "NeoAstra.Core", "NeoAstra.cs"));
        var managedApplication = File.ReadAllText(FindRepositoryFile("src", "NeoAstra.Core", "NeoApplication.cs"));

        StringAssert.Contains(cocoa, "NSObject<WKURLSchemeHandler>");
        StringAssert.Contains(cocoa, "startURLSchemeTask:");
        StringAssert.Contains(cocoa, "setURLSchemeHandler:handler");
        StringAssert.Contains(cocoa, "NSDataReadingMappedIfSafe");
        StringAssert.Contains(cocoa, "response.release(response.release_context)");
        StringAssert.Contains(cocoa, "neo_emit_bridge_message(view,text,uri,message.frameInfo.mainFrame)");
        StringAssert.Contains(cocoa, "NSJSONWritingFragmentsAllowed");
        StringAssert.Contains(cocoa, "message.frameInfo.mainFrame);");
        StringAssert.Contains(cocoa, "_neoastra_transport_v1");
        StringAssert.Contains(cocoa, "view->bridge_policy != NEOASTRA_BRIDGE_DISABLED");
        StringAssert.Contains(cocoa, "removeScriptMessageHandlerForName:@\"_neoastra_transport_v1\"");
        StringAssert.Contains(cocoa, "neo_valid_resource_response(response)");
        StringAssert.Contains(gtk, "webkit_web_context_register_uri_scheme");
        StringAssert.Contains(gtk, "webkit_uri_scheme_request_get_http_method");
        StringAssert.Contains(gtk, "webkit_uri_scheme_request_get_http_headers");
        StringAssert.Contains(gtk, "webkit_uri_scheme_request_get_http_body");
        StringAssert.Contains(gtk, "neo_maximum_buffered_resource_body_size");
        StringAssert.Contains(gtk, "g_file_read");
        StringAssert.Contains(gtk, "webkit_uri_scheme_request_finish_with_response");
        StringAssert.Contains(gtk, "native_headers.release()");
        StringAssert.Contains(gtk, "neo_resource_response_release_guard");
        // WebKitGTK tells no origin: the message is of the top-level document, the only one with the relay of the handler.
        StringAssert.Contains(gtk, "const std::string origin;neo_emit_bridge_message(view,message,origin,true)");
        StringAssert.Contains(gtk, "webkit_user_content_manager_register_script_message_handler(state->content,\"_neoastra_transport_v1\",bridge_world)");
        StringAssert.Contains(gtk, "webkit_user_script_new_for_world(bridge_relay_source,WEBKIT_USER_CONTENT_INJECT_TOP_FRAME");
        StringAssert.Contains(gtk, "script-message-received::_neoastra_transport_v1");
        StringAssert.Contains(gtk, "webkit_user_content_manager_unregister_script_message_handler");
        StringAssert.Contains(gtk, "view->bridge_policy!=NEOASTRA_BRIDGE_DISABLED");
        StringAssert.Contains(gtk, "view->bridge_policy==NEOASTRA_BRIDGE_TRUSTED_ORIGINS");
        StringAssert.Contains(windows, "neo_valid_resource_response(response)");
        StringAssert.Contains(windows, "neo_emit_bridge_message(view, message_utf8, source_utf8, true)");
        StringAssert.Contains(windows, "WebView2 web-message handling failed");
        StringAssert.Contains(windows, "view->bridge_policy != NEOASTRA_BRIDGE_DISABLED");
        StringAssert.Contains(windows, "if (state->message_registered) state->core->remove_WebMessageReceived");
        StringAssert.Contains(gtk, "WebKitGTK custom schemes do not support service workers");
        StringAssert.Contains(common, "WebKitGTK 6.0 script messages do not expose trustworthy source-origin data");
        StringAssert.Contains(managed, "!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()");
        StringAssert.Contains(managedView, "NotifyTransportOfProcessFailure(_transport, value.value)");
        StringAssert.Contains(managedView, "if ((value & ProcessFailureDocumentIntact) == 0) transport?.RendererLost()");
        StringAssert.Contains(managedView, "_transport?.Close(\"view_disposed\")");
        StringAssert.Contains(managedApplication, "NotifyViewsOfShutdown()");
    }

    [TestMethod]
    public void DirectoryResourceProvider_ServesAssetsAndRejectsTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"neoastra-assets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "index.html"), "<h1>local</h1>");
            var provider = new NeoDirectoryResourceProvider(root);
            var request = new NeoResourceRequest(new Uri("app://neoastra/index.html"), "GET",
                new Dictionary<string, string>(), null, NeoResourceKind.Document, true, default);

            var response = provider.GetResponse(request);
            Assert.IsNotNull(response);
            Assert.AreEqual(Path.Combine(root, "index.html"), response.FilePath);
            Assert.AreEqual("text/html; charset=utf-8", response.MimeType);
            Assert.AreEqual(new FileInfo(response.FilePath!).Length, response.ContentLength);
            Assert.AreEqual("nosniff", response.Headers["X-Content-Type-Options"]);

            var head = provider.GetResponse(request with { Method = "HEAD" });
            Assert.IsNotNull(head);
            Assert.IsNull(head.FilePath);
            Assert.AreEqual(response.ContentLength, head.ContentLength);

            var traversal = provider.GetResponse(request with { Uri = new Uri("app://neoastra/%252e%252e/secret.txt") });
            Assert.IsNotNull(traversal);
            Assert.AreEqual(400, traversal.StatusCode);
            Assert.IsNull(provider.GetResponse(request with { Uri = new Uri("app://neoastra/missing.txt") }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TimeRange_RejectsReversedRange()
    {
        var range = new NeoTimeRange(DateTimeOffset.UnixEpoch.AddDays(1), DateTimeOffset.UnixEpoch);
        Assert.ThrowsExactly<ArgumentException>(range.Validate);
    }

    [TestMethod]
    public void HostFactories_ValidatePlatformKindAndZero()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            NeoAstraHost.FromNativeParent(new NeoNativeHandle(NeoNativeHandleKind.WebView2Core, 1)));

        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsExactly<ArgumentException>(() => NeoAstraHost.FromWin32Hwnd(0));
            Assert.IsNotNull(NeoAstraHost.FromWin32Hwnd(1));
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromCocoaNSView(1));
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.ThrowsExactly<ArgumentException>(() => NeoAstraHost.FromCocoaNSView(0));
            Assert.IsNotNull(NeoAstraHost.FromCocoaNSView(1));
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromWin32Hwnd(1));
        }
        else
        {
            Assert.ThrowsExactly<ArgumentException>(() => NeoAstraHost.FromGtkWidget(0));
            Assert.IsNotNull(NeoAstraHost.FromGtkWidget(1));
            Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromWin32Hwnd(1));
        }
    }

    [TestMethod]
    public void HostFactories_AcceptAUIKitViewOnlyOnIOS()
    {
        var handle = new NeoNativeHandle(NeoNativeHandleKind.UIKitUIView, 1);
        if (OperatingSystem.IsIOS())
        {
            Assert.ThrowsExactly<ArgumentException>(() => NeoAstraHost.FromUIKitUIView(0));
            Assert.IsNotNull(NeoAstraHost.FromUIKitUIView(1));
            Assert.IsNotNull(NeoAstraHost.FromNativeParent(handle));
            Assert.AreEqual((nint)1, handle.GetUIKitUIView());
            return;
        }

        Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromUIKitUIView(1));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromNativeParent(handle));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => handle.GetUIKitUIView());
    }

    [TestMethod]
    public void HostFactories_AcceptAnAndroidViewGroupOnlyOnAndroid()
    {
        var handle = new NeoNativeHandle(NeoNativeHandleKind.AndroidViewGroup, 1);
        if (OperatingSystem.IsAndroid())
        {
            Assert.ThrowsExactly<ArgumentException>(() => NeoAstraHost.FromAndroidViewGroup(0));
            Assert.IsNotNull(NeoAstraHost.FromNativeParent(handle));
            Assert.AreEqual((nint)1, handle.GetAndroidViewGroup());
            return;
        }

        Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromAndroidViewGroup(1));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => NeoAstraHost.FromNativeParent(handle));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => handle.GetAndroidViewGroup());
    }

    [TestMethod]
    public void NativeHandle_NamedConversionChecksKind()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                new NeoNativeHandle(NeoNativeHandleKind.Win32Hwnd, 42).GetWin32Hwnd());
            return;
        }

        Assert.AreEqual((nint)42, new NeoNativeHandle(NeoNativeHandleKind.Win32Hwnd, 42).GetWin32Hwnd());
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new NeoNativeHandle(NeoNativeHandleKind.WebView2Core, 42).GetWin32Hwnd());
    }

    [TestMethod]
    public void ExceptionMapping_UsesTypedExceptionsAndPreservesDetails()
    {
        var invalid = NativeError.CreateException(
            new NativeErrorInfo(NeoErrorCode.InvalidArgument, "bad value", "test", 123),
            "unit test");
        var security = NativeError.CreateException(
            new NativeErrorInfo(NeoErrorCode.Security, "denied", "test", 456),
            "unit test");
        var native = NativeError.CreateException(
            new NativeErrorInfo(NeoErrorCode.NativeFailure, "failed", "backend", -7),
            "unit test");

        Assert.IsInstanceOfType<ArgumentException>(invalid);
        Assert.AreEqual("test", invalid.Data["NeoAstra.Domain"]);
        Assert.IsInstanceOfType<SecurityException>(security);
        var detailed = Assert.IsInstanceOfType<NeoAstraException>(native);
        Assert.AreEqual(NeoErrorCode.NativeFailure, detailed.Code);
        Assert.AreEqual("backend", detailed.Domain);
        Assert.AreEqual(-7, detailed.NativeCode);
    }

    [TestMethod]
    public async Task NativeOperation_CompletesManagedTaskExactlyOnce()
    {
        var operation = new NativeOperation<int>(CancellationToken.None);

        operation.Complete(7);
        operation.Complete(9);

        Assert.AreEqual(7, await operation.ValueTask);
    }

    [TestMethod]
    public async Task NativeOperation_CancellationWinsButNativeCompletionCleansUp()
    {
        using var source = new CancellationTokenSource();
        var operation = new NativeOperation<int>(source.Token);

        source.Cancel();
        operation.Complete(7);

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await operation.ValueTask.AsTask());
    }

    [TestMethod]
    public async Task NativeOperation_CancellationAndCompletionRaceCompletesExactlyOnce()
    {
        const int iterations = 500;
        for (var index = 0; index < iterations; index++)
        {
            using var source = new CancellationTokenSource();
            var operation = new NativeOperation<int>(source.Token);
            await Task.WhenAll(
                Task.Run(source.Cancel),
                Task.Run(() => operation.Complete(index)));

            try
            {
                Assert.AreEqual(index, await operation.ValueTask);
            }
            catch (TaskCanceledException exception)
            {
                Assert.AreEqual(source.Token, exception.CancellationToken);
            }
        }
    }

    [TestMethod]
    public async Task DeferredDecision_UsesResultOrSafeDefault()
    {
        var accepted = await NeoAstra.ResolveDecisionAsync(
            static () => ValueTask.FromResult(7), static value => value * 2, -1, TimeSpan.FromSeconds(1));
        var failed = await NeoAstra.ResolveDecisionAsync<int, int>(
            static () => throw new InvalidOperationException("policy failed"), static value => value, -1, TimeSpan.FromSeconds(1));
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = await NeoAstra.ResolveDecisionAsync(
            () => new ValueTask<int>(pending.Task), static value => value, -1, TimeSpan.FromMilliseconds(10));

        Assert.AreEqual(14, accepted);
        Assert.AreEqual(-1, failed);
        Assert.AreEqual(-1, timedOut);
        pending.SetResult(9);
    }

    [TestMethod]
    public void Phase4Decisions_ValidateTerminalPayloads()
    {
        Assert.AreEqual(NeoDecisionAction.Download, NeoDownloadDecision.Accept("download.bin").Action);
        Assert.AreEqual(NeoDecisionAction.HandledExternal, NeoDownloadDecision.HandledExternal.Action);
        Assert.ThrowsExactly<ArgumentException>(() => NeoDownloadDecision.Accept(" "));
        CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, NeoFileChooserDecision.Select("a.txt", "b.txt").Paths!.ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => NeoFileChooserDecision.Select());
        Assert.AreEqual("secret", NeoAuthenticationDecision.Credentials("user", "secret").Password);
        Assert.AreEqual(2, NeoClientCertificateDecision.Select(2).SelectedIndex);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NeoClientCertificateDecision.Select(-1));
        Assert.AreEqual(NeoDecisionAction.Deny, NeoTlsErrorDecision.Deny.Action);
        Assert.AreEqual(NeoDecisionAction.Cancel, NeoScriptDialogDecision.Cancel.Action);
    }

    [TestMethod]
    public void LinkActivation_IsUnknownUnlessTheBackendReportsIt()
    {
        // The values of a navigation request: main frame, user-initiated, link activated, link activation reported.
        Assert.IsNull(NeoAstra.DecodeLinkActivation(0));
        Assert.IsNull(NeoAstra.DecodeLinkActivation(1 | 2));
        Assert.IsNull(NeoAstra.DecodeLinkActivation(1 | 2 | 4));
        Assert.AreEqual(false, NeoAstra.DecodeLinkActivation(1 | 2 | 8));
        Assert.AreEqual(true, NeoAstra.DecodeLinkActivation(1 | 4 | 8));
        Assert.AreEqual(true, NeoAstra.DecodeLinkActivation(4 | 8));

        var request = new NeoNavigationRequest(new Uri("https://example.com/"));
        Assert.IsTrue(request is { IsMainFrame: true, IsUserInitiated: false, IsLinkActivation: null });
        Assert.AreEqual(true, (request with { IsLinkActivation = true }).IsLinkActivation);
    }

    [TestMethod]
    public void MainFrame_IsKnownUnlessTheBackendSaysOtherwise()
    {
        // The bit 8 of the value of a navigation request, which WebKitGTK sets next to the bit of the main frame.
        Assert.IsTrue(NeoAstra.DecodeMainFrameKnown(0));
        Assert.IsTrue(NeoAstra.DecodeMainFrameKnown(1 | 2 | 4 | 8 | (3 << 4)));
        Assert.IsFalse(NeoAstra.DecodeMainFrameKnown(1 | (1UL << 8)));
        Assert.IsFalse(NeoAstra.DecodeMainFrameKnown((1UL << 8) | 2 | (1 << 4)));
        Assert.IsTrue(new NeoNavigationRequest(new Uri("https://example.com/")).IsMainFrameKnown);

        // The answer for such a request has the number that native/include/neoastra.h gives it.
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, NeoNavigationDecision.AllowSubframe.Action);
        Assert.AreEqual(7, (int)NeoDecisionAction.AllowSubframe);
    }

    [TestMethod]
    public void NavigationKind_IsUnknownUnlessTheBackendReportsIt()
    {
        // The kind is a number in the bits 4 to 7 of the value of a navigation request, next to the bits of the test above.
        Assert.AreEqual(NeoNavigationKind.Unknown, NeoAstra.DecodeNavigationKind(0));
        Assert.AreEqual(NeoNavigationKind.Unknown, NeoAstra.DecodeNavigationKind(1 | 2 | 4 | 8));
        Assert.AreEqual(NeoNavigationKind.NewDocument, NeoAstra.DecodeNavigationKind(1 << 4));
        Assert.AreEqual(NeoNavigationKind.Reload, NeoAstra.DecodeNavigationKind(2 << 4));
        Assert.AreEqual(NeoNavigationKind.BackForward, NeoAstra.DecodeNavigationKind(3 << 4));
        Assert.AreEqual(NeoNavigationKind.BackForward, NeoAstra.DecodeNavigationKind((3 << 4) | 1 | 2 | 8));
        // The other bits are not part of it, and a kind of a later native library is one this version cannot name.
        Assert.AreEqual(NeoNavigationKind.Reload, NeoAstra.DecodeNavigationKind((2 << 4) | (1UL << 8) | (1UL << 63)));
        for (var later = 4; later <= 15; later++) Assert.AreEqual(NeoNavigationKind.Unknown, NeoAstra.DecodeNavigationKind((ulong)later << 4));
        // The link activation of a request is read from its own bits.
        Assert.IsNull(NeoAstra.DecodeLinkActivation(3 << 4));

        var request = new NeoNavigationRequest(new Uri("https://example.com/"));
        Assert.AreEqual(NeoNavigationKind.Unknown, request.Kind);
        Assert.AreEqual(NeoNavigationKind.BackForward, (request with { Kind = NeoNavigationKind.BackForward }).Kind);
    }

    [TestMethod]
    public void PageDragEnded_DecodesTheOutcomeTheEffectAndTheDataOfTheDrag()
    {
        // The event is a native drop of kind 3: the outcome in bits 0-3 of its value, the OLE effect in bits 4-7.
        const ulong Event = (1UL << 63) | (3UL << 56);
        Assert.AreEqual(NeoPageDragOutcome.Canceled, NeoAstra.DecodePageDragOutcome(Event));
        Assert.AreEqual(NeoPageDragOutcome.NotDropped, NeoAstra.DecodePageDragOutcome(Event | 1));
        Assert.AreEqual(NeoPageDragOutcome.DroppedOnView, NeoAstra.DecodePageDragOutcome(Event | 2 | (2 << 4)));
        Assert.AreEqual(NeoPageDragOutcome.DroppedOnOtherApplication, NeoAstra.DecodePageDragOutcome(Event | 3 | (1 << 4)));
        // An outcome of a later native library is one this version cannot name: nothing it knows took the drop.
        for (ulong later = 4; later <= 15; later++) Assert.AreEqual(NeoPageDragOutcome.NotDropped, NeoAstra.DecodePageDragOutcome(Event | later));

        Assert.AreEqual(NeoDropEffect.None, NeoAstra.DecodeDropEffect(Event | 2));
        Assert.AreEqual(NeoDropEffect.Copy, NeoAstra.DecodeDropEffect(Event | (1 << 4)));
        Assert.AreEqual(NeoDropEffect.Move, NeoAstra.DecodeDropEffect(Event | (2 << 4)));
        Assert.AreEqual(NeoDropEffect.Link, NeoAstra.DecodeDropEffect(Event | (4 << 4)));
        Assert.AreEqual(NeoDropEffect.Copy, NeoAstra.DecodeDropEffect(Event | (3 << 4)));

        // The data is the one of the DevTools event that reported the drag.
        var items = NeoAstra.DecodePageDragItems("""{"items":[{"mimeType":"text/plain","data":"payload"},{"mimeType":"text/html","data":"<b>Tab</b>"},{"mimeType":"application/x-tab","data":"tab-7","title":""},{"mimeType":3}],"dragOperationsMask":16}""");
        CollectionAssert.AreEqual(new[] { new NeoPageDragItem("text/plain", "payload"), new NeoPageDragItem("text/html", "<b>Tab</b>"), new NeoPageDragItem("application/x-tab", "tab-7") }, items.ToArray());
        Assert.AreEqual(0, NeoAstra.DecodePageDragItems("{\"dragOperationsMask\":1}").Count);
        Assert.AreEqual(0, NeoAstra.DecodePageDragItems("not json").Count);
        Assert.AreEqual(0, NeoAstra.DecodePageDragItems("[]").Count);
    }

    [TestMethod]
    public void ExternalOpen_DecodesWhatBecameOfTheAddress()
    {
        var address = new Uri("https://example.com/page");
        var opened = NeoAstra.DecodeExternalOpen(address, 0, 0);
        Assert.AreSame(address, opened.Uri);
        Assert.AreEqual(NeoExternalOpenStatus.Opened, opened.Status);
        Assert.AreEqual(0, opened.NativeCode);
        Assert.AreEqual(NeoExternalOpenStatus.Refused, NeoAstra.DecodeExternalOpen(null, 1, 0).Status);
        Assert.IsNull(NeoAstra.DecodeExternalOpen(null, 1, 0).Uri);
        var failed = NeoAstra.DecodeExternalOpen(address, 2, 31);
        Assert.AreEqual(NeoExternalOpenStatus.Failed, failed.Status);
        Assert.AreEqual(31, failed.NativeCode);
        Assert.IsTrue(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 1, false).ChecksExternalOpen);
        Assert.IsTrue(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 3, false).ChecksExternalOpen);
        Assert.IsFalse(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 0, false).ChecksExternalOpen);
        Assert.IsFalse(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 2, false).ChecksExternalOpen);
        // The second flag: the kind of a navigation request, and the switch of history navigation.
        Assert.IsTrue(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 2, false).ControlsHistoryNavigation);
        Assert.IsTrue(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 3, false).ControlsHistoryNavigation);
        Assert.IsFalse(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 1, false).ControlsHistoryNavigation);
        // The eighth flag: an engine that turns peer connections off for a view.
        Assert.IsTrue(new NeoRuntimeInfo("wkwebview", "1", "1", "macos", "arm64", 128, false).ControlsPeerConnections);
        Assert.IsTrue(new NeoRuntimeInfo("webkitgtk", "1", "1", "linux", "x64", 255, false).ControlsPeerConnections);
        Assert.IsFalse(new NeoRuntimeInfo("webview2", "1", "1", "windows", "x64", 127, false).ControlsPeerConnections);
        // A status from a later native library is not one that opened the address.
        Assert.AreEqual(NeoExternalOpenStatus.Failed, NeoAstra.DecodeExternalOpen(address, 3, 0).Status);
        Assert.AreEqual(NeoExternalOpenStatus.Failed, NeoAstra.DecodeExternalOpen(address, ulong.MaxValue, 0).Status);
    }

    [TestMethod]
    public void ProcessFailure_DecodesPortableKindFlagsAndRecovery()
    {
        var failure = NeoAstra.DecodeProcessFailure(
            (ulong)NeoProcessFailureKind.BrowserProcessExited | (1UL << 32) | (1UL << 34),
            -42,
            "browser");
        var unknown = NeoAstra.DecodeProcessFailure(999, 0, string.Empty);

        Assert.AreEqual(NeoProcessFailureKind.BrowserProcessExited, failure.Kind);
        Assert.IsTrue(failure.IsCrash);
        Assert.AreEqual(NeoProcessRecoveryAction.RestartApplication, failure.RecoveryAction);
        Assert.AreEqual(-42, failure.NativeCode);
        Assert.AreEqual("browser", failure.ProcessDescription);
        Assert.AreEqual(NeoProcessFailureKind.Unknown, unknown.Kind);
        Assert.IsNull(unknown.ProcessDescription);

        // The exit of a GPU or other helper process leaves the document: no recovery is recommended.
        var helper = NeoAstra.DecodeProcessFailure((ulong)NeoProcessFailureKind.Unknown | (1UL << 32) | (1UL << 35), 3, string.Empty);
        Assert.AreEqual(NeoProcessFailureKind.Unknown, helper.Kind);
        Assert.IsTrue(helper.IsCrash);
        Assert.AreEqual(NeoProcessRecoveryAction.None, helper.RecoveryAction);
    }

    [TestMethod]
    public void ProcessFailure_WindowsTellsTheFailuresThatLeaveTheMainDocument()
    {
        var windows = File.ReadAllText(FindRepositoryFile("native", "src", "windows", "windows_backend.cpp")).ReplaceLineEndings("\n");
        var header = File.ReadAllText(FindRepositoryFile("native", "include", "neoastra.h"));
        StringAssert.Contains(header, "#define NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT (UINT64_C(1) << 35)");
        var mapping = windows[windows.IndexOf("uint64_t portable_process_failure(", StringComparison.Ordinal)..];
        mapping = mapping[..mapping.IndexOf("\n}\n", StringComparison.Ordinal)];

        // Only the renderer of the main document and the browser process end the document; every other kind of exit
        // (GPU, utility, sandbox helper, plugin, subframe renderer) is reported with DOCUMENT_INTACT and no recovery.
        StringAssert.Contains(mapping, "case COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED:\n        value = NEOASTRA_PROCESS_FAILURE_WEB_PROCESS_EXITED | NEOASTRA_PROCESS_FAILURE_RECREATE_VIEW;");
        StringAssert.Contains(mapping, "case COREWEBVIEW2_PROCESS_FAILED_KIND_FRAME_RENDER_PROCESS_EXITED:\n        value = NEOASTRA_PROCESS_FAILURE_WEB_PROCESS_EXITED | NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT;");
        StringAssert.Contains(mapping, "default:\n        value = NEOASTRA_PROCESS_FAILURE_UNKNOWN | NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT;");
        StringAssert.Contains(mapping, "NEOASTRA_PROCESS_FAILURE_PROCESS_UNRESPONSIVE | NEOASTRA_PROCESS_FAILURE_RECREATE_VIEW | NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT");
    }

    [TestMethod]
    public void NativeAbiCompatibility_AcceptsPreReleaseMinorDriftButRejectsOtherMajors()
    {
        Assert.IsTrue(NeoNativeAbi.IsCompatible(NeoNativeAbi.Major, NeoNativeAbi.Minor));
        Assert.IsTrue(NeoNativeAbi.IsCompatible(NeoNativeAbi.Major, 9));
        Assert.IsFalse(NeoNativeAbi.IsCompatible(NeoNativeAbi.Major + 1, NeoNativeAbi.Minor));
    }

    [TestMethod]
    public void NativeLoader_ReportsActionableFailureOrLoadsCompatibleAbi()
    {
        try
        {
            NativeLibraryLoader.EnsureLoaded();
        }
        catch (NeoAstraNativeLibraryException exception)
        {
            StringAssert.Contains(exception.Message, "neoastra_native");
            StringAssert.Contains(exception.Message, "NEOASTRA_NATIVE_LIBRARY");
        }
    }

    [TestMethod]
    public async Task AttachedApplication_SmokeTestWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var result = await RunStaAsync(() =>
            {
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra managed smoke test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                });
                try
                {
                    return application.Dispatcher.CheckAccess() && application.Windows.Count == 0;
                }
                finally
                {
                    application.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            });
            Assert.IsTrue(result);
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
    }

    [TestMethod]
    public async Task AttachedApplication_WorkerDisposalCompletesWhileHostPumps()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await RunStaAsync(() =>
            {
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra worker disposal test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                });
                var disposal = Task.Run(async () => await application.DisposeAsync());
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (!disposal.IsCompleted && DateTime.UtcNow < deadline)
                {
                    PumpWindowsMessages();
                    Thread.Sleep(1);
                }

                disposal.GetAwaiter().GetResult();
                Assert.ThrowsExactly<ObjectDisposedException>(() => application.Dispatcher.Post(() => { }));
                return true;
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
    }

    [TestMethod]
    public async Task AttachedApplication_ConcurrentShutdownAndDisposalIsIdempotent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await RunStaAsync(() =>
            {
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra concurrent disposal test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                });
                using var start = new ManualResetEventSlim();
                var disposals = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
                {
                    start.Wait();
                    await application.DisposeAsync();
                })).ToArray();
                var shutdowns = Enumerable.Range(0, 4).Select(index => Task.Run(() =>
                {
                    start.Wait();
                    application.Shutdown(index);
                })).ToArray();
                var all = Task.WhenAll(disposals.Concat(shutdowns));
                start.Set();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (!all.IsCompleted && DateTime.UtcNow < deadline)
                {
                    PumpWindowsMessages();
                    Thread.Sleep(1);
                }

                Assert.IsTrue(all.IsCompleted, "Concurrent application disposal did not complete while the UI loop was pumped.");
                all.GetAwaiter().GetResult();
                Assert.ThrowsExactly<ObjectDisposedException>(() => application.Dispatcher.Post(() => { }));
                return true;
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
    }

    [TestMethod]
    public async Task AttachedApplication_ShutdownCancelsAcceptedManagedDispatcherWorkExactlyOnce()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await RunStaAsync(() =>
            {
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra dispatcher shutdown test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                });
                var executions = 0;
                var pending = application.Dispatcher.InvokeAsync(() => Interlocked.Increment(ref executions)).AsTask();
                application.Shutdown();

                Assert.IsTrue(pending.IsCanceled);
                var cancellation = Assert.ThrowsExactly<TaskCanceledException>(() => pending.GetAwaiter().GetResult());
                Assert.IsTrue(cancellation.CancellationToken.IsCancellationRequested);
                Assert.AreEqual(0, executions);
                Assert.ThrowsExactly<ObjectDisposedException>(() => application.Dispatcher.Post(() => { }));

                application.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Assert.AreEqual(0, executions);
                return true;
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
    }

    [TestMethod]
    public async Task AttachedApplication_ConcurrentDispatchNeverCollidesWithACallbackBeingCompleted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await RunStaAsync(() =>
            {
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra dispatcher stress test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                });
                try
                {
                    // Workers queue while the UI thread completes callbacks, so a registration handle released by a
                    // callback is immediately available to a concurrent Post/InvokeAsync.
                    const int workerCount = 8;
                    const int dispatchesPerWorker = 6000;
                    const int expected = workerCount * dispatchesPerWorker;
                    var dispatcher = application.Dispatcher;
                    var executions = 0;
                    var failures = new ConcurrentQueue<Exception>();
                    var invocations = new ConcurrentQueue<Task>();
                    using var start = new ManualResetEventSlim();
                    var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(() =>
                    {
                        start.Wait();
                        for (var index = 0; index < dispatchesPerWorker; index++)
                        {
                            try
                            {
                                switch (index % 3)
                                {
                                    case 0:
                                        dispatcher.Post(() => Interlocked.Increment(ref executions));
                                        break;
                                    case 1:
                                        invocations.Enqueue(dispatcher.InvokeAsync(() => { Interlocked.Increment(ref executions); }).AsTask());
                                        break;
                                    default:
                                        invocations.Enqueue(dispatcher.InvokeAsync(() => Interlocked.Increment(ref executions)).AsTask());
                                        break;
                                }
                            }
                            catch (Exception exception)
                            {
                                failures.Enqueue(exception);
                            }
                        }
                    })).ToArray();
                    var queued = Task.WhenAll(workers);
                    start.Set();
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                    while ((!queued.IsCompleted || Volatile.Read(ref executions) < expected - failures.Count) && DateTime.UtcNow < deadline)
                    {
                        PumpWindowsMessages();
                        Thread.Yield();
                    }

                    Assert.IsTrue(queued.IsCompleted, "Concurrent dispatch did not finish while the UI loop was pumped.");
                    Assert.IsTrue(failures.IsEmpty, $"{failures.Count} of {expected} dispatches failed; first failure: {failures.FirstOrDefault()}");
                    Assert.AreEqual(expected, Volatile.Read(ref executions));
                    Assert.IsTrue(Task.WhenAll(invocations).Wait(TimeSpan.FromSeconds(10)), "Invoked work did not complete its task.");
                    Assert.AreEqual(0, OutstandingDispatchCount(dispatcher), "Completed callbacks left registrations behind.");
                    return true;
                }
                finally
                {
                    application.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }

        static int OutstandingDispatchCount(NeoDispatcher dispatcher)
        {
            var field = typeof(NeoDispatcher).GetField("_outstanding", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            return ((System.Collections.ICollection)field.GetValue(dispatcher)!).Count;
        }
    }

    [TestMethod]
    public async Task AttachedApplication_ForwardsNativeLogsAndContainsLoggerExceptions()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await RunStaAsync(() =>
            {
                var logs = new ConcurrentQueue<NeoLogMessage>();
                var application = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra logging test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                    LogCallback = logs.Enqueue,
                });
                application.DisposeAsync().AsTask().GetAwaiter().GetResult();

                var messages = logs.ToArray();
                Assert.IsTrue(messages.Length >= 2);
                Assert.IsTrue(messages.Any(message => message.Message.Contains("initialized", StringComparison.Ordinal)));
                Assert.IsTrue(messages.Any(message => message.Message.Contains("shutdown", StringComparison.Ordinal)));
                Assert.IsTrue(messages.All(message => message.Level == NeoLogLevel.Information));
                Assert.IsTrue(messages.All(message => message.Category == "application"));
                Assert.IsTrue(messages.All(message => message.NativeThreadId != 0 && message.TimestampNanoseconds != 0));

                var throwingApplication = NeoApplication.AttachToCurrentThread(new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra throwing logger test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                    LogCallback = static _ => throw new InvalidOperationException("logger failed"),
                });
                throwingApplication.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return true;
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
    }

    [TestMethod]
    public async Task StandaloneAsyncCallback_SmokeTestWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var run = RunStaAsync(() => NeoApplication.Run(
                new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra async callback smoke test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                },
                async application =>
                {
                    var resources = new SmokeResourceProvider();
                    await using var environment = await application.CreateEnvironmentAsync(new NeoEnvironmentOptions
                    {
                        UserDataRoot = TestUserData.Shared,
                        CustomSchemes = [NeoCustomScheme.Application("app", resources)],
                    });
                    Assert.AreEqual("windows", environment.RuntimeInfo.OperatingSystem);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.CustomScheme).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.ScriptDocumentStart).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.Cookies).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.Permissions).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.PermissionPersistence).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.Zoom).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.Downloads).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.TrackedPopups).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.ScriptDialogs).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.None, environment.GetCapability(NeoCapability.FileChooser).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.HttpAuthentication).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.ClientCertificates).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.TlsErrorDecisions).SupportLevel);
                    Assert.AreEqual(NeoSupportLevel.Native, environment.GetCapability(NeoCapability.FullscreenDecisions).SupportLevel);
                    var window = application.CreateWindow(new NeoWindowOptions { IsVisible = false, HasDecorations = false, IsResizable = false, IsAlwaysOnTop = true, ShowInTaskbar = false });
                    Assert.IsFalse(window.HasDecorations);
                    Assert.IsFalse(window.IsResizable);
                    Assert.IsTrue(window.IsAlwaysOnTop);
                    Assert.IsFalse(window.ShowInTaskbar);
                    window.HasDecorations = true;
                    window.IsResizable = true;
                    window.IsAlwaysOnTop = false;
                    window.ShowInTaskbar = true;
                    Assert.IsTrue(window.HasDecorations);
                    Assert.IsTrue(window.IsResizable);
                    Assert.IsFalse(window.IsAlwaysOnTop);
                    Assert.IsTrue(window.ShowInTaskbar);
                    Assert.AreEqual(default, window.GetTitleBarLayout());
                    window.TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Overlay) { Height = 40 };
                    Assert.AreEqual(new NeoWindowTitleBarLayout(NeoWindowTitleBarStyle.Overlay, 40, 0, 138), window.GetTitleBarLayout());
                    window.TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Hidden);
                    Assert.AreEqual(new NeoWindowTitleBarLayout(NeoWindowTitleBarStyle.Hidden, 32, 0, 0), window.GetTitleBarLayout());
                    // Borderless windows have no caption for native controls to replace.
                    window.TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Overlay);
                    window.HasDecorations = false;
                    Assert.IsFalse(window.GetTitleBarLayout().HasNativeControls);
                    window.HasDecorations = true;
                    Assert.IsTrue(window.GetTitleBarLayout().HasNativeControls);
                    window.TitleBar = default;
                    Assert.AreEqual(default, window.GetTitleBarLayout());
                    await using (var chromeless = application.CreateWindow(new NeoWindowOptions
                    {
                        IsVisible = false,
                        TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Overlay) { Height = 48, BackgroundColor = new NeoColor(8, 18, 31) },
                    }))
                    {
                        Assert.AreEqual(NeoWindowTitleBarStyle.Overlay, chromeless.TitleBar.Style);
                        Assert.AreEqual(new NeoWindowTitleBarLayout(NeoWindowTitleBarStyle.Overlay, 48, 0, 138), chromeless.GetTitleBarLayout());
                    }
                    window.MaximumClientSize = new NeoSize(1200, 900);
                    window.MinimumClientSize = new NeoSize(320, 200);
                    Assert.AreEqual(new NeoSize(1200, 900), window.MaximumClientSize);
                    Assert.AreEqual(new NeoSize(320, 200), window.MinimumClientSize);
                    window.Maximize();
                    Assert.AreEqual(NeoWindowState.Maximized, window.State);
                    window.EnterFullscreen();
                    Assert.AreEqual(NeoWindowState.Fullscreen, window.State);
                    window.ExitFullscreen();
                    Assert.AreEqual(NeoWindowState.Normal, window.State);
                    await using var profile = await environment.CreateProfileAsync(new NeoProfileOptions { Name = "smoke-profile", IsEphemeral = true });
                    await using var webView = await environment.CreateWebViewAsync(
                        NeoAstraHost.FillWindow(window),
                        new NeoAstraOptions
                        {
                            ViewLabel = "smoke",
                            Profile = profile,
                            BridgePolicy = NeoBridgePolicy.TrustedOrigins,
                            BridgeOrigins = ["app://neoastra"],
                            BrowserFeatures = new NeoBrowserFeatures { AcceleratorKeys = false, ContextMenus = false, DevTools = false, StatusBar = false, ZoomControls = false, TabFocusesLinks = true },
                        });
                    webView.ZoomFactor = 1.25;
                    Assert.AreEqual(1.25, webView.ZoomFactor, 0.001);
                    webView.ResetZoom();
                    Assert.AreEqual(1d, webView.ZoomFactor, 0.001);
                    Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => webView.ZoomFactor = 0.1);
                    await using var userScript = await webView.AddScriptAsync("globalThis.neoAstraInjected = 40;");
                    var navigation = new TaskCompletionSource<NeoNavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var message = new TaskCompletionSource<NeoWebMessageReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                    webView.NavigationCompleted += (_, args) => navigation.TrySetResult(args);
                    webView.MessageReceived += (_, args) => message.TrySetResult(args);
                    await webView.NavigateAsync(new Uri("app://neoastra/index.html"));
                    var completed = await navigation.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.IsTrue(completed.IsSuccess);
                    Assert.IsGreaterThanOrEqualTo(1, resources.RequestCount);
                    var received = await message.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.IsTrue(received.IsMainFrame);
                    using var receivedJson = System.Text.Json.JsonDocument.Parse(received.Json);
                    StringAssert.Contains(received.Json, "custom-scheme-ready");
                    Assert.AreEqual("42", await webView.EvaluateScriptAsync("globalThis.neoAstraInjected + 2"));
                    var popup = new TaskCompletionSource<NeoNewWindowRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
                    webView.NewWindowRequested = request =>
                    {
                        popup.TrySetResult(request);
                        return ValueTask.FromResult(NeoNewWindowDecision.Cancel);
                    };
                    await webView.EvaluateScriptAsync("window.open('https://example.test/popup', 'smoke-popup'); true");
                    var popupRequest = await popup.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.AreEqual(new Uri("https://example.test/popup"), popupRequest.TargetUri);
                    Assert.AreEqual("smoke-popup", popupRequest.FrameName);
                    var cookie = new NeoCookie("smoke", "value", "example.test")
                    {
                        IsHttpOnly = true,
                        SameSite = NeoCookieSameSite.Lax,
                    };
                    await profile.SetCookieAsync(cookie);
                    var cookies = await profile.GetCookiesAsync(new Uri("https://example.test/"));
                    var stored = cookies.Single(value => value.Name == cookie.Name);
                    Assert.AreEqual(cookie.Value, stored.Value);
                    Assert.IsTrue(stored.IsHttpOnly);
                    Assert.AreEqual(cookie.SameSite, stored.SameSite);
                    await profile.DeleteCookieAsync(stored);
                    Assert.IsFalse((await profile.GetCookiesAsync(new Uri("https://example.test/"))).Any(value => value.Name == cookie.Name), $"Deleted cookie remained: domain={stored.Domain}, path={stored.Path}, session={stored.IsSession}");
                    await profile.SetCookieAsync(cookie);
                    await profile.ClearDataAsync(NeoBrowsingDataKinds.Cookies);
                    Assert.IsFalse((await profile.GetCookiesAsync(new Uri("https://example.test/"))).Any(value => value.Name == cookie.Name));
                    application.Shutdown(17);
                }));

            // The whole run starts a browser cold, which a busy CI runner can take most of ten seconds for; each step above
            // keeps its own ten seconds, so that a step that hangs still fails.
            Assert.AreEqual(17, await run.WaitAsync(TimeSpan.FromSeconds(60)));
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        catch (EntryPointNotFoundException)
        {
            // Checked pre-release RID assets may temporarily lag source while minor matching is disabled.
        }
    }

    [TestMethod]
    public async Task PrivateEnvironment_KeepsWebsiteDataOutOfPersistentProfilesWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The private and the persistent environment use one user-data folder, so only the private mode separates them.
        var root = Path.Combine(Path.GetTempPath(), $"neoastra-private-{Guid.NewGuid():N}");
        try
        {
            var run = RunStaAsync(() => NeoApplication.Run(
                new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra private environment test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                },
                async application =>
                {
                    const string write = "localStorage.setItem('neoastra-private', 'stored'); true";
                    const string read = "localStorage.getItem('neoastra-private') ?? 'none'";
                    const string profileName = "neoastra-private-test";
                    await using var privateEnvironment = await application.CreateEnvironmentAsync(CreateOptions(root, isPrivate: true));
                    await using var persistentEnvironment = await application.CreateEnvironmentAsync(CreateOptions(root, isPrivate: false));

                    // A view without a profile is the usual one. It was created on the persistent default profile.
                    await using var privateView = await OpenAsync(application, privateEnvironment, null);
                    await privateView.EvaluateScriptAsync(write);

                    // A profile that is not ephemeral and has no name is the store of its environment, so it is private too.
                    await using var privateProfile = await privateEnvironment.CreateProfileAsync();
                    await using var privateProfileView = await OpenAsync(application, privateEnvironment, privateProfile);
                    Assert.AreEqual("\"stored\"", await privateProfileView.EvaluateScriptAsync(read), "A profile without a name is the store of its environment.");
                    await privateProfile.SetCookieAsync(CreateCookie());
                    Assert.IsTrue(await HasCookieAsync(privateProfile), "The private profile did not return its own cookie.");

                    // A named profile has storage of its own on Windows, and that storage is private here as well.
                    await using var privateNamedProfile = await privateEnvironment.CreateProfileAsync(new NeoProfileOptions { Name = profileName });
                    await using var privateNamedView = await OpenAsync(application, privateEnvironment, privateNamedProfile);
                    await privateNamedView.EvaluateScriptAsync(write);
                    await privateNamedProfile.SetCookieAsync(CreateCookie());
                    Assert.IsTrue(await HasCookieAsync(privateNamedProfile), "The named private profile did not return its own cookie.");

                    // The persistent environment opens the profiles that the folder keeps for a later run.
                    await using var persistentView = await OpenAsync(application, persistentEnvironment, null);
                    Assert.AreEqual("\"none\"", await persistentView.EvaluateScriptAsync(read), "A private view without a profile wrote local storage to the persistent default profile.");
                    await using var persistentProfile = await persistentEnvironment.CreateProfileAsync();
                    await using var persistentProfileView = await OpenAsync(application, persistentEnvironment, persistentProfile);
                    Assert.IsFalse(await HasCookieAsync(persistentProfile), "A private profile wrote a cookie to the persistent default profile.");
                    await using var persistentNamedProfile = await persistentEnvironment.CreateProfileAsync(new NeoProfileOptions { Name = profileName });
                    await using var persistentNamedView = await OpenAsync(application, persistentEnvironment, persistentNamedProfile);
                    Assert.AreEqual("\"none\"", await persistentNamedView.EvaluateScriptAsync(read), "A named private profile wrote local storage to its persistent profile.");
                    Assert.IsFalse(await HasCookieAsync(persistentNamedProfile), "A named private profile wrote a cookie to its persistent profile.");

                    application.Shutdown(0);
                }));

            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(60)));
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        catch (EntryPointNotFoundException)
        {
            // Checked pre-release RID assets may temporarily lag source while minor matching is disabled.
        }
        finally
        {
            // The browser processes of the folder exit shortly after their environments.
            for (var attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(250);
                }
            }
        }

        static NeoEnvironmentOptions CreateOptions(string root, bool isPrivate) => new()
        {
            UserDataRoot = root,
            IsPrivate = isPrivate,
            CustomSchemes = [NeoCustomScheme.Application("app", new StoragePageResourceProvider())],
        };

        static async Task<global::NeoAstra.NeoAstra> OpenAsync(NeoApplication application, NeoEnvironment environment, NeoProfile? profile)
        {
            const string page = "app://neoastra/index.html";
            var window = application.CreateWindow(new NeoWindowOptions { IsVisible = false });
            var view = await environment.CreateWebViewAsync(NeoAstraHost.FillWindow(window), new NeoAstraOptions { Profile = profile });
            await view.NavigateAsync(new Uri(page));

            // The document itself says when it is the storage page. Until then the view shows another document, or has
            // no script context to evaluate in.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (true)
            {
                try
                {
                    if (await view.EvaluateScriptAsync($"location.href === '{page}' && document.readyState === 'complete'") == "true") return view;
                }
                catch (Exception exception) when (exception is not OperationCanceledException && DateTime.UtcNow < deadline)
                {
                }

                Assert.IsTrue(DateTime.UtcNow < deadline, "The storage page did not load.");
                await Task.Delay(20);
            }
        }

        // The cookie outlives its session, so a profile that is not private keeps it on disk.
        static NeoCookie CreateCookie() => new("neoastra_private", "stored", "private-environment.invalid")
        {
            IsSecure = true,
            Expires = DateTimeOffset.UtcNow.AddHours(1),
        };

        static async Task<bool> HasCookieAsync(NeoProfile profile)
            => (await profile.GetCookiesAsync(new Uri("https://private-environment.invalid/"))).Any(cookie => cookie.Name == "neoastra_private");
    }

    [TestMethod]
    public async Task DeleteUserDataRoot_DeletesTheRootOnceItsEnvironmentsAreReleasedWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"neoastra-delete-{Guid.NewGuid():N}");
        try
        {
            var run = RunStaAsync(() => NeoApplication.Run(
                new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra user-data root deletion test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                },
                async application =>
                {
                    Assert.ThrowsExactly<ArgumentNullException>(() => application.DeleteUserDataRootAsync(null!));
                    Assert.ThrowsExactly<ArgumentException>(() => application.DeleteUserDataRootAsync(" "));

                    if (!NeoEnvironment.ReadRuntimeInfo().DeletesUserDataRoots)
                    {
                        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await application.DeleteUserDataRootAsync(root));
                        application.Shutdown(0);
                        return;
                    }

                    // A root with nothing stored has nothing to delete.
                    await application.DeleteUserDataRootAsync(root);
                    await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await application.DeleteUserDataRootAsync(Path.GetPathRoot(root)!));

                    var cookie = new NeoCookie("neoastra_deleted", "stored", "delete-user-data-root.invalid")
                    {
                        IsSecure = true,
                        Expires = DateTimeOffset.UtcNow.AddHours(1),
                    };
                    var environment = await application.CreateEnvironmentAsync(new NeoEnvironmentOptions { UserDataRoot = root });
                    var profile = await environment.CreateProfileAsync();
                    var window = application.CreateWindow(new NeoWindowOptions { IsVisible = false });
                    var view = await environment.CreateWebViewAsync(NeoAstraHost.FillWindow(window), new NeoAstraOptions { Profile = profile });
                    await profile.SetCookieAsync(cookie);
                    Assert.IsTrue(Directory.Exists(root));

                    // A live environment on the root, however the root is spelled, keeps it whole.
                    await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await application.DeleteUserDataRootAsync(root.ToUpperInvariant() + Path.DirectorySeparatorChar));
                    Assert.IsTrue(Directory.Exists(root));

                    // Released, the root goes with everything in it, once the browser process lets it go.
                    await view.DisposeAsync();
                    await profile.DisposeAsync();
                    await environment.DisposeAsync();
                    window.Close();
                    await application.DeleteUserDataRootAsync(root);
                    Assert.IsFalse(Directory.Exists(root));
                    Assert.IsFalse(Directory.EnumerateDirectories(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "*").Any(), "The root was moved aside but not deleted.");

                    // WebView2 reaches the cookies of a profile through a view of it.
                    var reopened = await application.CreateEnvironmentAsync(new NeoEnvironmentOptions { UserDataRoot = root });
                    var reopenedProfile = await reopened.CreateProfileAsync();
                    var reopenedWindow = application.CreateWindow(new NeoWindowOptions { IsVisible = false });
                    var reopenedView = await reopened.CreateWebViewAsync(NeoAstraHost.FillWindow(reopenedWindow), new NeoAstraOptions { Profile = reopenedProfile });
                    Assert.IsFalse((await reopenedProfile.GetCookiesAsync(new Uri("https://delete-user-data-root.invalid/"))).Any(value => value.Name == cookie.Name));
                    await reopenedView.DisposeAsync();
                    await reopenedProfile.DisposeAsync();
                    await reopened.DisposeAsync();
                    reopenedWindow.Close();

                    await application.DeleteUserDataRootAsync(root);
                    Assert.IsFalse(Directory.Exists(root));
                    application.Shutdown(0);
                }));

            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(90)));
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        finally
        {
            for (var attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(250);
                }
            }
        }
    }

    [TestMethod]
    public async Task WindowBounds_RoundTripClientSizeAndPositionWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var run = RunStaAsync(() =>
            {
                // Windows created by this thread get frames scaled for their monitor, as in a DPI-aware application.
                SetThreadDpiAwarenessContext(-4);
                return NeoApplication.Run(
                    new NeoApplicationOptions
                    {
                        ApplicationName = "NeoAstra window bounds test",
                        ShutdownMode = NeoApplicationShutdownMode.Explicit,
                    },
                    async application =>
                    {
                        // Each frame shape reserves a different non-client area around the same client size.
                        (string Name, NeoWindowOptions Options)[] cases =
                        [
                            ("standard", new NeoWindowOptions()),
                            ("overlay", new NeoWindowOptions { TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Overlay) }),
                            ("hidden", new NeoWindowOptions { TitleBar = new NeoWindowTitleBar(NeoWindowTitleBarStyle.Hidden) }),
                            ("fixed", new NeoWindowOptions { IsResizable = false }),
                            ("tool", new NeoWindowOptions { ShowInTaskbar = false }),
                            ("borderless", new NeoWindowOptions { HasDecorations = false }),
                        ];
                        foreach (var (name, options) in cases)
                        {
                            options.IsVisible = false;
                            options.StartupLocation = NeoWindowStartupLocation.Manual;
                            options.X = 120;
                            options.Y = 90;
                            options.Width = 640;
                            options.Height = 420;
                            await using var window = application.CreateWindow(options);
                            AssertWindowBounds(window, new NeoRect(120, 90, 640, 420), name + " created");

                            window.ClientSize = new NeoSize(700, 500);
                            AssertWindowBounds(window, new NeoRect(120, 90, 700, 500), name + " resized");

                            window.Position = new NeoPoint(160, 130);
                            AssertWindowBounds(window, new NeoRect(160, 130, 700, 500), name + " moved");

                            // Window-state restoration writes back exactly what it read on the previous launch.
                            for (var launch = 0; launch < 3; launch++)
                            {
                                window.Position = window.Position;
                                window.ClientSize = window.ClientSize;
                            }
                            AssertWindowBounds(window, new NeoRect(160, 130, 700, 500), name + " restored");

                            // The size limits describe the client area as well, so both limits stay reachable.
                            window.MaximumClientSize = new NeoSize(800, 600);
                            window.MinimumClientSize = new NeoSize(300, 200);
                            window.ClientSize = new NeoSize(800, 600);
                            AssertWindowBounds(window, new NeoRect(160, 130, 800, 600), name + " maximum");
                            window.ClientSize = new NeoSize(300, 200);
                            AssertWindowBounds(window, new NeoRect(160, 130, 300, 200), name + " minimum");
                        }

                        await using (var centered = application.CreateWindow(new NeoWindowOptions { IsVisible = false, StartupLocation = NeoWindowStartupLocation.Center, Width = 500, Height = 300 }))
                        {
                            AssertWindowBounds(centered, new NeoRect(centered.Position.X, centered.Position.Y, 500, 300), "centered");
                        }

                        await using (var placed = application.CreateWindow(new NeoWindowOptions { IsVisible = false, Width = 500, Height = 300 }))
                        {
                            AssertWindowBounds(placed, new NeoRect(placed.Position.X, placed.Position.Y, 500, 300), "default placement");
                        }

                        application.Shutdown(0);
                    });
            });

            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        catch (EntryPointNotFoundException)
        {
            // Checked pre-release RID assets may temporarily lag source while minor matching is disabled.
        }
    }

    [TestMethod]
    public async Task WindowScaleFactor_IsTheScaleOfItsDisplayFromCreationWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            // What a window is told about its display depends on what the thread that creates it declares: the scale of the
            // display for a thread that is aware of it, and 1 for a thread that leaves the scaling to the system.
            foreach (var aware in new[] { true, false })
            {
                var run = RunStaAsync(() =>
                {
                    if (aware) SetThreadDpiAwarenessContext(-4);
                    return NeoApplication.Run(
                        new NeoApplicationOptions
                        {
                            ApplicationName = "NeoAstra window scale test",
                            ShutdownMode = NeoApplicationShutdownMode.Explicit,
                        },
                        async application =>
                        {
                            await using var window = application.CreateWindow(new NeoWindowOptions { IsVisible = false });
                            var hwnd = window.GetNativeHandle(NeoNativeHandleKind.Win32Hwnd).GetWin32Hwnd();
                            // The scale used to be 1 until the window moved to a display with another scale.
                            Assert.AreEqual(GetDpiForWindow(hwnd) / 96d, window.ScaleFactor, aware ? "aware" : "unaware");
                            if (!aware) Assert.AreEqual(1d, window.ScaleFactor);
                            application.Shutdown(0);
                        });
                });

                Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
            }
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        catch (EntryPointNotFoundException)
        {
            // Checked pre-release RID assets may temporarily lag source while minor matching is disabled.
        }
    }

    [TestMethod]
    public async Task WindowState_LeavingFullscreenGivesTheStateThatWasAskedForWhenDevelopmentLibraryIsAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var run = RunStaAsync(() => NeoApplication.Run(
                new NeoApplicationOptions
                {
                    ApplicationName = "NeoAstra window state test",
                    ShutdownMode = NeoApplicationShutdownMode.Explicit,
                },
                async application =>
                {
                    var normal = new NeoRect(120, 90, 640, 420);
                    // The frame of a window changes with its title bar, and a window goes back to the placement it had
                    // before it was fullscreen, which may be the maximized one.
                    foreach (var style in new[] { NeoWindowTitleBarStyle.Default, NeoWindowTitleBarStyle.Overlay, NeoWindowTitleBarStyle.Hidden })
                    foreach (var before in new[] { NeoWindowState.Normal, NeoWindowState.Maximized })
                    foreach (var after in new[] { NeoWindowState.Normal, NeoWindowState.Maximized })
                    {
                        var name = $"{style}, from {before} to {after}";
                        var options = new NeoWindowOptions
                        {
                            StartupLocation = NeoWindowStartupLocation.Manual, X = normal.X, Y = normal.Y, Width = normal.Width, Height = normal.Height,
                            TitleBar = new NeoWindowTitleBar(style),
                        };
                        await using var window = application.CreateWindow(options);
                        var states = new List<NeoWindowState>();
                        window.StateChanged += (_, args) => states.Add(args.NewState);
                        window.Show();
                        window.State = before;
                        window.State = NeoWindowState.Fullscreen;
                        Assert.AreEqual(NeoWindowState.Fullscreen, window.State, name);
                        states.Clear();

                        // The window used to keep saying that it was fullscreen, or to come back maximized when it was
                        // asked to be normal, depending on its title bar and on the state it had before.
                        window.State = after;
                        Assert.AreEqual(after, window.State, name);
                        CollectionAssert.AreEqual(new[] { after }, states, name + ": " + string.Join(", ", states));
                        if (after == NeoWindowState.Maximized)
                        {
                            Assert.AreNotEqual(normal.Size, window.ClientSize, name);
                            window.State = NeoWindowState.Normal;
                            Assert.AreEqual(NeoWindowState.Normal, window.State, name);
                        }

                        AssertWindowBounds(window, normal, name);
                    }

                    // A hidden window leaves the state without being shown, and has the state it was asked for when it is shown.
                    foreach (var after in new[] { NeoWindowState.Normal, NeoWindowState.Maximized })
                    {
                        var name = $"hidden, to {after}";
                        await using var window = application.CreateWindow(new NeoWindowOptions { StartupLocation = NeoWindowStartupLocation.Manual, X = normal.X, Y = normal.Y, Width = normal.Width, Height = normal.Height });
                        var hwnd = window.GetNativeHandle(NeoNativeHandleKind.Win32Hwnd).GetWin32Hwnd();
                        window.Show();
                        window.State = NeoWindowState.Fullscreen;
                        window.Hide();
                        window.State = after;
                        Assert.IsFalse(IsWindowVisible(hwnd), name);
                        Assert.AreEqual(after, window.State, name);
                        window.Show();
                        Assert.IsTrue(IsWindowVisible(hwnd), name);
                        Assert.AreEqual(after, window.State, name);
                        window.State = NeoWindowState.Normal;
                        AssertWindowBounds(window, normal, name);
                    }

                    application.Shutdown(0);
                }));

            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        catch (NeoAstraNativeLibraryException)
        {
            // Native assets are optional for the managed unit-test project.
        }
        catch (EntryPointNotFoundException)
        {
            // Checked pre-release RID assets may temporarily lag source while minor matching is disabled.
        }
    }

    private static void AssertWindowBounds(NeoWindow window, NeoRect expected, string message)
    {
        Assert.AreEqual(expected.Size, window.ClientSize, message);
        Assert.AreEqual(expected.Position, window.Position, message);

        // The portable values must describe the real window: its outer origin and the size of its client area.
        var hwnd = window.GetNativeHandle(NeoNativeHandleKind.Win32Hwnd).GetWin32Hwnd();
        Assert.IsTrue(GetClientRect(hwnd, out var client), message);
        Assert.IsTrue(GetWindowRect(hwnd, out var frame), message);        Assert.AreEqual(expected.Size, new NeoSize(client.Right - client.Left, client.Bottom - client.Top), message);
        Assert.AreEqual(expected.Position, new NeoPoint(frame.Left, frame.Top), message);
    }

    private static Task<T> RunStaAsync<T>(Func<T> callback)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(callback());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "NeoAstra test STA",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        thread.Start();
        return completion.Task;
    }

    private static void PumpWindowsMessages()
    {
        while (PeekMessageW(out var message, 0, 0, 0, 1))
        {
            TranslateMessage(in message);
            DispatchMessageW(in message);
        }
    }

    private static string FindRepositoryFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine([directory.FullName, .. parts]);
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"Could not locate repository file '{Path.Combine(parts)}' from '{AppContext.BaseDirectory}'.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        internal nint Window;
        internal uint Message;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X;
        internal int Y;
        internal uint Private;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out NativeMessage message, nint window, uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(in NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(in NativeMessage message);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    private sealed class NullResourceProvider : INeoResourceProvider
    {
        public NeoResourceResponse? GetResponse(NeoResourceRequest request) => null;
    }

    private sealed class StoragePageResourceProvider : INeoResourceProvider
    {
        public NeoResourceResponse? GetResponse(NeoResourceRequest request)
            => NeoResourceResponse.FromBytes("<!doctype html><title>storage</title>"u8.ToArray(), "text/html; charset=utf-8");
    }

    private sealed class SmokeResourceProvider : INeoResourceProvider
    {
        private int _requestCount;

        internal int RequestCount => Volatile.Read(ref _requestCount);

        public NeoResourceResponse? GetResponse(NeoResourceRequest request)
        {
            Interlocked.Increment(ref _requestCount);
            if (!request.Uri.AbsolutePath.Equals("/index.html", StringComparison.Ordinal)) return null;
            const string html = "<!doctype html><title>smoke</title><script>chrome.webview.postMessage({message:'custom-scheme-ready'})</script>";
            return NeoResourceResponse.FromBytes(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
        }
    }
}
