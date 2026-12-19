// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NeoAstra.Tests;

[TestClass]
public sealed class NavigationRequestTests
{
    [TestMethod]
    public async Task ARefusedNavigationIsNotRequestedByTheView()
    {
        using var server = new LoopbackServer();
        await LiveBrowser.RunAsync(new Dictionary<string, string> { ["links.html"] = "<!doctype html><title>Links</title><p>Links</p>" }, async session =>
        {
            var view = session.View;
            var requests = new ConcurrentQueue<NeoNavigationRequest>();
            view.NavigationRequested = request =>
            {
                if (request.Uri.Scheme == "app") return ValueTask.FromResult(NeoNavigationDecision.Allow);
                requests.Enqueue(request);
                var allowed = request.Uri.AbsolutePath is "/allowed" or "/redirect";
                return ValueTask.FromResult(allowed ? NeoNavigationDecision.Allow : request.Uri.AbsolutePath == "/outside" ? NeoNavigationDecision.OpenExternal : NeoNavigationDecision.Cancel);
            };
            await session.NavigateAsync("links.html");

            // WebView2 starts the request of a navigation while it asks about it. A navigation that is allowed afterwards
            // reaches the server after the request of a refused one would have.
            session.Stage = "a navigation that a script starts";
            await session.RunAsync($"location.href = '{server.Origin}/refused?by=script#part'; true");
            Assert.AreEqual("/refused", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);

            session.Stage = "a navigation that the host starts";
            await view.NavigateAsync(new Uri($"{server.Origin}/refused?by=host"), session.CancellationToken);
            Assert.AreEqual("/refused", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);

            session.Stage = "a form that a script posts";
            await session.RunAsync($"(() => {{ const form = document.createElement('form'); form.method = 'post'; form.action = '{server.Origin}/refused?by=form'; document.body.appendChild(form); form.submit(); return true; }})()");
            Assert.AreEqual("/refused", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);

            // An address with credentials is refused by the native library, so nothing is opened outside the view either.
            // A library from before that check would open it.
            if (session.Environment.RuntimeInfo.ChecksExternalOpen)
            {
                session.Stage = "a navigation that the host sends outside the view";
                var outcome = new TaskCompletionSource<NeoExternalOpenCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                view.ExternalOpenCompleted += (_, result) => outcome.TrySetResult(result);
                await session.RunAsync($"location.href = '{server.Origin.Replace("http://", "http://user@", StringComparison.Ordinal)}/outside'; true");
                Assert.AreEqual("/outside", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);
                Assert.AreEqual(NeoExternalOpenStatus.Refused, (await outcome.Task.WaitAsync(session.CancellationToken)).Status);
            }

            session.Stage = "the redirect of an allowed navigation";
            await session.RunAsync($"location.href = '{server.Origin}/redirect'; true");
            Assert.AreEqual("/redirect", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);
            var redirect = await WaitForRequestAsync(requests, session.CancellationToken);
            Assert.AreEqual("/refused", redirect.Uri.AbsolutePath);
            Assert.IsFalse(redirect.IsUserInitiated);
            await session.WaitUntilAsync("location.href === 'app://neoastra/links.html'");

            session.Stage = "an allowed navigation";
            await session.RunAsync($"location.href = '{server.Origin}/allowed'; true");
            Assert.AreEqual("/allowed", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);
            await session.WaitUntilAsync($"location.href === '{server.Origin}/allowed' && document.readyState === 'complete'");
            CollectionAssert.AreEqual(new[] { "GET /redirect", "GET /allowed" }, server.Requests.ToArray());
            await session.NavigateAsync("links.html");

            // The server keeps the request of a navigation that it never answers. A script of the host does not wait for it.
            session.Stage = "a refused navigation to a server that does not answer";
            await session.RunAsync($"location.href = '{server.Origin}/silent'; true");
            Assert.AreEqual("/silent", (await WaitForRequestAsync(requests, session.CancellationToken)).Uri.AbsolutePath);
            Assert.AreEqual("2", await view.EvaluateScriptAsync("1 + 1", session.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), session.CancellationToken));
            Assert.AreEqual("\"app://neoastra/links.html\"", await view.EvaluateScriptAsync("location.href", session.CancellationToken));
            Assert.IsFalse(server.Requests.Contains("GET /silent"));
        });
    }

