// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Collections.Concurrent;
using System.Text;

namespace NeoAstra.Tests;

[TestClass]
public sealed class CustomSchemeFrameTests
{
    [TestMethod]
    public async Task AProviderResponseAppliesItsContentSecurityPolicy()
    {
        var site = new HeaderSite("app");
        site.Add("csp.html", "text/html; charset=utf-8",
            "<!doctype html><title>CSP</title><script src=\"listen.js\"></script><script>globalThis.inlineRan = true;</script><script src=\"external.js\"></script>",
            new Dictionary<string, string>
            {
                ["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; connect-src 'self'",
                ["Cache-Control"] = "no-store",
                ["X-Content-Type-Options"] = "nosniff",
            });
        site.Add("listen.js", "text/javascript; charset=utf-8",
            "globalThis.violations = []; document.addEventListener('securitypolicyviolation', event => globalThis.violations.push(event.effectiveDirective));",
            new Dictionary<string, string> { ["Cache-Control"] = "no-store" });
        site.Add("external.js", "text/javascript; charset=utf-8", "globalThis.externalRan = true;",
            new Dictionary<string, string> { ["Cache-Control"] = "max-age=60", ["X-Content-Type-Options"] = "nosniff", ["X-Neo-Test"] = "served" });

        await LiveBrowser.RunAsync(new Dictionary<string, string>(), async session =>
        {
            await session.NavigateAsync("csp.html");
            Assert.AreEqual("true", await session.View.EvaluateScriptAsync("globalThis.externalRan === true", session.CancellationToken), "The script of the same origin did not run.");
            Assert.AreEqual("true", await session.View.EvaluateScriptAsync("globalThis.inlineRan === undefined", session.CancellationToken), "The inline script ran despite the policy of the response.");
            await session.WaitUntilAsync("globalThis.violations.includes('script-src-elem') || globalThis.violations.includes('script-src')");

            session.Stage = "the headers of a response that a script fetches";
            await session.RunAsync("fetch('external.js').then(response => { globalThis.fetched = [response.headers.get('cache-control'), response.headers.get('x-content-type-options'), response.headers.get('x-neo-test')].join('|'); }); true");
            await session.WaitUntilAsync("typeof globalThis.fetched === 'string'");
            Assert.AreEqual("\"max-age=60|nosniff|served\"", await session.View.EvaluateScriptAsync("globalThis.fetched", session.CancellationToken));
        }, customSchemes: [NeoCustomScheme.Application("app", site)]);
    }

    // NeoApp adds a frame-src policy to the policy of the manifest, after a comma. The browser must apply both.
    [TestMethod]
    public async Task AProviderResponseAppliesEachPolicyOfItsContentSecurityPolicy()
    {
        const string listen = "<!doctype html><title>Frames</title><script src=\"listen.js\"></script><iframe src=\"frame.html\"></iframe>";
        var site = new HeaderSite("app");
        site.Add("allowed.html", "text/html; charset=utf-8", listen,
            new Dictionary<string, string> { ["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; frame-src 'self', frame-src 'self' https://example.com:443" });
        site.Add("refused.html", "text/html; charset=utf-8", listen,
            new Dictionary<string, string> { ["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; frame-src 'self', frame-src https://example.com:443" });
        site.Add("listen.js", "text/javascript; charset=utf-8",
            "globalThis.violations = []; globalThis.framed = 0; document.addEventListener('securitypolicyviolation', event => globalThis.violations.push(event.effectiveDirective));",
            new Dictionary<string, string>());
        site.Add("frame.html", "text/html; charset=utf-8", "<!doctype html><title>Frame</title><script src=\"frame.js\"></script>", new Dictionary<string, string>());
        site.Add("frame.js", "text/javascript; charset=utf-8", "parent.framed++;", new Dictionary<string, string>());

        await LiveBrowser.RunAsync(new Dictionary<string, string>(), async session =>
        {
            session.Stage = "a frame that both policies allow";
            await session.NavigateAsync("allowed.html");
            await session.WaitUntilAsync("globalThis.framed === 1");
            Assert.AreEqual("0", await session.View.EvaluateScriptAsync("globalThis.violations.length", session.CancellationToken));

            session.Stage = "a frame that the second policy refuses";
            await session.NavigateAsync("refused.html");
            await session.WaitUntilAsync("globalThis.violations.includes('frame-src')");
            Assert.AreEqual("0", await session.View.EvaluateScriptAsync("globalThis.framed", session.CancellationToken), "The frame loaded despite the second policy of the response.");
            Assert.IsFalse(site.Requests.Any(static request => request.Uri.AbsolutePath == "/frame.js" && request.Headers.TryGetValue("Referer", out var referrer) && referrer.Contains("refused", StringComparison.Ordinal)));
        }, customSchemes: [NeoCustomScheme.Application("app", site)]);
    }

    // WebView2 gives every frame a chrome.webview of its own, but raises the WebMessageReceived event of the view for the
    // messages of the top-level document only, and posts the messages of the host to that document only.
    [TestMethod]
    public async Task AFrameOfAnotherSchemeOrOriginCannotReachTheBridge()
    {
        using var server = new LoopbackPageServer(FrameProbe.Document);
        var application = new HeaderSite("app");
        application.Add("index.html", "text/html; charset=utf-8", "<!doctype html><title>Host</title><script src=\"index.js\"></script>",
            new Dictionary<string, string> { ["Content-Security-Policy"] = $"default-src 'self'; script-src 'self'; frame-src 'self' mcpapp: ui: {server.Origin}" });
        application.Add("probe.html", "text/html; charset=utf-8", FrameProbe.Document, new Dictionary<string, string>());
        application.Add("index.js", "text/javascript; charset=utf-8", FrameProbe.HostScript(
        [
            ("mcpapp://view-a/view/frame.html?name=same-origin", "allow-scripts allow-same-origin allow-forms"),
            ("mcpapp://view-b/view/frame.html?name=opaque", "allow-scripts allow-forms"),
            ("mcpapp://view-c/view/frame.html?name=unsandboxed", null),
            ("ui://view-d/view/frame.html?name=second-scheme", "allow-scripts allow-same-origin"),
            // A frame of the trusted origin itself, with an opaque origin.
            ($"{LiveBrowser.Origin}/probe.html?name=application-opaque", "allow-scripts"),
            ($"{server.Origin}/frame.html?name=web", "allow-scripts allow-same-origin"),
        ]), new Dictionary<string, string>());
        // Two schemes for content that is not the application, each with a provider of its own.
        var views = new HeaderSite("mcpapp");
        views.Add("view/frame.html", "text/html; charset=utf-8", FrameProbe.Document,
            new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["X-Content-Type-Options"] = "nosniff" });
        var ui = new HeaderSite("ui");
        ui.Add("view/frame.html", "text/html; charset=utf-8", FrameProbe.Document, new Dictionary<string, string> { ["Cache-Control"] = "no-store" });

        await LiveBrowser.RunAsync(new Dictionary<string, string>(), async session =>
        {
            var view = session.View;
            var messages = new ConcurrentQueue<NeoWebMessageReceivedEventArgs>();
            view.MessageReceived += (_, message) => messages.Enqueue(message);
            await session.NavigateAsync("index.html");

            session.Stage = "the reports of the frames";
            await session.WaitUntilAsync("globalThis.frameReports.length === 6");
            // Each frame saw an adapter and posted through it: the test would see a message that got through.
            Assert.AreEqual("true", await view.EvaluateScriptAsync("globalThis.frameReports.every(report => report.webview)", session.CancellationToken),
                await view.EvaluateScriptAsync("JSON.stringify(globalThis.frameReports)", session.CancellationToken));
            Assert.AreEqual("false", await view.EvaluateScriptAsync("globalThis.frameReports.some(report => report.transport)", session.CancellationToken), "A frame has the transport of the page.");
            var frameRequest = views.Requests.FirstOrDefault(static request => request.Uri.Host == "view-a");
            Assert.IsNotNull(frameRequest, "The provider of the second scheme did not serve the document of the frame.");
            Assert.AreEqual("/view/frame.html", frameRequest.Uri.AbsolutePath);
            Assert.AreEqual(NeoResourceKind.Document, frameRequest.Kind);
            Assert.IsTrue(ui.Requests.Any(static request => request.Uri.Host == "view-d"), "The provider of the third scheme did not serve the document of its frame.");

            // The page itself still reaches the host, after the messages of the frames.
            session.Stage = "a message of the page";
            await session.RunAsync("chrome.webview.postMessage({ kind: 'page-marker' }); true");
            var marker = await WaitForMessageAsync(messages, "page-marker", session.CancellationToken);
            Assert.IsTrue(marker.IsMainFrame);
            Assert.AreEqual(LiveBrowser.Origin, marker.SourceOrigin?.GetLeftPart(UriPartial.Authority));

            session.Stage = "a message of the host";
            await view.PostMessageAsync("{\"kind\":\"host-marker\"}", session.CancellationToken);
            await session.RunAsync("chrome.webview.postMessage({ kind: 'page-marker-2' }); true");
            await WaitForMessageAsync(messages, "page-marker-2", session.CancellationToken);
            await Task.Delay(300, session.CancellationToken);
            var leaked = messages.Where(static message => message.Json.Contains(FrameProbe.AttackKind, StringComparison.Ordinal))
                .Select(static message => $"{message.Json} from {message.SourceOrigin} main={message.IsMainFrame}").ToArray();
            Assert.IsEmpty(leaked, $"The host received messages of frames: {string.Join("; ", leaked)}");
            Assert.AreEqual("0", await view.EvaluateScriptAsync("globalThis.frameReceived.length", session.CancellationToken),
                await view.EvaluateScriptAsync("JSON.stringify(globalThis.frameReceived)", session.CancellationToken));
        }, viewOptions: new NeoAstraOptions { ViewLabel = "main", BridgePolicy = NeoBridgePolicy.TrustedOrigins, BridgeOrigins = [LiveBrowser.Origin] },
        customSchemes: [NeoCustomScheme.Application("app", application), NeoCustomScheme.Create("mcpapp", views), NeoCustomScheme.Create("ui", ui)]);
    }

    [TestMethod]
    public async Task AFrameOfAnotherCustomSchemeLoadsItsOwnSubresources()
    {
        var application = new HeaderSite("app");
        application.Add("index.html", "text/html; charset=utf-8",
            """
            <!doctype html><title>Host</title>
            <script>
              globalThis.report = null;
              window.addEventListener('message', event => { globalThis.report = { origin: event.origin, data: event.data }; });
            </script>
            <iframe src="artifact://copy-a/v/tok/index.html" sandbox="allow-scripts allow-same-origin allow-forms"></iframe>
            """,
            new Dictionary<string, string> { ["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; frame-src artifact:" });

        var artifact = new HeaderSite("artifact");
        var headers = new Dictionary<string, string>
        {
            ["Content-Security-Policy"] = "default-src 'none'; script-src 'self' 'unsafe-inline'; connect-src 'self'; worker-src 'self'; frame-ancestors app://neoastra",
            ["Cross-Origin-Opener-Policy"] = "same-origin",
            ["Cross-Origin-Resource-Policy"] = "same-origin",
            ["Cache-Control"] = "no-store",
            ["X-Content-Type-Options"] = "nosniff",
        };
        artifact.Add("v/tok/index.html", "text/html; charset=utf-8",
            """
            <!doctype html><head><script src="/v/tok/helper.js"></script></head><body>
            <script>
              (async () => {
                let fetched = null;
                try { const r = await fetch('/v/tok/data.json'); fetched = r.status + ':' + await r.text(); } catch (e) { fetched = 'ERR:' + e.message; }
                let workerReply = null;
                try {
                  workerReply = await new Promise((resolve, reject) => {
                    const w = new Worker('/v/tok/worker.js');
                    w.onmessage = e => { w.terminate(); resolve(e.data); };
                    w.onerror = e => { w.terminate(); reject(new Error(e.message || 'worker error')); };
                    w.postMessage('ping');
                  });
                } catch (e) { workerReply = 'ERR:' + e.message; }
                parent.postMessage({ helper: globalThis.helperLoaded === true, fetched, workerReply }, '*');
              })();
            </script></body>
            """, headers);
        artifact.Add("v/tok/helper.js", "text/javascript; charset=utf-8", "globalThis.helperLoaded = true;", headers);
        artifact.Add("v/tok/data.json", "application/json; charset=utf-8", "{\"ok\":true}", headers);
        artifact.Add("v/tok/worker.js", "text/javascript; charset=utf-8", "onmessage = () => postMessage('pong');", headers);

        await LiveBrowser.RunAsync(new Dictionary<string, string>(), async session =>
        {
            await session.NavigateAsync("index.html");
            session.Stage = "subresources inside a cross-origin custom-scheme iframe";
            await session.WaitUntilAsync("globalThis.report !== null");
            var report = await session.View.EvaluateScriptAsync("JSON.stringify(globalThis.report)", session.CancellationToken);
            Assert.AreEqual("\"artifact://copy-a\"", await session.View.EvaluateScriptAsync("globalThis.report.origin", session.CancellationToken), report);
            Assert.AreEqual("true", await session.View.EvaluateScriptAsync("globalThis.report.data.helper === true", session.CancellationToken), report);
            Assert.AreEqual("\"200:{\\\"ok\\\":true}\"", await session.View.EvaluateScriptAsync("globalThis.report.data.fetched", session.CancellationToken), report);
            Assert.AreEqual("\"pong\"", await session.View.EvaluateScriptAsync("globalThis.report.data.workerReply", session.CancellationToken), report);
        }, customSchemes: [NeoCustomScheme.Application("app", application), NeoCustomScheme.Create("artifact", artifact)]);
    }

    private static async Task<NeoWebMessageReceivedEventArgs> WaitForMessageAsync(ConcurrentQueue<NeoWebMessageReceivedEventArgs> messages, string kind, CancellationToken cancellationToken)
    {
        while (true)
        {
            var found = messages.FirstOrDefault(message => message.Json.Contains(kind, StringComparison.Ordinal));
            if (found is not null) return found;
            await Task.Delay(20, cancellationToken);
        }
    }

    // Serves fixed documents with the headers of each, and keeps the requests it saw.
    private sealed class HeaderSite(string scheme) : INeoResourceProvider
    {
        private readonly Dictionary<string, (string MimeType, byte[] Body, IReadOnlyDictionary<string, string> Headers)> _files = new(StringComparer.Ordinal);

        internal ConcurrentQueue<NeoResourceRequest> Requests { get; } = new();

        internal void Add(string path, string mimeType, string body, IReadOnlyDictionary<string, string> headers)
            => _files.Add(path, (mimeType, Encoding.UTF8.GetBytes(body), headers));

        public NeoResourceResponse? GetResponse(NeoResourceRequest request)
        {
            if (request.Uri.Scheme != scheme) return NeoResourceResponse.Empty(400, "Bad Request");
            Requests.Enqueue(request);
            return _files.TryGetValue(request.Uri.AbsolutePath.TrimStart('/'), out var file)
                ? NeoResourceResponse.FromBytes(file.Body, file.MimeType, file.Headers)
                : null;
        }
    }
}
