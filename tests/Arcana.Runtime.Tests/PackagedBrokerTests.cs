using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Arcana.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Arcana.Runtime.Tests;

[TestClass, DoNotParallelize]
public sealed class PackagedBrokerTests
{
    private static string GetBroker()
    {
        var root = Environment.GetEnvironmentVariable("ARCANA_TEST_PACKAGE");
        if (string.IsNullOrWhiteSpace(root)) Assert.Inconclusive("Set ARCANA_TEST_PACKAGE to the extracted Windows package.");
        Assert.AreEqual("0", Environment.GetEnvironmentVariable("FOLIO_GPU_WORKER"));
        var dir = Path.Combine(root!, "engines", "folio", "current");
        var exe = Path.Combine(dir, "Folio.ContentHost.exe");
        var package = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(root!, "arcana-build.json")));
        var native = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(dir, "native-build.json")));
        Assert.IsFalse(native.GetProperty("sourceDirty").GetBoolean());
        Assert.AreEqual(package.GetProperty("folioCommit").GetString(), native.GetProperty("sourceCommit").GetString());
        using var file = File.OpenRead(exe);
        var hash = Convert.ToHexStringLower(SHA256.HashData(file));
        Assert.AreEqual(package.GetProperty("folioBrokerSha256").GetString(), hash);
        Assert.AreEqual(native.GetProperty("executableSha256").GetString(), hash);
        return exe;
    }

    [TestMethod]
    public async Task OfflineHandshakeConfirmsSandboxAndDisabledNetwork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var browser = new FolioBrowserBackend(GetBroker());
        await browser.VerifyStartupAsync(timeout.Token);
        Assert.AreEqual(0, (await browser.GetTabsAsync(timeout.Token)).Count);
    }

    [TestMethod]
    public async Task LoopbackSessionEnforcesToolAccessAndExitsCleanly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var site = new TestSite();
        await using var browser = new FolioBrowserBackend(GetBroker(), allowPrivateNetwork: true);
        await using var api = new ArcanaApiServer(browser, "package-test");
        api.Start();
        using var client = new HttpClient { BaseAddress = api.Endpoint };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "package-test");
        using var created = await client.PostAsJsonAsync("v1/pages", new { }, ct);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync(ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("pageId").GetString();
        var route = $"v1/pages/{id}";
        var tab = (await browser.GetTabsAsync(ct)).Single();
        using var broker = Process.GetProcessById(browser.GetBrokerProcessId(tab.TargetId));
        _ = broker.SafeHandle; // Retain the exit code after Arcana releases its process handle.
        using var denied = await client.PostAsJsonAsync($"{route}/navigate", new { url = "https://denied.invalid/" }, ct);
        Assert.AreEqual(HttpStatusCode.Conflict, denied.StatusCode);
        using var moved = await client.PostAsJsonAsync($"{route}/navigate", new { url = site.Origin + "/two" }, ct);
        Assert.AreEqual(HttpStatusCode.OK, moved.StatusCode, await moved.Content.ReadAsStringAsync(ct));

        using var untrusted = new HttpClient { BaseAddress = api.Endpoint };
        var action = new { expression = "document.title = 'Changed'" };
        using var refused = await untrusted.PostAsJsonAsync($"{route}/evaluate", action, ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
        async Task<string?> Title() => (await client.GetFromJsonAsync<JsonElement>($"{route}/snapshot", ct)).GetProperty("title").GetString();
        Assert.AreEqual("Second page", await Title());
        using var accepted = await client.PostAsJsonAsync($"{route}/evaluate", action, ct);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        Assert.AreEqual("Changed", await Title());

        using var closed = await client.DeleteAsync(route, ct);
        Assert.AreEqual(HttpStatusCode.NoContent, closed.StatusCode);
        await broker.WaitForExitAsync(ct);
        Assert.AreEqual(0, broker.ExitCode);
        Assert.AreEqual(0, (await browser.GetTabsAsync(ct)).Count);
        using var stale = await client.GetAsync($"{route}/snapshot", ct);
        Assert.AreEqual(HttpStatusCode.NotFound, stale.StatusCode);
    }
}