    [TestMethod]
    public async Task ARefusedSubframeNavigationIsReportedAndNotRequestedByTheView()
    {
        using var server = new LoopbackServer();
        var hostHtml = $"""
            <!doctype html><title>Host</title>
            <script>
              globalThis.messages = [];
              window.addEventListener('message', event => globalThis.messages.push(event.data));
            </script>
            <iframe id="child" src="artifact://copy-a/frame.html" sandbox="allow-scripts allow-same-origin allow-forms"></iframe>
            """;
        var frameHtml = $$"""
            <!doctype html><title>Frame</title>
            <script>
              parent.postMessage('frame-loaded', '*');
              setTimeout(() => { location.href = '{{server.Origin}}/refused-subframe#frag'; }, 30);
              setTimeout(() => { location.href = 'artifact://copy-a/second.html'; }, 250);
            </script>
            """;
        const string secondHtml = "<!doctype html><title>Second</title><script>parent.postMessage('second-loaded', '*');</script>";
        var app = new StaticSchemeProvider("app", new Dictionary<string, string> { ["/host.html"] = hostHtml });
        var artifact = new StaticSchemeProvider("artifact", new Dictionary<string, string>
        {
            ["/frame.html"] = frameHtml,
            ["/second.html"] = secondHtml,
        });

        await LiveBrowser.RunAsync(new Dictionary<string, string>(), async session =>
        {
            var view = session.View;
            var requests = new ConcurrentQueue<NeoNavigationRequest>();
            view.NavigationRequested = request =>
            {
                if (request.IsMainFrame && request.Uri.Scheme == "app") return ValueTask.FromResult(NeoNavigationDecision.Allow);
                requests.Enqueue(request);
                return ValueTask.FromResult(!request.IsMainFrame && request.Uri.Scheme == "artifact" ? NeoNavigationDecision.Allow : NeoNavigationDecision.Cancel);
            };
            await session.NavigateAsync("host.html");

            session.Stage = "a refused navigation inside a subframe";
            NeoNavigationRequest refused;
            do
            {
                refused = await WaitForRequestAsync(requests, session.CancellationToken);
            }
            while (refused.Uri.Scheme == "artifact");

            Assert.IsFalse(refused.IsMainFrame, "A subframe navigation must report IsMainFrame == false.");
            Assert.AreEqual("/refused-subframe", refused.Uri.AbsolutePath);

            session.Stage = "the allowed sibling navigation after the refusal";
            await session.WaitUntilAsync("globalThis.messages.includes('second-loaded')");
            Assert.IsEmpty(server.Requests, $"The refused subframe navigation reached the server: {string.Join(", ", server.Requests)}");
        }, customSchemes: [NeoCustomScheme.Application("app", app), NeoCustomScheme.Create("artifact", artifact)]);
    }

    [TestMethod]
    public async Task ASubframeRedirectIsCheckedAgainBeforeLoadingItsTarget()
    {
        using var server = new LoopbackServer();
        using var target = new LoopbackServer();
        server.RedirectTarget = $"{target.Origin}/refused";
        var pages = new Dictionary<string, string> { ["host.html"] = $"<!doctype html><iframe src='{server.Origin}/redirect'></iframe>" };
        await LiveBrowser.RunAsync(pages, async session =>
        {
            var requests = new ConcurrentQueue<NeoNavigationRequest>();
            session.View.NavigationRequested = request =>
            {
                if (request.Uri.Scheme == "app") return ValueTask.FromResult(NeoNavigationDecision.Allow);
                requests.Enqueue(request);
                return ValueTask.FromResult(request.Uri.GetLeftPart(UriPartial.Authority) == server.Origin ? NeoNavigationDecision.Allow : NeoNavigationDecision.Cancel);
            };
            await session.NavigateAsync("host.html");
            var initial = await WaitForRequestAsync(requests, session.CancellationToken);
            Assert.IsFalse(initial.IsMainFrame);
            Assert.AreEqual("/redirect", initial.Uri.AbsolutePath);
            var redirect = await WaitForRequestAsync(requests, session.CancellationToken);
            Assert.IsFalse(redirect.IsMainFrame);
            Assert.IsFalse(redirect.IsUserInitiated);
            Assert.AreEqual(new Uri(server.RedirectTarget), redirect.Uri);
            CollectionAssert.AreEqual(new[] { "GET /redirect" }, server.Requests.ToArray());
            Assert.IsEmpty(target.Requests);
        });
    }

