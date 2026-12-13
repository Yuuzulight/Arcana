using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Arcana.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Arcana.Runtime.Tests;

[TestClass]
public sealed class FolioApiBackendTests
{
    [TestMethod]
    public async Task FolioStreamsChangingFramesWithoutPageApiPolling()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable)) Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to the native broker.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var browser = new FolioBrowserBackend(executable!);
        await using var api = new ArcanaApiServer(browser, "folio-native-frames");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-native-frames");
        using var created = await client.PostAsJsonAsync("v1/pages", new
        {
            html = "<!doctype html><body><div id='counter'>0</div><script>let n=0;setInterval(()=>{document.querySelector('#counter').textContent=String(++n);document.body.style.background=n%2?'red':'blue';},300)</script></body>"
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync(timeout.Token));
        var page = await created.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
        var id = page.GetProperty("pageId").GetString();
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer folio-native-frames");
        await socket.ConnectAsync(new UriBuilder(api.Endpoint) { Scheme = "ws", Path = "v1/events", Query = $"pageId={id}&event=Page.screencastFrame" }.Uri, timeout.Token);
        var frames = new HashSet<string>(StringComparer.Ordinal);
        var receivedFrames = 0;
        var buffer = new byte[8192];
        while (receivedFrames < 3)
        {
            using var message = new MemoryStream();
            System.Net.WebSockets.ValueWebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                Assert.AreEqual(System.Net.WebSockets.WebSocketMessageType.Text, received.MessageType);
                message.Write(buffer, 0, received.Count);
                Assert.IsTrue(message.Length < 16 * 1024 * 1024, "Frame event exceeded the test message limit.");
            } while (!received.EndOfMessage);
            using var evt = JsonDocument.Parse(message.ToArray());
            Assert.AreEqual("Page.screencastFrame", evt.RootElement.GetProperty("name").GetString());
            Assert.AreEqual(id, evt.RootElement.GetProperty("pageId").GetString());
            var data = evt.RootElement.GetProperty("data");
            var png = data.GetProperty("data").GetBytesFromBase64();
            CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
            Assert.IsTrue(data.GetProperty("metadata").GetProperty("width").GetInt32() > 0);
            frames.Add(Convert.ToBase64String(png));
            receivedFrames++;
        }
        Assert.IsTrue(frames.Count > 1, "Timer-driven page changes must produce different frames without API polling.");
        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "finished", closeTimeout.Token);
        using var deleted = await client.DeleteAsync($"v1/pages/{id}", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [TestMethod]
    public async Task FolioApiDeletesTheTabAfterItsBrokerExits()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to run the tab cleanup regression.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var browser = new FolioBrowserBackend(executable!);
        await using var api = new ArcanaApiServer(browser, "broker-exit-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "broker-exit-token");
        using var created = await client.PostAsJsonAsync("v1/pages", new { }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var page = JsonDocument.Parse(await created.Content.ReadAsStringAsync(timeout.Token));
        var pageId = page.RootElement.GetProperty("pageId").GetString();
        var tab = (await browser.GetTabsAsync(timeout.Token)).Single();
        using var process = Process.GetProcessById(browser.GetBrokerProcessId(tab.TargetId));
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(timeout.Token);

        using var deleted = await client.DeleteAsync($"v1/pages/{pageId}", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        using var tabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(0, tabs.RootElement.GetArrayLength());
        using var snapshot = await client.GetAsync($"v1/pages/{pageId}/snapshot", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, snapshot.StatusCode);
    }

    [TestMethod]
    public async Task FolioConnectionClosesAfterBrokerProcessExits()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to run the broker-exit regression.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var connection = await FolioBrowserBackend.BrokerConnection.StartAsync(executable!, [], timeout.Token);
        using var process = Process.GetProcessById(connection.ProcessId);
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(timeout.Token);
        var result = await connection.CloseAsync(timeout.Token);
        Assert.IsTrue(result.GetProperty("ok").GetBoolean());
    }

    [TestMethod]
    public async Task FolioPageRemainsUsableAfterAPreCanceledRequest()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to run the cancellation regression.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var browser = new FolioBrowserBackend(executable!);
        var page = await browser.NewPageAsync(cancellationToken: timeout.Token);
        var canceled = new CancellationToken(canceled: true);
        try
        {
            await page.EvaluateAsync("1", canceled);
            Assert.Fail("The canceled request should throw.");
        }
        catch (OperationCanceledException)
        {
            // The request was canceled before it reached the broker.
        }

        var result = await page.EvaluateAsync("21 * 2", timeout.Token);
        Assert.AreEqual(42, result.GetInt32());
    }

    [TestMethod]
    public async Task FolioApiUsesSandboxedInlineDocumentAndRejectsUnsupportedOperations()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable)) Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to a built Folio.ContentHost executable to run the sandboxed Folio API test.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var browser = new FolioBrowserBackend(executable!);
        await using var api = new ArcanaApiServer(browser, "folio-test-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-test-token");

        using var createdResponse = await client.PostAsJsonAsync("v1/pages", new
        {
            html = "<!doctype html><html><head><title>Folio Fixture</title></head><body><button>Folio sandbox fixture</button><script>window.fixtureCount=7</script></body></html>"
        }, timeout.Token);
        var createdBody = await createdResponse.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, createdResponse.StatusCode, createdBody);
        using var created = JsonDocument.Parse(createdBody);
        var id = created.RootElement.GetProperty("pageId").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(id));

        using var snapshotResponse = await client.GetAsync($"v1/pages/{id}/snapshot", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, snapshotResponse.StatusCode);
        using var snapshot = JsonDocument.Parse(await snapshotResponse.Content.ReadAsStringAsync(timeout.Token));
        Assert.AreEqual("Folio Fixture", snapshot.RootElement.GetProperty("title").GetString());
        StringAssert.Contains(snapshot.RootElement.GetProperty("text").GetString(), "Folio sandbox fixture");
        Assert.AreEqual("button", snapshot.RootElement.GetProperty("elements")[0].GetProperty("tag").GetString());

        using var evaluateResponse = await client.PostAsJsonAsync($"v1/pages/{id}/evaluate", new { expression = "window.fixtureCount++" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, evaluateResponse.StatusCode);
        Assert.AreEqual(7, await evaluateResponse.Content.ReadFromJsonAsync<int>(cancellationToken: timeout.Token));
        using var sideEffectResponse = await client.PostAsJsonAsync($"v1/pages/{id}/evaluate", new { expression = "window.fixtureCount" }, timeout.Token);
        Assert.AreEqual(8, await sideEffectResponse.Content.ReadFromJsonAsync<int>(cancellationToken: timeout.Token));

        var previousReference = snapshot.RootElement.GetProperty("elements")[0].GetProperty("reference").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(previousReference));
        using var sameDocument = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{id}/snapshot", timeout.Token));
        Assert.AreEqual(previousReference, sameDocument.RootElement.GetProperty("elements")[0].GetProperty("reference").GetString());

        using var reloaded = await client.PostAsJsonAsync($"v1/pages/{id}/reload", new { }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, reloaded.StatusCode, await reloaded.Content.ReadAsStringAsync(timeout.Token));
        using var resetState = await client.PostAsJsonAsync($"v1/pages/{id}/evaluate", new { expression = "window.fixtureCount" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, resetState.StatusCode);
        Assert.AreEqual(7, await resetState.Content.ReadFromJsonAsync<int>(cancellationToken: timeout.Token));

        using var unsupportedNavigation = await client.PostAsJsonAsync($"v1/pages/{id}/navigate", new { url = "https://example.com" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotImplemented, unsupportedNavigation.StatusCode);
        using var screenshot = await client.GetAsync($"v1/pages/{id}/screenshot", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, screenshot.StatusCode);
        Assert.AreEqual("image/png", screenshot.Content.Headers.ContentType?.MediaType);
        var png = await screenshot.Content.ReadAsByteArrayAsync(timeout.Token);
        Assert.IsTrue(png.Length > 33);
        CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.IsTrue(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) > 0);
        Assert.IsTrue(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) > 0);
        using var unsupportedJpeg = await client.GetAsync($"v1/pages/{id}/screenshot?format=jpeg", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotImplemented, unsupportedJpeg.StatusCode);
        using var cookiesResponse = await client.GetAsync($"v1/pages/{id}/cookies", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, cookiesResponse.StatusCode);
        using var logsResponse = await client.GetAsync($"v1/pages/{id}/logs", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, logsResponse.StatusCode);
        using var newSnapshot = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{id}/snapshot", timeout.Token));
        Assert.AreNotEqual(previousReference, newSnapshot.RootElement.GetProperty("elements")[0].GetProperty("reference").GetString());
        using var staleClick = await client.PostAsJsonAsync($"v1/pages/{id}/click", new { @ref = previousReference }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Conflict, staleClick.StatusCode);

        using var failedCreate = await client.PostAsJsonAsync("v1/pages", new { url = "https://example.com" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotImplemented, failedCreate.StatusCode);
        using var tabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(1, tabs.RootElement.GetArrayLength(), "A rejected external navigation must retire its just-created sandboxed page.");

        using var deleted = await client.DeleteAsync($"v1/pages/{id}", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        using var emptyTabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(0, emptyTabs.RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task FolioNavigationRefusesAnUnlistedOriginAndRetiresThePage()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_NAVIGATION_BROKER");
        if (string.IsNullOrWhiteSpace(executable)) Assert.Inconclusive("Set ARCANA_TEST_FOLIO_NAVIGATION_BROKER to the navigation-enabled Folio host.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(executable!, ["https://allowed.invalid/fixtures/"]);
        await using var api = new ArcanaApiServer(browser, "folio-navigation-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-navigation-token");

        using var response = await client.PostAsJsonAsync("v1/pages", new { url = "https://denied.invalid/" }, timeout.Token);
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, json);
        using var error = JsonDocument.Parse(json);
        Assert.AreEqual("policy_refused", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        using var tabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(0, tabs.RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task FolioNavigationLoadsTheAllowedHttpsDocument()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_NAVIGATION_BROKER");
        var fixture = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_HTTPS_FIXTURE");
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(fixture))
            Assert.Inconclusive("Set the navigation broker and HTTPS fixture URL to run the live navigation test.");
        var url = new Uri(fixture!);
        var expectedUrl = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_HTTPS_FINAL_URL") ?? url.AbsoluteUri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(executable!, [url.GetLeftPart(UriPartial.Authority)]);
        await using var api = new ArcanaApiServer(browser, "folio-navigation-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-navigation-token");

        using var response = await client.PostAsJsonAsync("v1/pages", new { url = url.AbsoluteUri }, timeout.Token);
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, json);
        using var page = JsonDocument.Parse(json);
        Assert.AreEqual(expectedUrl, page.RootElement.GetProperty("url").GetString());
        using var snapshot = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{page.RootElement.GetProperty("pageId").GetString()}/snapshot", timeout.Token));
        var root = snapshot.RootElement;
        Assert.AreEqual(expectedUrl, root.GetProperty("url").GetString());
        using var tabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(expectedUrl, tabs.RootElement[0].GetProperty("url").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(root.GetProperty("text").GetString()));

        var pagePath = $"v1/pages/{page.RootElement.GetProperty("pageId").GetString()}";
        await Navigate("about:blank");
        await AssertHistory("back", expectedUrl);

        using var refused = await client.PostAsJsonAsync($"{pagePath}/navigate", new { url = "https://denied.invalid/" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync(timeout.Token));
        await AssertCurrentUrl(expectedUrl);
        await AssertHistory("forward", "about:blank");

        await AssertHistory("back", expectedUrl);
        await Navigate(expectedUrl);
        await AssertHistory("forward", expectedUrl);

        async Task Navigate(string url)
        {
            using var move = await client.PostAsJsonAsync($"{pagePath}/navigate", new { url }, timeout.Token);
            Assert.IsTrue(move.IsSuccessStatusCode, await move.Content.ReadAsStringAsync(timeout.Token));
            await AssertCurrentUrl(url);
        }

        async Task AssertHistory(string action, string expected)
        {
            using var move = await client.PostAsJsonAsync($"{pagePath}/{action}", new { }, timeout.Token);
            Assert.IsTrue(move.IsSuccessStatusCode, await move.Content.ReadAsStringAsync(timeout.Token));
            await AssertCurrentUrl(expected);
        }

        async Task AssertCurrentUrl(string expected)
        {
            using var current = JsonDocument.Parse(await client.GetStringAsync($"{pagePath}/snapshot", timeout.Token));
            Assert.AreEqual(expected, current.RootElement.GetProperty("url").GetString());
        }
    }

    [TestMethod]
    public async Task FolioNavigationRefusesARedirectOutsideTheAllowedPath()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_NAVIGATION_BROKER");
        if (string.IsNullOrWhiteSpace(executable) || Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_LIVE_WEB") != "1")
            Assert.Inconclusive("Set the navigation broker and ARCANA_TEST_FOLIO_LIVE_WEB=1 to run the public HTTPS fixture.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(executable!, ["https://httpbingo.org/redirect-to"]);
        await using var api = new ArcanaApiServer(browser, "folio-redirect-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-redirect-token");

        using var response = await client.PostAsJsonAsync("v1/pages",
            new { url = "https://httpbingo.org/redirect-to?url=%2Fhtml" }, timeout.Token);
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, json);
        using var error = JsonDocument.Parse(json);
        Assert.AreEqual("policy_refused", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        using var tabs = JsonDocument.Parse(await client.GetStringAsync("v1/tabs", timeout.Token));
        Assert.AreEqual(0, tabs.RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task FolioNavigationRetainsStorageWithoutExposingItToAnotherOrigin()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_NAVIGATION_BROKER");
        if (string.IsNullOrWhiteSpace(executable) || Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_LIVE_WEB") != "1")
            Assert.Inconclusive("Set the navigation broker and ARCANA_TEST_FOLIO_LIVE_WEB=1 to run the public HTTPS fixtures.");

        const string firstOrigin = "https://example.com";
        const string secondOrigin = "https://httpbingo.org";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(executable!, [firstOrigin, secondOrigin]);
        await using var api = new ArcanaApiServer(browser, "folio-storage-test");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-storage-test");

        using var created = await client.PostAsJsonAsync("v1/pages", new { url = firstOrigin + "/" }, timeout.Token);
        var pageJson = await created.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, pageJson);
        using var page = JsonDocument.Parse(pageJson);
        var route = $"v1/pages/{page.RootElement.GetProperty("pageId").GetString()}";
        const string readStorage = "[location.origin, localStorage.getItem('arcana-test'), sessionStorage.getItem('arcana-test'), localStorage.getItem('__proto__')]";
        const string seedStorage = "(localStorage.setItem('arcana-test', 'local'), sessionStorage.setItem('arcana-test', 'session'), localStorage.setItem('__proto__', 'data'), true)";
        await Evaluate(seedStorage);
        var before = await Evaluate(readStorage);
        Assert.AreEqual(firstOrigin, before[0].GetString(), before.GetRawText());
        Assert.AreEqual("local", before[1].GetString());
        Assert.AreEqual("session", before[2].GetString());
        Assert.AreEqual("data", before[3].GetString());
        using var exportedResponse = await client.GetAsync($"{route}/storage", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, exportedResponse.StatusCode, await exportedResponse.Content.ReadAsStringAsync(timeout.Token));
        var exported = await exportedResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);

        using var sibling = await client.PostAsJsonAsync("v1/pages", new { url = firstOrigin + "/" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, sibling.StatusCode, await sibling.Content.ReadAsStringAsync(timeout.Token));
        var siblingPage = await sibling.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
        var siblingRoute = $"v1/pages/{siblingPage.GetProperty("pageId").GetString()}";
        Assert.AreEqual(JsonValueKind.Null, (await Evaluate(readStorage, siblingRoute))[2].ValueKind);
        await Evaluate("(sessionStorage.setItem('arcana-test', 'sibling'), true)", siblingRoute);
        Assert.AreEqual("session", (await Evaluate(readStorage))[2].GetString());
        Assert.AreEqual("sibling", (await Evaluate(readStorage, siblingRoute))[2].GetString());
        using var closedSibling = await client.DeleteAsync(siblingRoute, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, closedSibling.StatusCode);

        using var navigated = await client.PostAsJsonAsync($"{route}/navigate", new { url = secondOrigin + "/html" }, timeout.Token);
        Assert.IsTrue(navigated.IsSuccessStatusCode, await navigated.Content.ReadAsStringAsync(timeout.Token));
        var after = await Evaluate(readStorage);
        using var wrongOrigin = await client.PutAsJsonAsync($"{route}/storage", exported, timeout.Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongOrigin.StatusCode);
        Assert.AreEqual(after.GetRawText(), (await Evaluate(readStorage)).GetRawText());
        Assert.AreEqual(secondOrigin, after[0].GetString());
        Assert.AreEqual(JsonValueKind.Null, after[1].ValueKind);
        Assert.AreEqual(JsonValueKind.Null, after[2].ValueKind);

        using var back = await client.PostAsJsonAsync($"{route}/back", new { }, timeout.Token);
        Assert.IsTrue(back.IsSuccessStatusCode, await back.Content.ReadAsStringAsync(timeout.Token));
        var returned = await Evaluate(readStorage);

        // Reseed after capturing the back-navigation result so reload is checked independently.
        await Evaluate(seedStorage);
        using var reload = await client.PostAsJsonAsync($"{route}/reload", new { }, timeout.Token);
        Assert.IsTrue(reload.IsSuccessStatusCode, await reload.Content.ReadAsStringAsync(timeout.Token));
        var reloaded = await Evaluate(readStorage);

        Assert.AreEqual(returned.GetRawText(), reloaded.GetRawText(), "Back and reload should expose the same retained values.");
        Assert.AreEqual(firstOrigin, returned[0].GetString());
        Assert.AreEqual("local", returned[1].GetString(), $"Expected localStorage to survive back and reload. Back: {returned}; reload: {reloaded}");
        Assert.AreEqual("session", returned[2].GetString(), $"Expected sessionStorage to survive back and reload. Back: {returned}; reload: {reloaded}");

        using var closed = await client.DeleteAsync(route, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, closed.StatusCode);
        using var replacement = await client.PostAsJsonAsync("v1/pages", new { url = firstOrigin + "/" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, replacement.StatusCode, await replacement.Content.ReadAsStringAsync(timeout.Token));
        var replacementPage = await replacement.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
        route = $"v1/pages/{replacementPage.GetProperty("pageId").GetString()}";
        Assert.AreEqual(JsonValueKind.Null, (await Evaluate(readStorage))[1].ValueKind);
        using var unsupportedCookies = await client.PutAsJsonAsync($"{route}/storage", new
        {
            origin = firstOrigin,
            localStorage = new Dictionary<string, string> { ["arcana-test"] = "should-not-apply" },
            sessionStorage = new Dictionary<string, string>(),
            cookies = new[] { new { name = "fixture", value = "value" } }
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotImplemented, unsupportedCookies.StatusCode);
        Assert.AreEqual(JsonValueKind.Null, (await Evaluate(readStorage))[1].ValueKind);
        using var restored = await client.PutAsJsonAsync($"{route}/storage", exported, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync(timeout.Token));
        Assert.AreEqual(before.GetRawText(), (await Evaluate(readStorage)).GetRawText());

        async Task<JsonElement> Evaluate(string expression, string? pageRoute = null)
        {
            using var response = await client.PostAsJsonAsync($"{pageRoute ?? route}/evaluate", new { expression }, timeout.Token);
            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, json);
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
    }

    [TestMethod]
    public async Task FolioStoragePersistsAcrossBrowserRestartsWithSameProfile()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to run the storage persistence regression.");

        var tempProfile = Path.Combine(Path.GetTempPath(), "arcana-folio-profile-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                await using var browser = new FolioBrowserBackend(executable!, profileDirectory: tempProfile);
                await using var api = new ArcanaApiServer(browser, "storage-persist-token", profileDirectory: tempProfile);
                api.Start();
                using var client = new HttpClient { BaseAddress = api.Endpoint };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "storage-persist-token");
                using var created = await client.PostAsJsonAsync("v1/pages", new
                {
                    html = "<!doctype html><html><body><script>localStorage.setItem('persisted-key', 'saved-data'); sessionStorage.setItem('ephemeral-key', 'tab-only');</script></body></html>"
                }, timeout.Token);
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                var pageId = (await created.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token)).GetProperty("pageId").GetString();
                using var evaluated = await client.PostAsJsonAsync($"v1/pages/{pageId}/evaluate", new { expression = "localStorage.getItem('persisted-key')" }, timeout.Token);
                Assert.AreEqual("saved-data", (await evaluated.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token)).GetString());
            }

            // Fresh browser restart with the same profile directory.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                await using var browser = new FolioBrowserBackend(executable!, profileDirectory: tempProfile);
                await using var api = new ArcanaApiServer(browser, "storage-persist-token", profileDirectory: tempProfile);
                api.Start();
                using var client = new HttpClient { BaseAddress = api.Endpoint };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "storage-persist-token");
                using var created = await client.PostAsJsonAsync("v1/pages", new
                {
                    html = "<!doctype html><html><body><script>window.loadedLocal = localStorage.getItem('persisted-key'); window.loadedSession = sessionStorage.getItem('ephemeral-key');</script></body></html>"
                }, timeout.Token);
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                var pageId = (await created.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token)).GetProperty("pageId").GetString();
                using var evalLocal = await client.PostAsJsonAsync($"v1/pages/{pageId}/evaluate", new { expression = "window.loadedLocal" }, timeout.Token);
                Assert.AreEqual("saved-data", (await evalLocal.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token)).GetString());
                using var evalSession = await client.PostAsJsonAsync($"v1/pages/{pageId}/evaluate", new { expression = "window.loadedSession" }, timeout.Token);
                Assert.AreEqual(JsonValueKind.Null, (await evalSession.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token)).ValueKind);
            }
        }
        finally
        {
            if (Directory.Exists(tempProfile))
            {
                try { Directory.Delete(tempProfile, true); } catch { }
            }
        }
    }

    [TestMethod]
    public async Task FolioNavigationRunsARelativeExternalScript()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_NAVIGATION_BROKER");
        if (string.IsNullOrWhiteSpace(executable) || Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_LIVE_WEB") != "1")
            Assert.Inconclusive("Set the navigation broker and ARCANA_TEST_FOLIO_LIVE_WEB=1 to run the public HTTPS fixture.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(executable!, ["https://wpt.live"]);
        await using var api = new ArcanaApiServer(browser, "folio-script-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-script-token");

        const string fixture = "https://wpt.live/html/semantics/scripting-1/the-script-element/script-charset-01.html";
        using var response = await client.PostAsJsonAsync("v1/pages", new { url = fixture }, timeout.Token);
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, json);
        using var page = JsonDocument.Parse(json);
        var pageId = page.RootElement.GetProperty("pageId").GetString();
        using var evaluated = await client.PostAsJsonAsync($"v1/pages/{pageId}/evaluate",
            new { expression = "document.body.textContent = window.getSomeString()" }, timeout.Token);
        var result = await evaluated.Content.ReadAsStringAsync(timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, evaluated.StatusCode, result);
        var scriptText = JsonSerializer.Deserialize<string>(result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(scriptText), "The external script should return text.");
        using var snapshot = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{pageId}/snapshot", timeout.Token));
        Assert.AreEqual(scriptText, snapshot.RootElement.GetProperty("text").GetString()?.Trim());

        using var reload = await client.PostAsJsonAsync($"v1/pages/{pageId}/reload", new { }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, reload.StatusCode, await reload.Content.ReadAsStringAsync(timeout.Token));
        using var reloaded = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{pageId}/snapshot", timeout.Token));
        Assert.AreEqual(fixture, reloaded.RootElement.GetProperty("url").GetString());
        Assert.AreNotEqual(scriptText, reloaded.RootElement.GetProperty("text").GetString()?.Trim());
    }

    [TestMethod]
    public async Task ArcanaCliDoesNotReportReadyWhenFolioDisablesTheSandbox()
    {
        var broker = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        var cli = Environment.GetEnvironmentVariable("ARCANA_TEST_ARCANA_CLI");
        if (string.IsNullOrWhiteSpace(broker) || string.IsNullOrWhiteSpace(cli))
            Assert.Inconclusive("Set the Folio broker and Arcana CLI paths to verify startup.");

        var start = CreateFolioApiStartInfo(cli!, broker!);
        start.Environment["FOLIO_UNSANDBOXED"] = "1";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var host = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Arcana.");
        try
        {
            var output = host.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = host.StandardError.ReadToEndAsync(timeout.Token);
            await host.WaitForExitAsync(timeout.Token);
            Assert.AreNotEqual(0, host.ExitCode);
            Assert.AreEqual("", await output);
            StringAssert.Contains(await error, "FOLIO_UNSANDBOXED disables the required content-process sandbox");
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
                await host.WaitForExitAsync();
            }
        }
    }

    [TestMethod]
    public async Task FolioApiForwardsPointerKeyboardTextAndWheelToDocument()
    {
        var broker = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_INPUT_BROKER");
        if (string.IsNullOrWhiteSpace(broker)) Assert.Inconclusive("An input-enabled Folio broker is required.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var browser = new FolioBrowserBackend(broker!);
        await using var api = new ArcanaApiServer(browser, "folio-input-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-input-token");

        using var created = await client.PostAsJsonAsync("v1/pages", new
        {
            html = """
                <body style="margin:0">
                <div id="scroller" style="height:200px;overflow:auto"><div style="height:2000px">
                <input id="field" style="width:200px;height:40px">
                <select id="choice"><option value="a">First</option><option value="b">Second</option></select>
                <script>
                window.changes = [];
                document.body.addEventListener("change", e => window.changes.push(e.target.value));
                window.presses = ""; window.wheelDelta = 0;
                document.getElementById("scroller").addEventListener("wheel", e => window.wheelDelta = e.deltaY);
                document.getElementById("field").addEventListener("keydown", e => window.presses = e.key);
                </script>
                </div></div></body>
                """
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync(timeout.Token));
        using var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync(timeout.Token));
        var page = $"v1/pages/{document.RootElement.GetProperty("pageId").GetString()}";

        using var controls = JsonDocument.Parse(await client.GetStringAsync($"{page}/snapshot", timeout.Token));
        var reference = controls.RootElement.GetProperty("elements")[0].GetProperty("reference").GetString();
        await Act("click", new { @ref = reference });
        await Act("type", new { value = "Folio" });
        await Act("press", new { key = "End" });
        using var typed = await client.PostAsJsonAsync($"{page}/evaluate",
            new { expression = "document.getElementById('field').value" }, timeout.Token);
        typed.EnsureSuccessStatusCode();
        Assert.AreEqual("Folio", await typed.Content.ReadFromJsonAsync<string>(cancellationToken: timeout.Token));
        var choice = controls.RootElement.GetProperty("elements")[1].GetProperty("reference").GetString();
        await Act("fill", new { @ref = reference, value = "Filled" });
        await Act("select", new { @ref = choice, value = "Second" });
        var beforeScroll = await Screenshot();
        await Act("scroll", new { deltaX = 0, deltaY = 300 });
        var afterScroll = await Screenshot();
        Assert.IsFalse(beforeScroll.AsSpan().SequenceEqual(afterScroll), "Scrolling should change the rendered view.");

        using var state = await client.PostAsJsonAsync($"{page}/evaluate", new
        {
            expression = "[document.getElementById('field').value, window.presses, window.wheelDelta, document.getElementById('scroller').scrollTop, document.getElementById('choice').value, window.changes]"
        }, timeout.Token);
        Assert.IsTrue(state.IsSuccessStatusCode, await state.Content.ReadAsStringAsync(timeout.Token));
        using var result = JsonDocument.Parse(await state.Content.ReadAsStringAsync(timeout.Token));
        Assert.AreEqual("Filled", result.RootElement[0].GetString());
        Assert.AreEqual("End", result.RootElement[1].GetString());
        Assert.AreEqual(300d, result.RootElement[2].GetDouble());
        Assert.AreEqual(300d, result.RootElement[3].GetDouble());
        Assert.AreEqual("b", result.RootElement[4].GetString());
        Assert.AreEqual("Filled", result.RootElement[5][0].GetString());
        Assert.AreEqual("b", result.RootElement[5][1].GetString());

        async Task<byte[]> Screenshot()
        {
            using var response = await client.GetAsync($"{page}/screenshot", timeout.Token);
            if (!response.IsSuccessStatusCode) Assert.Fail(await response.Content.ReadAsStringAsync(timeout.Token));
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }

        async Task Act(string operation, object body)
        {
            using var response = await client.PostAsJsonAsync($"{page}/{operation}", body, timeout.Token);
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
        }
    }

    [TestMethod]
    public async Task FolioBrokerRunsDomMutationAndProducesARealRenderedFrame()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Folio AppContainer rendering is verified on Windows.");
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
                Assert.Fail("CI must set ARCANA_TEST_FOLIO_BROKER to the pinned standalone Folio.ContentHost executable.");
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to a built Folio.ContentHost executable to verify rendered-frame evidence.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var start = new ProcessStartInfo(Path.GetFullPath(executable!))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--broker");
        start.ArgumentList.Add($"--arcana-parent-pid={Environment.ProcessId}");
        using var broker = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the standalone Folio broker.");
        var stderr = broker.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            using var hello = await BrokerRequestAsync(broker, "hello", new { }, timeout.Token);
            Assert.IsTrue(hello.RootElement.GetProperty("sandboxed").GetBoolean(), "Folio must confirm that its content worker is sandboxed.");
            Assert.AreEqual("Folio.ContentHost/native", hello.RootElement.GetProperty("engine").GetProperty("product").GetString());
            Assert.IsFalse(hello.RootElement.GetProperty("networkEnabled").GetBoolean(), "The qualification fixture must run without network access.");

            using var load = await BrokerRequestAsync(broker, "load", new
            {
                urlLabel = "about:blank",
                html = "<!doctype html><html><body><canvas id='surface' width='80' height='80'></canvas><p id='mutation'>before</p><script>window.count=1;const c=document.querySelector('#surface').getContext('2d');c.fillStyle='#e02030';c.fillRect(0,0,80,80)</script></body></html>"
            }, timeout.Token);
            Assert.IsTrue(load.RootElement.GetProperty("rendered").GetBoolean(), "The engine must report a rendered frame.");
            Assert.IsTrue(load.RootElement.GetProperty("displayItems").GetInt32() > 0, "The frame must contain rendered display items.");
            Assert.IsTrue(load.RootElement.GetProperty("canvasCommands").GetInt32() > 0, "The fixture must execute native canvas drawing commands.");
            Assert.IsTrue(load.RootElement.TryGetProperty("canvasFrame", out var canvasFrame), "The broker must return a real content-frame descriptor.");
            Assert.IsTrue(canvasFrame.GetProperty("sequence").GetInt64() > 0);
            Assert.IsTrue(canvasFrame.GetProperty("width").GetInt32() > 0 && canvasFrame.GetProperty("height").GetInt32() > 0);
            var pixelProbe = canvasFrame.GetProperty("pixelProbe");
            Assert.IsTrue(pixelProbe.GetProperty("changedPixels").GetInt32() > 0, "The read-back frame must contain non-background pixels.");

            using var evaluate = await BrokerRequestAsync(broker, "evaluate", new
            {
                expression = "(()=>{window.count++;document.querySelector('#mutation').textContent='DOM mutated '+window.count;return window.count})()"
            }, timeout.Token);
            Assert.AreEqual("2", evaluate.RootElement.GetProperty("value").GetString(), "The broker must return the observable JavaScript side effect.");
            using var snapshot = await BrokerRequestAsync(broker, "snapshot", new { }, timeout.Token);
            StringAssert.Contains(snapshot.RootElement.GetProperty("snapshot").GetProperty("text").GetString(), "DOM mutated 2");
        }
        finally
        {
            if (!broker.HasExited)
            {
                try { _ = await BrokerRequestAsync(broker, "close", new { }, timeout.Token); }
                catch { broker.Kill(entireProcessTree: true); }
                if (!broker.HasExited) await broker.WaitForExitAsync(CancellationToken.None);
            }
        }
        Assert.AreEqual(0, broker.ExitCode, "Folio broker exited with an error: " + await stderr);
    }

    private static async Task<JsonDocument> BrokerRequestAsync(Process broker, string operation, object payload, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, object?>
        {
            ["id"] = requestId,
            ["op"] = operation
        };
        foreach (var property in payload.GetType().GetProperties()) fields[property.Name] = property.GetValue(payload);
        var request = JsonSerializer.Serialize(fields);
        await broker.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
        await broker.StandardInput.FlushAsync(cancellationToken);
        var line = await broker.StandardOutput.ReadLineAsync(cancellationToken)
            ?? throw new InvalidOperationException("Folio broker closed stdout without a response: " + await broker.StandardError.ReadToEndAsync(cancellationToken));
        var response = JsonDocument.Parse(line);
        if (!response.RootElement.TryGetProperty("id", out var responseId) || responseId.GetString() != requestId)
        {
            response.Dispose();
            throw new InvalidDataException("Folio broker returned a response for a different qualification request.");
        }
        if (response.RootElement.GetProperty("ok").ValueKind != JsonValueKind.True)
        {
            var details = response.RootElement.GetProperty("error").GetProperty("message").GetString();
            response.Dispose();
            throw new InvalidOperationException($"Folio broker {operation} failed: {details}");
        }
        return response;
    }

    [TestMethod]
    public async Task ArcanaHostExitReleasesBrokerAndSandboxWorker()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Folio AppContainer process cleanup is verified on Windows.");
        var broker = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        var cli = Environment.GetEnvironmentVariable("ARCANA_TEST_ARCANA_CLI");
        if (string.IsNullOrWhiteSpace(broker) || string.IsNullOrWhiteSpace(cli))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER and ARCANA_TEST_ARCANA_CLI to verify process cleanup after an Arcana host exit.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var before = GetProcessIds(broker!);
        var start = CreateFolioApiStartInfo(cli!, broker!);

        using var host = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the Arcana API test host.");
        var stderr = host.StandardError.ReadToEndAsync();
        try
        {
            var readyLine = await host.StandardOutput.ReadLineAsync(timeout.Token);
            if (readyLine is null)
            {
                await host.WaitForExitAsync(timeout.Token);
                Assert.Fail("Arcana API host exited before reporting readiness: " + await stderr);
            }
            using var ready = JsonDocument.Parse(readyLine);
            var endpoint = new Uri(ready.RootElement.GetProperty("endpoint").GetString()!);
            using var client = new HttpClient { BaseAddress = endpoint };
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "crash-cleanup-test");
            using var page = await client.PostAsJsonAsync("v1/pages", new { html = "<!doctype html><title>Crash cleanup</title><body>live</body>" }, timeout.Token);
            Assert.AreEqual(HttpStatusCode.Created, page.StatusCode, await page.Content.ReadAsStringAsync(timeout.Token));

            var spawned = Array.Empty<int>();
            for (var attempt = 0; attempt < 100; attempt++)
            {
                spawned = GetProcessIds(broker!).Except(before).ToArray();
                if (spawned.Length >= 2) break;
                await Task.Delay(100, timeout.Token);
            }
            Assert.IsTrue(spawned.Length >= 2, "The API should own a broker and a separately sandboxed Folio worker.");

            host.Kill();
            await host.WaitForExitAsync(timeout.Token);
            var remaining = spawned;
            for (var attempt = 0; attempt < 150; attempt++)
            {
                remaining = spawned.Intersect(GetProcessIds(broker!)).ToArray();
                if (remaining.Length == 0) break;
                await Task.Delay(100, timeout.Token);
            }
            Assert.AreEqual(0, remaining.Length, "Folio broker and sandbox worker must exit after their Arcana parent process dies.");
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill();
                await host.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [TestMethod]
    public async Task FolioApiSupportsCookiesLogsViewportInputInterceptionAndEvents()
    {
        var executable = Environment.GetEnvironmentVariable("ARCANA_TEST_FOLIO_BROKER");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Set ARCANA_TEST_FOLIO_BROKER to run the Folio Page API parity test.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var site = new TestSite();
        await using var browser = new FolioBrowserBackend(executable!, [site.Origin], allowPrivateNetwork: true);
        await using var api = new ArcanaApiServer(browser, "folio-parity-token");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "folio-parity-token");

        using var created = await client.PostAsJsonAsync("v1/pages", new { url = site.Origin + "/" }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync(timeout.Token));
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync(timeout.Token));
        var id = createdDoc.RootElement.GetProperty("pageId").GetString()!;

        using var socket = new System.Net.WebSockets.ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer folio-parity-token");
        var wsUri = new UriBuilder(api.Endpoint) { Scheme = "ws", Path = "v1/events", Query = $"pageId={id}" }.Uri;
        await socket.ConnectAsync(wsUri, timeout.Token);
        var seenScreencast = false;
        var receiveTask = Task.Run(async () =>
        {
            var buf = new byte[1024 * 1024];
            while (!timeout.Token.IsCancellationRequested && socket.State == System.Net.WebSockets.WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                System.Net.WebSockets.WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buf, timeout.Token);
                    if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, result.Count);
                } while (!result.EndOfMessage);

                using var evtDoc = JsonDocument.Parse(ms.ToArray());
                if (evtDoc.RootElement.TryGetProperty("name", out var nameEl) && nameEl.GetString() == "Page.screencastFrame" &&
                    evtDoc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.TryGetProperty("data", out var pngEl) &&
                    !string.IsNullOrWhiteSpace(pngEl.GetString()))
                {
                    seenScreencast = true;
                    return;
                }
            }
        }, timeout.Token);

        using var setCookies = await client.PutAsJsonAsync($"v1/pages/{id}/cookies", new[]
        {
            new { name = "folio_session", value = "cookie_ok_42", url = site.Origin, path = "/" }
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, setCookies.StatusCode, await setCookies.Content.ReadAsStringAsync(timeout.Token));
        var cookiesText = await client.GetStringAsync($"v1/pages/{id}/cookies", timeout.Token);
        StringAssert.Contains(cookiesText, "cookie_ok_42");

        using var viewport = await client.PostAsJsonAsync($"v1/pages/{id}/viewport", new { width = 960, height = 640 }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, viewport.StatusCode);
        using var resizedShot = await client.GetAsync($"v1/pages/{id}/screenshot", timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, resizedShot.StatusCode);
        var pngBytes = await resizedShot.Content.ReadAsByteArrayAsync(timeout.Token);
        Assert.AreEqual(960, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(16, 4)));
        Assert.AreEqual(640, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(20, 4)));

        using var routeSet = await client.PostAsJsonAsync($"v1/pages/{id}/route", new
        {
            rules = new[]
            {
                new { urlPattern = "*/api", action = "fulfill", status = 200, contentType = "application/json", body = "{\"message\":\"intercepted\"}" }
            }
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, routeSet.StatusCode);

        using var fetched = await client.PostAsJsonAsync($"v1/pages/{id}/evaluate", new
        {
            expression = "(async () => { console.log('folio-parity-log'); const r = await fetch('/api'); return (await r.json()).message; })()"
        }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, fetched.StatusCode);

        using var waitIdle = await client.PostAsJsonAsync($"v1/pages/{id}/wait", new { condition = "networkidle", value = "", timeoutMs = 5000 }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, waitIdle.StatusCode);

        var htmlPage = """
            <!doctype html><html><body>
            <button id="hoverBtn" style="position:fixed;left:20px;top:20px;width:90px;height:30px">Hover</button>
            <div id="clickTarget" style="position:fixed;left:20px;top:70px;width:90px;height:40px">Box</div>
            <input id="fileInput" type="file" />
            <script>
              window.__moved = 0; window.__ctx = 0; window.__dbl = 0;
              document.getElementById('hoverBtn').addEventListener('pointermove', () => window.__moved++);
              document.getElementById('clickTarget').addEventListener('contextmenu', () => window.__ctx++);
              document.getElementById('clickTarget').addEventListener('dblclick', () => window.__dbl++);
              console.log('folio-parity-log');
            </script></body></html>
            """;
        using var inlinePage = await client.PostAsJsonAsync("v1/pages", new { html = htmlPage }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.Created, inlinePage.StatusCode);
        using var inlineDoc = JsonDocument.Parse(await inlinePage.Content.ReadAsStringAsync(timeout.Token));
        var inlineId = inlineDoc.RootElement.GetProperty("pageId").GetString()!;

        using var snap = JsonDocument.Parse(await client.GetStringAsync($"v1/pages/{inlineId}/snapshot", timeout.Token));
        var hoverRef = snap.RootElement.GetProperty("elements").EnumerateArray()
            .First(e => e.GetProperty("name").GetString() == "Hover").GetProperty("reference").GetString()!;
        var uploadRef = snap.RootElement.GetProperty("elements").EnumerateArray()
            .First(e => e.GetProperty("tag").GetString() == "input").GetProperty("reference").GetString()!;

        using var hovered = await client.PostAsJsonAsync($"v1/pages/{inlineId}/hover", new { @ref = hoverRef }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, hovered.StatusCode);
        using var rightClick = await client.PostAsJsonAsync($"v1/pages/{inlineId}/click-at", new { x = 50, y = 90, button = "right", clickCount = 1 }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, rightClick.StatusCode);
        using var dblClick = await client.PostAsJsonAsync($"v1/pages/{inlineId}/click-at", new { x = 50, y = 90, button = "left", clickCount = 2 }, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, dblClick.StatusCode);

        var tempUpload = Path.Combine(Path.GetTempPath(), $"folio-upload-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempUpload, "folio upload bytes", timeout.Token);
        try
        {
            using var uploaded = await client.PostAsJsonAsync($"v1/pages/{inlineId}/upload", new { @ref = uploadRef, path = tempUpload }, timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, uploaded.StatusCode);
            using var state = await client.PostAsJsonAsync($"v1/pages/{inlineId}/evaluate", new
            {
                expression = "JSON.stringify({ moved: window.__moved, ctx: window.__ctx, dbl: window.__dbl, file: document.getElementById('fileInput').files[0].name })"
            }, timeout.Token);
            var evalJson = await state.Content.ReadFromJsonAsync<string>(cancellationToken: timeout.Token);
            using var parsedState = JsonDocument.Parse(evalJson!);
            Assert.IsTrue(parsedState.RootElement.GetProperty("moved").GetInt32() > 0);
            Assert.IsTrue(parsedState.RootElement.GetProperty("ctx").GetInt32() > 0);
            Assert.IsTrue(parsedState.RootElement.GetProperty("dbl").GetInt32() > 0);
            Assert.AreEqual(Path.GetFileName(tempUpload), parsedState.RootElement.GetProperty("file").GetString());
        }
        finally
        {
            if (File.Exists(tempUpload)) File.Delete(tempUpload);
        }

        string logsText = "";
        for (var i = 0; i < 40; i++)
        {
            logsText = await client.GetStringAsync($"v1/pages/{inlineId}/logs", timeout.Token);
            if (logsText.Contains("folio-parity-log", StringComparison.Ordinal)) break;
            await Task.Delay(50, timeout.Token);
        }
        StringAssert.Contains(logsText, "folio-parity-log");

        await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromSeconds(10), timeout.Token));
        Assert.IsTrue(seenScreencast, "Expected Page.screencastFrame over /v1/events for Folio page.");
    }

    private static ProcessStartInfo CreateFolioApiStartInfo(string cli, string broker)
    {
        var cliPath = Path.GetFullPath(cli);
        var cliIsAssembly = Path.GetExtension(cliPath).Equals(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(cliIsAssembly ? "dotnet" : cliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (cliIsAssembly) start.ArgumentList.Add(cliPath);
        start.ArgumentList.Add("api");
        start.ArgumentList.Add("--backend=folio");
        start.ArgumentList.Add($"--folio-broker={broker}");
        start.ArgumentList.Add("--port=0");
        start.ArgumentList.Add("--token=crash-cleanup-test");

        return start;
    }

    private static int[] GetProcessIds(string executablePath)
    {
        var processName = Path.GetFileNameWithoutExtension(executablePath);
        return Process.GetProcessesByName(processName)
            .Where(process =>
            {
                try { return string.Equals(Path.GetFullPath(process.MainModule?.FileName ?? ""), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
            })
            .Select(process =>
            {
                try { return process.Id; }
                finally { process.Dispose(); }
            })
            .ToArray();
    }
}
