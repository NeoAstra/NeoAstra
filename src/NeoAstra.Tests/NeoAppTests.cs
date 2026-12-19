// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Text.RegularExpressions;
using NeoAstra.Rpc;

namespace NeoAstra.Tests;

[TestClass]
public sealed class NeoAppTests
{
    [TestMethod]
    public void SampleAssetsMatchTheirManifestAndContainTheImportedModuleGraph()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var manifestPath = FindRepositoryFile("samples", "NeoAstra.Sample", "bin", configuration, "net10.0", "assets", "neoastra-assets.json");
        var root = Path.GetDirectoryName(manifestPath)!;
        var manifest = NeoAssetManifest.Load(manifestPath);
        var provider = new NeoManifestResourceProvider(root, manifest);
        var assetPaths = manifest.Assets.Select(static asset => asset.Path).ToHashSet(StringComparer.Ordinal);

        foreach (var asset in manifest.Assets)
        {
            var uri = new Uri($"{manifest.Origin}/{asset.Path}");
            var response = provider.GetResponse(new NeoResourceRequest(uri, "GET", new Dictionary<string, string>(), null, NeoResourceKind.Other, false, default));
            Assert.IsNotNull(response, $"Manifest asset '{asset.Path}' was not served.");
            Assert.AreEqual(200, response.StatusCode, $"Manifest asset '{asset.Path}' failed its integrity check.");

            if (!asset.Path.EndsWith(".js", StringComparison.Ordinal)) continue;
            var source = File.ReadAllText(Path.Combine(root, asset.Path.Replace('/', Path.DirectorySeparatorChar)));
            foreach (Match match in Regex.Matches(source, "(?:\\bfrom\\s+|\\bimport\\s*(?:\\(\\s*)?)[\\\"'](?<specifier>\\.[^\\\"']+)[\\\"']", RegexOptions.CultureInvariant))
            {
                var dependency = Uri.UnescapeDataString(new Uri(uri, match.Groups["specifier"].Value).AbsolutePath.TrimStart('/'));
                Assert.IsTrue(assetPaths.Contains(dependency), $"Module '{asset.Path}' imports '{dependency}', which is absent from the asset manifest.");
            }
        }
    }

    [TestMethod]
    public void GrantMainViewIsOptionalAndCanEnableExplicitPermissions()
    {
        var builder = CreateBuilder(ApplicationPermission());
        builder.ValidateConfiguration();

        builder.GrantMainView("greeting:read");
        builder.ValidateConfiguration();
        var granted = builder.CreateCapabilityManifest(NeoSecurityProfile.ProductionLocalApp, release: true);
        StringAssert.Contains(granted.Json, "greeting:read");
        var wholeViewTrust = OperatingSystem.IsLinux() ? "required" : "false";
        CollectionAssert.Contains(granted.GrantSummaries.ToArray(), $"main: views=1, permissions=1, wholeViewTrust={wholeViewTrust}, originAuthenticated=false");
    }

    [TestMethod]
    public void CapabilityDocumentGrantsTheScopedPermissionsOfThePlugins()
    {
        // The page of a conventional application reaches the commands of its plugins with the scopes that its document gives.
        var builder = CreateBuilder(ApplicationPermission());
        builder.UseCapabilities(System.Text.Encoding.UTF8.GetBytes("""
            {"$schema":"neoastra-capabilities-v1.schema.json","version":1,"capabilities":[{"id":"main","views":["main"],"permissions":[
              "greeting:read","haptics:play","push:foreground",
              {"id":"notifications:schedule","scope":{"appIdentity":"dev.neoastra.tests","categories":["reminders"],"maximumPayloadBytes":1024,"persistent":false,"urgencies":["normal"]}}]}]}
            """));
        builder.ValidateConfiguration();
        var manifest = builder.CreateCapabilityManifest(NeoSecurityProfile.ProductionLocalApp, release: true, [global::NeoAstra.Desktop.NeoDesktopEssentialsPlugin.PermissionCatalog, global::NeoAstra.Push.NeoPushPlugin.PermissionCatalog]);
        StringAssert.Contains(manifest.Json, "notifications:schedule");
        StringAssert.Contains(manifest.Json, "\"reminders\"");
        Assert.IsTrue(manifest.GrantSummaries.Any(static summary => summary.StartsWith("main: views=1, permissions=4", StringComparison.Ordinal)), string.Join("; ", manifest.GrantSummaries));

        // A permission that neither the contract nor a plugin declares is refused when the document is resolved.
        Assert.ThrowsExactly<NeoCapabilityValidationException>(() => builder.CreateCapabilityManifest(NeoSecurityProfile.ProductionLocalApp, release: true, [global::NeoAstra.Push.NeoPushPlugin.PermissionCatalog]));
    }

    [TestMethod]
    public void CapabilityDocumentAndCodeFirstGrantsAreExclusiveAndRegisteredOnce()
    {
        var both = CreateBuilder(ApplicationPermission()).GrantMainView("greeting:read").UseCapabilities("{}"u8.ToArray());
        StringAssert.Contains(Assert.Throws<InvalidOperationException>(both.ValidateConfiguration).Message, "either");
        Assert.ThrowsExactly<ArgumentNullException>(() => new NeoAppBuilder().UseCapabilities(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new NeoAppBuilder().UseCapabilities([]));
        Assert.ThrowsExactly<InvalidOperationException>(() => new NeoAppBuilder().UseCapabilities("{}"u8.ToArray()).UseCapabilities("{}"u8.ToArray()));
        Assert.ThrowsExactly<ArgumentNullException>(() => new NeoAppBuilder().UsePlugins(null!));
        Assert.ThrowsExactly<InvalidOperationException>(() => new NeoAppBuilder().UsePlugins(static (_, _) => { }).UsePlugins(static (_, _) => { }));
    }

    [TestMethod]
    public async Task AttachIsForMobileApplicationsOnly()
    {
        var configured = false;
        await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(() => NeoApp.AttachAsync(_ => configured = true));
        Assert.IsFalse(configured);
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => NeoApp.AttachAsync(null!));
    }

    [TestMethod]
    public void ResolvingLinksReplacesALinkedDirectoryWithItsTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "neoastra-links-" + Guid.NewGuid().ToString("N"));
        var target = Directory.CreateDirectory(Path.Combine(root, "real", "assets")).Parent!.FullName;
        try
        {
            var link = Path.Combine(root, "linked");
            try { Directory.CreateSymbolicLink(link, target); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Assert.Inconclusive("Symbolic links cannot be created here."); }
            var resolved = NeoAppBuilder.ResolveLinks(Path.Combine(link, "assets"));
            Assert.AreEqual(NeoAppBuilder.ResolveLinks(Path.Combine(target, "assets")), resolved);
            Assert.IsFalse(resolved.Contains("linked", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void CapabilityPlatformFollowsTheOperatingSystem()
    {
        var expected = OperatingSystem.IsWindows() ? NeoCapabilityPlatform.Windows : OperatingSystem.IsMacOS() ? NeoCapabilityPlatform.MacOS : NeoCapabilityPlatform.Linux;
        Assert.AreEqual(expected, NeoAppBuilder.CurrentPlatform());
    }

    [TestMethod]
    public void CodeFirstGrantRejectsUnknownAndScopedPermissions()
    {
        var unknown = CreateBuilder(ApplicationPermission());
        unknown.GrantMainView("unknown:permission");
        StringAssert.Contains(Assert.Throws<InvalidOperationException>(unknown.ValidateConfiguration).Message, "not declared");

        var scoped = CreateBuilder(new NeoPermissionDeclaration(
            "files:read",
            1,
            ["files.read"],
            NeoPermissionRisk.High,
            NeoScopeFamily.Filesystem)
        {
            ScopeRequired = true,
        });
        scoped.GrantMainView("files:read");
        StringAssert.Contains(Assert.Throws<InvalidOperationException>(scoped.ValidateConfiguration).Message, "scoped capability manifest");
    }

    [TestMethod]
    public void ConventionalAppNavigationStaysOnItsTrustedOriginByDefault()
    {
        var builder = CreateBuilder(ApplicationPermission());
        var origin = new Uri("app://neoastra");

        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(new Uri("app://neoastra/settings?tab=general#title"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("app://attacker/index.html"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("app://neoastra.evil.test/index.html"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://example.com"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://example.com"), true, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("app://neoastra/other"), true));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(null, true));
    }

    [TestMethod]
    public void ConventionalAppDevelopmentNavigationRequiresTheExactConfiguredOrigin()
    {
        var builder = CreateBuilder(ApplicationPermission());
        var origin = NeoAppBuilder.ValidateDevelopmentUrl("http://127.0.0.1:5173");

        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(new Uri("http://127.0.0.1:5173/dashboard#status"), true, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("http://127.0.0.1:5174/dashboard"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("http://localhost:5173/dashboard"), true, true, origin));
        Assert.Throws<InvalidOperationException>(() => NeoAppBuilder.ValidateDevelopmentUrl("http://localhost:5173"));
        Assert.Throws<InvalidOperationException>(() => NeoAppBuilder.ValidateDevelopmentUrl("http://127.0.0.1:5173/subpath"));
        Assert.Throws<InvalidOperationException>(() => NeoAppBuilder.ValidateDevelopmentUrl("https://user@127.0.0.1:5173"));
    }

    [TestMethod]
    public void ConventionalAppLoadsOnlyConfiguredOriginsInSubframes()
    {
        var origin = new Uri("app://neoastra");
        var plain = CreateBuilder(ApplicationPermission());
        Assert.AreEqual(NeoDecisionAction.Cancel, plain.DecideNavigation(new Uri("https://www.youtube-nocookie.com/embed/abc"), false, false, origin));

        var builder = CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://www.youtube-nocookie.com");
        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(new Uri("https://www.youtube-nocookie.com/embed/abc?start=5"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://www.youtube-nocookie.com/embed/abc"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("http://www.youtube-nocookie.com/embed/abc"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://www.youtube-nocookie.com:8443/embed/abc"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://www.youtube-nocookie.com.evil.test/embed"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://user@www.youtube-nocookie.com/embed"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://example.com/"), false, false, origin));
        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(new Uri("app://neoastra/frame.html"), false, false, origin));

        Assert.Throws<InvalidOperationException>(() => builder.AllowFrameOrigins("https://example.com"));
        Assert.Throws<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowFrameOrigins());
        Assert.Throws<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowFrameOrigins("http://example.com"));
        Assert.Throws<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://example.com/embed"));
        Assert.Throws<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://user@example.com"));
        Assert.Throws<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowFrameOrigins("example.com"));
    }

    [TestMethod]
    public void FrameOriginsLoadInSubframesOnlyWhereTheEngineDoesNotTellTheFrame()
    {
        // WebKitGTK reports every request as one of the main frame, and says that it does not know the frame.
        static NeoNavigationRequest Unknown(string url, bool user = false, bool? link = false) =>
            new(new Uri(url), true, user) { IsMainFrameKnown = false, IsLinkActivation = link };
        var origin = new Uri("app://neoastra");
        var builder = CreateBuilder(ApplicationPermission())
            .AllowFrameOrigins("https://www.youtube-nocookie.com")
            .OpenExternalLinksInSystemBrowser("https://www.youtube-nocookie.com", "https://example.com");

        // A frame that the page or a script adds, also while it handles a click: the view checks the frame with the response.
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, builder.DecideNavigation(Unknown("https://www.youtube-nocookie.com/embed/abc"), origin));
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, builder.DecideNavigation(Unknown("https://www.youtube-nocookie.com/embed/abc", user: true), origin));
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, builder.DecideNavigation(Unknown("https://www.youtube-nocookie.com/embed/abc", user: true, link: null), origin));
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, builder.DecideNavigation(Unknown("https://www.youtube-nocookie.com/watch", link: true), origin));
        // A link that the user activated keeps going to the system browser.
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(Unknown("https://www.youtube-nocookie.com/watch", user: true, link: true), origin));
        // Every other address is decided as one of the main frame.
        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(Unknown("app://neoastra/page.html"), origin));
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(Unknown("https://example.com/", user: true), origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(Unknown("https://example.com/"), origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(Unknown("https://evil.test/", user: true, link: true), origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(Unknown("http://www.youtube-nocookie.com/embed/abc"), origin));

        // Without the external-link policy the link has nowhere else to go, and without the list nothing is a frame origin.
        var framesOnly = CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://www.youtube-nocookie.com");
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, framesOnly.DecideNavigation(Unknown("https://www.youtube-nocookie.com/watch", user: true, link: true), origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, CreateBuilder(ApplicationPermission()).DecideNavigation(Unknown("https://www.youtube-nocookie.com/embed/abc"), origin));

        // An engine that told the main frame gets no such answer.
        Assert.AreEqual(NeoDecisionAction.Cancel, framesOnly.DecideNavigation(new NeoNavigationRequest(new Uri("https://www.youtube-nocookie.com/embed/abc")), origin));
    }

    [TestMethod]
    public void PackagedDocumentsLimitTheirFramesToTheFrameOrigins()
    {
        Assert.AreEqual("frame-src 'self'", CreateBuilder(ApplicationPermission()).FrameContentSecurityPolicy());
        var builder = CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://www.youtube-nocookie.com", "HTTPS://ExAmPle.com:443/", "https://bücher.test:8443");
        Assert.AreEqual("frame-src 'self' https://example.com https://www.youtube-nocookie.com https://xn--bcher-kva.test:8443", builder.FrameContentSecurityPolicy());

        // The longest list that AllowFrameOrigins takes still fits the policy that a provider adds.
        var longest = Enumerable.Range(0, 128).Select(static i => $"https://{i:d3}{new string('a', 60)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}:8443").ToArray();
        var policy = CreateBuilder(ApplicationPermission()).AllowFrameOrigins(longest).FrameContentSecurityPolicy();
        Assert.IsTrue(policy.Length > 128 * 253 && policy.Length <= NeoManifestResourceProvider.MaximumAddedContentSecurityPolicyLength);
    }

    [TestMethod]
    public void FrameOriginsUseExactHostsAndEffectivePorts()
    {
        var builder = CreateBuilder(ApplicationPermission())
            .AllowFrameOrigins("HTTPS://ExAmPle.com:443/", "https://bücher.test", "https://127.0.0.1:8443")
            .OpenAnyWebLinkInSystemBrowser();
        var app = new Uri("app://neoastra");
        NeoDecisionAction Frame(string url) => builder.DecideNavigation(new Uri(url), false, true, app);

        Assert.AreEqual(NeoDecisionAction.Allow, Frame("https://example.com/embed"));
        Assert.AreEqual(NeoDecisionAction.Allow, Frame($"https://example.com/embed?state={new string('a', 8192)}"), "Only the origin of a frame document is matched.");
        Assert.AreEqual(NeoDecisionAction.Cancel, Frame("https://user@example.com/embed"));
        Assert.AreEqual(NeoDecisionAction.Allow, Frame("https://xn--bcher-kva.test:443/"));
        Assert.AreEqual(NeoDecisionAction.Allow, Frame("https://127.0.0.1:8443/embed"));
        Assert.AreEqual(NeoDecisionAction.Cancel, Frame("https://127.0.0.1/"));
        Assert.AreEqual(NeoDecisionAction.Cancel, Frame("https://example.com./"));
        Assert.AreEqual(NeoDecisionAction.Cancel, Frame("https://elsewhere.test/"));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://a\uFF0F.test/"), false, false, new Uri("https://127.0.0.1:5173")));
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(new Uri("https://example.com"), true, true, app));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("https://example.com"), false));
    }

    [TestMethod]
    public void FrameOriginsRejectAmbiguousOrDuplicateEntries()
    {
        var builder = CreateBuilder(ApplicationPermission());
        Assert.ThrowsExactly<ArgumentNullException>(() => builder.AllowFrameOrigins(null!));
        Assert.ThrowsExactly<ArgumentException>(() => builder.AllowFrameOrigins("https://example.com", null!));
        foreach (var invalid in new[] { "", " ", " https://example.com", "https://example.com ", "https://*.example.com",
            "https://@example.com", "https://example.com:0", "https://example.com:", "https://example.com/../",
            "https://example.com//", "https://example.com?x", "https://example.com#fragment", "https://a\uFF0F.test",
            "https://[::1]", "https://[::1]:8443" })
            Assert.ThrowsExactly<ArgumentException>(() => builder.AllowFrameOrigins(invalid), invalid);
        Assert.ThrowsExactly<ArgumentException>(() => builder.AllowFrameOrigins("https://bücher.test/", "https://xn--bcher-kva.test:443"));
        Assert.ThrowsExactly<ArgumentException>(() => builder.AllowFrameOrigins(Enumerable.Range(0, 129).Select(i => $"https://h{i}.test").ToArray()));
        builder.AllowFrameOrigins("https://example.com");
    }

    [TestMethod]
    public void ConventionalAppOpensOnlyConfiguredUserInitiatedExternalOrigins()
    {
        var builder = CreateBuilder(ApplicationPermission())
            .OpenExternalLinksInSystemBrowser("https://docs.neoastra.dev", "http://127.0.0.1:8080");
        var origin = new Uri("app://neoastra");

        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(new Uri("https://docs.neoastra.dev/guide?q=security"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNewWindow(new Uri("http://127.0.0.1:8080/help"), true));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://docs.neoastra.dev/guide"), true, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://docs.neoastra.dev/guide"), false, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("https://docs.neoastra.dev/guide"), false));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://docs.neoastra.dev.evil.test"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://user@docs.neoastra.dev/guide"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("file:///tmp/document"), true));
    }

    [TestMethod]
    public void ConventionalAppOpensAnyUserInitiatedWebAddressWhenItsScopeSaysSo()
    {
        var builder = CreateBuilder(ApplicationPermission())
            .OpenExternalLinksInSystemBrowser(global::NeoAstra.Desktop.Opener.NeoUrlScope.AnyWebAddress);
        var origin = new Uri("app://neoastra");

        Assert.AreEqual(NeoDecisionAction.Allow, builder.DecideNavigation(new Uri("app://neoastra/settings"), true, false, origin));
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(new Uri("https://anywhere.example/page?q=1#part"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNewWindow(new Uri("http://other.example:8080/help"), true));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://anywhere.example/page"), true, false, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://anywhere.example/page"), false, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("https://anywhere.example/page"), false));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://user:secret@anywhere.example/"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("mailto:someone@example.com"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("file:///tmp/document"), true));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(new Uri("ms-settings:privacy"), true));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNewWindow(null, true));

        var named = CreateBuilder(ApplicationPermission()).OpenAnyWebLinkInSystemBrowser();
        Assert.AreEqual(NeoDecisionAction.OpenExternal, named.DecideNavigation(new Uri("https://anywhere.example/page"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, named.DecideNavigation(new Uri("mailto:someone@example.com"), true, true, origin));
        Assert.Throws<InvalidOperationException>(() => named.OpenAnyWebLinkInSystemBrowser());
        Assert.Throws<InvalidOperationException>(() => named.OpenExternalLinksInSystemBrowser("https://example.com"));
    }

    [TestMethod]
    public void ConventionalAppSendsOnlyWebAddressesOfAScopeToTheSystemBrowser()
    {
        var builder = CreateBuilder(ApplicationPermission())
            .OpenExternalLinksInSystemBrowser(new global::NeoAstra.Desktop.Opener.NeoUrlScope(["https://example.com", "mailto:"]));
        var origin = new Uri("app://neoastra");

        Assert.AreEqual(NeoDecisionAction.OpenExternal, builder.DecideNavigation(new Uri("https://example.com/guide"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("https://other.example/guide"), true, true, origin));
        Assert.AreEqual(NeoDecisionAction.Cancel, builder.DecideNavigation(new Uri("mailto:someone@example.com"), true, true, origin));
        Assert.Throws<InvalidOperationException>(() => builder.OpenExternalLinksInSystemBrowser(global::NeoAstra.Desktop.Opener.NeoUrlScope.AnyWebAddress));
        Assert.Throws<ArgumentNullException>(() => CreateBuilder(ApplicationPermission()).OpenExternalLinksInSystemBrowser((global::NeoAstra.Desktop.Opener.NeoUrlScope)null!));
    }

    [TestMethod]
    public async Task ConventionalAppAnswersFileInputsOnlyWhenItSaysHow()
    {
        Assert.IsNull(CreateBuilder(ApplicationPermission()).FileChooserHandler);

        var system = CreateBuilder(ApplicationPermission()).UseSystemFileChooser();
        var request = new NeoFileChooserRequest(["image/*"], false);
        Assert.AreEqual(NeoDecisionAction.Default, (await system.FileChooserHandler!(request)).Action);
        Assert.Throws<InvalidOperationException>(() => system.UseSystemFileChooser());
        Assert.Throws<InvalidOperationException>(() => system.OnFileChooser(static _ => ValueTask.FromResult(NeoFileChooserDecision.Cancel)));

        NeoFileChooserRequest? seen = null;
        var custom = CreateBuilder(ApplicationPermission()).OnFileChooser(value => { seen = value; return ValueTask.FromResult(NeoFileChooserDecision.Cancel); });
        Assert.AreEqual(NeoDecisionAction.Cancel, (await custom.FileChooserHandler!(request)).Action);
        Assert.AreSame(request, seen);
        Assert.Throws<ArgumentNullException>(() => CreateBuilder(ApplicationPermission()).OnFileChooser(null!));
        Assert.AreEqual(NeoDecisionAction.Default, NeoFileChooserDecision.Default.Action);
    }

    [TestMethod]
    [DataRow("app://neoastra")]
    [DataRow("http://127.0.0.1:5173")]
    public async Task ConventionalAppAllowsOnlyTheNamedPermissionsOfItsOwnDocuments(string application)
    {
        var origin = new Uri(application);
        var page = new Uri(origin, "/index.html");
        async Task<NeoDecisionAction> DecideAsync(NeoAppBuilder builder, NeoPermissionKind kind, Uri? asking) =>
            (await builder.DecidePermissionAsync(new NeoPermissionRequest(kind, asking), origin)).Action;

        // Without an answer, every request is denied, as a view without a handler does.
        var none = CreateBuilder(ApplicationPermission());
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(none, NeoPermissionKind.Microphone, page));

        var builder = CreateBuilder(ApplicationPermission()).AllowFrameOrigins("https://example.com")
            .AllowPermissions(NeoPermissionKind.Microphone, NeoPermissionKind.Camera);
        Assert.AreEqual(NeoDecisionAction.Allow, await DecideAsync(builder, NeoPermissionKind.Microphone, page));
        Assert.AreEqual(NeoDecisionAction.Allow, await DecideAsync(builder, NeoPermissionKind.Camera, origin));
        Assert.IsFalse((await builder.DecidePermissionAsync(new NeoPermissionRequest(NeoPermissionKind.Microphone, page), origin)).Persist, "Nothing is kept in the profile.");
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Geolocation, page));
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Unknown, page));

        // Another origin, one that only looks like the application, and a request that does not say who asks are all denied.
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Microphone, new Uri("https://example.com/")));
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Microphone, new Uri("app://neoastra.evil.test/")));
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Microphone, new Uri("http://127.0.0.1:5174/")));
        Assert.AreEqual(NeoDecisionAction.Deny, await DecideAsync(builder, NeoPermissionKind.Microphone, null));
    }

    [TestMethod]
    public async Task ConventionalAppAsksItsPermissionHandlerOnlyForItsOwnDocuments()
    {
        var origin = new Uri("app://neoastra");
        var seen = new List<NeoPermissionRequest>();
        var builder = CreateBuilder(ApplicationPermission()).OnPermissionRequest(request =>
        {
            seen.Add(request);
            return ValueTask.FromResult(NeoPermissionDecision.Default);
        });

        var own = new NeoPermissionRequest(NeoPermissionKind.ClipboardRead, new Uri("app://neoastra/editor"), IsUserInitiated: true);
        Assert.AreEqual(NeoPermissionDecision.Default, await builder.DecidePermissionAsync(own, origin));
        Assert.AreEqual(NeoPermissionDecision.DenyOnce, await builder.DecidePermissionAsync(new(NeoPermissionKind.ClipboardRead, new Uri("https://frame.example/")), origin));
        Assert.AreEqual(NeoPermissionDecision.DenyOnce, await builder.DecidePermissionAsync(new(NeoPermissionKind.ClipboardRead, null), origin));
        Assert.AreEqual(1, seen.Count, "The handler is asked only for the documents of the application.");
        Assert.AreSame(own, seen[0]);

        // No answer is kept in the profile, where it would outlive a version of the application that answers otherwise.
        var persisting = CreateBuilder(ApplicationPermission()).OnPermissionRequest(static _ => ValueTask.FromResult(NeoPermissionDecision.AllowAndPersist));
        Assert.AreEqual(NeoPermissionDecision.AllowOnce, await persisting.DecidePermissionAsync(own, origin));
        var refusing = CreateBuilder(ApplicationPermission()).OnPermissionRequest(static _ => ValueTask.FromResult(NeoPermissionDecision.DenyAndPersist));
        Assert.AreEqual(NeoPermissionDecision.DenyOnce, await refusing.DecidePermissionAsync(own, origin));
    }

    [TestMethod]
    public void ConventionalAppPermissionConfigurationIsExplicitAndRegisteredOnce()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => CreateBuilder(ApplicationPermission()).AllowPermissions(null!));
        Assert.ThrowsExactly<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowPermissions());
        Assert.ThrowsExactly<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowPermissions(NeoPermissionKind.Unknown));
        Assert.ThrowsExactly<ArgumentException>(() => CreateBuilder(ApplicationPermission()).AllowPermissions((NeoPermissionKind)1000));
        Assert.ThrowsExactly<ArgumentNullException>(() => CreateBuilder(ApplicationPermission()).OnPermissionRequest(null!));

        var builder = CreateBuilder(ApplicationPermission());
        Assert.AreSame(builder, builder.AllowPermissions(NeoPermissionKind.Microphone));
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AllowPermissions(NeoPermissionKind.Camera));
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.OnPermissionRequest(static _ => ValueTask.FromResult(NeoPermissionDecision.DenyOnce)));
    }

    [TestMethod]
    public void ConventionalAppExternalLinkConfigurationIsExplicitAndBounded()
    {
        var builder = CreateBuilder(ApplicationPermission());
        Assert.Throws<ArgumentException>(() => builder.OpenExternalLinksInSystemBrowser());
        Assert.Throws<ArgumentException>(() => builder.OpenExternalLinksInSystemBrowser("mailto:"));
        Assert.Throws<ArgumentException>(() => builder.OpenExternalLinksInSystemBrowser("https://example.com/path"));

        builder.OpenExternalLinksInSystemBrowser("https://example.com");
        Assert.Throws<InvalidOperationException>(() => builder.OpenExternalLinksInSystemBrowser("https://other.example"));

        Assert.Throws<ArgumentNullException>(() => builder.OnExternalLinkOpenCompleted(null!));
        Assert.AreSame(builder, builder.OnExternalLinkOpenCompleted(static _ => { }));
        Assert.Throws<InvalidOperationException>(() => builder.OnExternalLinkOpenCompleted(static _ => { }));
    }

    [TestMethod]
    public void ConventionalAppUsesAuthenticatedBridgeOriginsWhereAvailable()
    {
        var options = NeoAppBuilder.CreateLocalViewOptions(new Uri("app://neoastra/index.html"));
        if (OperatingSystem.IsLinux())
        {
            Assert.AreEqual(NeoBridgePolicy.TrustEntireView, options.BridgePolicy);
            Assert.AreEqual(0, options.BridgeOrigins.Count);
        }
        else
        {
            Assert.AreEqual(NeoBridgePolicy.TrustedOrigins, options.BridgePolicy);
            CollectionAssert.AreEqual(new[] { "app://neoastra" }, options.BridgeOrigins.ToArray());
        }
    }

    [TestMethod]
    public void MainWindowConfigurationRejectsNullAndDuplicateRegistration()
    {
        var builder = CreateBuilder(ApplicationPermission());
        Assert.ThrowsExactly<ArgumentNullException>(() => builder.ConfigureMainWindow(null!));
        Assert.AreSame(builder, builder.ConfigureMainWindow(static (_, _) => { }));
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.ConfigureMainWindow(static (_, _) => { }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MainWindowConfigurationRunsBeforeShowingAndFailureCleansUp(bool failInWindowCallback)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Native main-window callback ordering is qualified by this test on Windows only.");
            return;
        }
        try
        {
            await RunStaAsync(() =>
            {
                var configured = 0;
                var rpcConfigured = false;
                NeoWindow? captured = null;
                var expected = new InvalidOperationException("Deliberate startup stop before browser creation.");
                Exception? failure = null;
                try
                {
                    NeoApp.Run([], builder =>
                    {
                        builder.ConfigureMainWindow((application, window) =>
                        {
                            configured++;
                            captured = window;
                            Assert.AreSame(window, application.MainWindow);
                            Assert.IsTrue(application.Dispatcher.CheckAccess());
                            Assert.IsFalse(window.IsVisible);
                            Assert.IsFalse(rpcConfigured);
                            window.Title = "Configured before showing";
                            if (failInWindowCallback) throw expected;
                        });
                        builder.ConfigureGeneratedRpc("contract", [], _ =>
                        {
                            rpcConfigured = true;
                            Assert.AreEqual(1, configured);
                            Assert.AreEqual("Configured before showing", captured!.Title);
                            // Prove ordering without needing a browser runtime or an asset directory.
                            throw expected;
                        });
                    });
                }
                catch (NeoAstraNativeLibraryException) { throw; }
                catch (Exception exception) { failure = exception; }
                Assert.AreSame(expected, failure);
                Assert.AreEqual(1, configured);
                Assert.AreEqual(!failInWindowCallback, rpcConfigured);
                Assert.IsNotNull(captured);
                Assert.IsTrue(captured.IsClosed, "Application teardown must close the window after startup failure.");
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            Assert.Inconclusive("The native runtime is not staged for main-window callback tests.");
        }
    }

    [TestMethod]
    public async Task TheViewOfTheSessionIsDisposedOnTheUiThreadEvenFromTheThreadPool()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The application dispatcher is qualified by this test on Windows only.");
            return;
        }
        try
        {
            await RunStaAsync(() =>
            {
                NeoDispatcher? dispatcher = null;
                var whileRunning = new DisposalProbe();
                NeoApplication.Run(new NeoApplicationOptions { ShutdownMode = NeoApplicationShutdownMode.Explicit }, async application =>
                {
                    dispatcher = application.Dispatcher;
                    try { await Task.Run(async () => await NeoAppBuilder.DisposeOnDispatcherAsync(application.Dispatcher, whileRunning)); }
                    finally { application.ForceShutdown(); }
                });
                Assert.IsTrue(whileRunning.OnDispatcherThread, "A view is disposed on the UI thread while the application runs.");

                // Once the loop has ended, nothing runs the dispatcher: the view is disposed where the teardown runs.
                var afterShutdown = new DisposalProbe();
                Task.Run(async () => await NeoAppBuilder.DisposeOnDispatcherAsync(dispatcher!, afterShutdown)).Wait(TimeSpan.FromSeconds(5));
                Assert.IsTrue(afterShutdown.Disposed);
            });
        }
        catch (NeoAstraNativeLibraryException)
        {
            Assert.Inconclusive("The native runtime is not staged for dispatcher tests.");
        }
    }

    private sealed class DisposalProbe : IAsyncDisposable
    {
        private readonly int _creatorThread = Environment.CurrentManagedThreadId;
        public bool Disposed { get; private set; }
        public bool OnDispatcherThread { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            OnDispatcherThread = Environment.CurrentManagedThreadId == _creatorThread;
            return ValueTask.CompletedTask;
        }
    }

    private static Task RunStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception exception) { completion.TrySetException(exception); }
        }) { IsBackground = true };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static NeoAppBuilder CreateBuilder(NeoPermissionDeclaration declaration) =>
        new NeoAppBuilder().ConfigureGeneratedRpc("contract", [declaration], static _ => { });

    private static NeoPermissionDeclaration ApplicationPermission() =>
        new("greeting:read", 1, ["greeting.hello"], NeoPermissionRisk.Low, NeoScopeFamily.None);

    private static string FindRepositoryFile(params string[] segments)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine([directory.FullName, .. segments]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"Could not locate repository file '{Path.Combine(segments)}'.");
    }
}