    [TestMethod]
    public async Task AScriptThatActsOnItsOwnIsNotUserInitiated()
    {
        const string page = """
            <!doctype html><title>Timer</title>
            <script>
            const kind = new URLSearchParams(location.search).get('kind');
            setTimeout(() => {
              if (kind === 'location') location.href = 'https://example.invalid/location';
              else if (kind === 'open') window.open('https://example.invalid/open', 'opened');
              else { const link = document.createElement('a'); link.href = 'https://example.invalid/' + kind; if (kind === 'blank') link.target = '_blank'; document.body.appendChild(link); link.click(); }
            }, 50);
            </script>
            """;
        await LiveBrowser.RunAsync(new Dictionary<string, string> { ["timer.html"] = page }, async session =>
        {
            var view = session.View;
            var navigations = new ConcurrentQueue<NeoNavigationRequest>();
            var windows = new ConcurrentQueue<NeoNewWindowRequest>();
            view.NavigationRequested = request =>
            {
                if (request.Uri.Scheme == "app") return ValueTask.FromResult(NeoNavigationDecision.Allow);
                navigations.Enqueue(request);
                return ValueTask.FromResult(NeoNavigationDecision.Cancel);
            };
            view.NewWindowRequested = request =>
            {
                windows.Enqueue(request);
                return ValueTask.FromResult(NeoNewWindowDecision.Cancel);
            };

            // The view has had no input, and the host runs no script in it, which would count as an action of the user for
            // WebView2: the page navigates and opens windows by itself.
            foreach (var kind in new[] { "location", "link" })
            {
                session.Stage = $"a navigation from a timer ({kind})";
                await view.NavigateAsync(LiveBrowserSession.Page($"timer.html?kind={kind}"), session.CancellationToken);
                var request = await WaitForRequestAsync(navigations, session.CancellationToken);
                Assert.AreEqual(new Uri($"https://example.invalid/{kind}"), request.Uri);
                Assert.IsTrue(request.IsMainFrame);
                Assert.IsFalse(request.IsUserInitiated);
                // WebView2 does not tell that a request comes from a link.
                Assert.IsNull(request.IsLinkActivation);
            }

            foreach (var kind in new[] { "open", "blank" })
            {
                session.Stage = $"a new window from a timer ({kind})";
                await view.NavigateAsync(LiveBrowserSession.Page($"timer.html?kind={kind}"), session.CancellationToken);
                NeoNewWindowRequest? request;
                while (!windows.TryDequeue(out request)) await Task.Delay(20, session.CancellationToken);
                Assert.AreEqual(new Uri($"https://example.invalid/{kind}"), request.TargetUri);
                Assert.IsFalse(request.IsUserInitiated);
                Assert.IsNull(request.IsLinkActivation);
            }
        });
    }

    private static async Task<NeoNavigationRequest> WaitForRequestAsync(ConcurrentQueue<NeoNavigationRequest> requests, CancellationToken cancellationToken)
    {
        NeoNavigationRequest? request;
        while (!requests.TryDequeue(out request)) await Task.Delay(20, cancellationToken);
        return request;
    }

    private sealed class StaticSchemeProvider(string scheme, IReadOnlyDictionary<string, string> pages) : INeoResourceProvider
    {
        public NeoResourceResponse? GetResponse(NeoResourceRequest request)
        {
            if (request.Uri.Scheme != scheme) return NeoResourceResponse.Empty(400, "Bad Request");
            return pages.TryGetValue(request.Uri.AbsolutePath, out var html)
                ? NeoResourceResponse.FromBytes(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8")
                : NeoResourceResponse.Empty(404, "Not Found");
        }
    }

    /// <summary>A web server on the loopback interface that records what it is asked for.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();

        internal LoopbackServer()
        {
            _listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = AcceptAsync();
        }

        internal string Origin { get; }
        internal string RedirectTarget { get; set; } = "/refused?by=redirect";

        /// <summary>Gets the method and the path of each request, in the order of their arrival.</summary>
        internal ConcurrentQueue<string> Requests { get; } = new();

        public void Dispose()
        {
            _stopping.Cancel();
            _listener.Dispose();
            _stopping.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stopping.Token).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using var owned = client;
                var stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                var length = 0;
                while (length < buffer.Length && buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length), _stopping.Token).ConfigureAwait(false);
                    if (read == 0) return;
                    length += read;
                }

                // "GET /path?query HTTP/1.1"
                var line = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n")[0].Split(' ');
                if (line.Length < 2) return;
                var path = line[1].Split('?')[0];
                if (path == "/favicon.ico") return;
                Requests.Enqueue($"{line[0]} {path}");
                if (path == "/silent")
                {
                    await Task.Delay(Timeout.Infinite, _stopping.Token).ConfigureAwait(false);
                    return;
                }

                const string body = "<!doctype html><title>Served</title><p>Served</p>";
                var response = path == "/redirect"
                    ? $"HTTP/1.1 302 Found\r\nLocation: {RedirectTarget}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        }
    }
}
