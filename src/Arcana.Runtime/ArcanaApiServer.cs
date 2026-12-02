using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arcana.Runtime;

/// <summary>Versioned loopback transport for the engine-neutral page contract.</summary>
public sealed class ArcanaApiServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IArcanaBrowserBackend _browser;
    private readonly string _token;
    private readonly string? _profileDirectory;
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, IArcanaPageBackend> _pages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<object>> _logs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _logLifetimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly CancellationTokenSource _lifetime = new();
    private long _nextHandlerId;
    private Task? _loop;
    private bool _disposed;

    public ArcanaApiServer(IArcanaBrowserBackend browser, string token, int port = 0, string? profileDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _browser = browser;
        _token = token;
        _profileDirectory = profileDirectory;
        Port = port == 0 ? GetFreePort() : port;
        Endpoint = new Uri($"http://127.0.0.1:{Port}/");
        _listener.Prefixes.Add(Endpoint.ToString());
    }

    public ArcanaApiServer(ArcanaBrowser browser, string token, int port = 0, string? profileDirectory = null)
        : this((IArcanaBrowserBackend)browser, token, port, profileDirectory) { }

    public const string Version = ArcanaOptions.ApiVersion;
    public Uri Endpoint { get; }
    public int Port { get; }
    public bool IsRunning => _listener.IsListening;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listener.IsListening) return;
        _listener.Start();
        _loop = Task.Run(() => AcceptLoopAsync(_lifetime.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _listener.Stop();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (HttpListenerException) { }
        }
        var handlers = _handlers.Values.ToArray();
        try { await Task.WhenAll(handlers).ConfigureAwait(false); }
        catch { /* Continue shutdown after handlers have completed, even if a client disconnected mid-response. */ }
        List<Exception> pageCloseErrors = [];
        foreach (var page in _pages.Values)
        {
            try { await page.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { pageCloseErrors.Add(error); }
        }
        foreach (var lifetime in _logLifetimes.Values)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
        _logLifetimes.Clear();
        _pages.Clear();
        _logs.Clear();
        _listener.Close();
        _lifetime.Dispose();
        if (pageCloseErrors.Count > 0)
            throw new AggregateException("One or more Arcana pages failed to close.", pageCloseErrors);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested) { break; }
            var id = Interlocked.Increment(ref _nextHandlerId);
            var handler = Task.Run(() => HandleAsync(context, cancellationToken), CancellationToken.None);
            _handlers[id] = handler;
            _ = handler.ContinueWith(
                completed =>
                {
                    _handlers.TryRemove(id, out _);
                    _ = completed.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (!Authorize(context.Request)) { await ErrorAsync(context.Response, 401, "unauthorized", "A valid bearer token is required."); return; }
            if (!AllowedOrigin(context.Request)) { await ErrorAsync(context.Response, 403, "origin_forbidden", "The request origin is not loopback."); return; }
            var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
            if (context.Request.IsWebSocketRequest && path == "/v1/events") { await EventsAsync(context, cancellationToken); return; }
            if (context.Request.HttpMethod == "GET" && path == "/v1/health")
            {
                await JsonAsync(context.Response, 200, new { apiVersion = Version, engine = await _browser.GetVersionAsync(cancellationToken) });
                return;
            }
            if (context.Request.HttpMethod == "GET" && path == "/v1/tabs") { await JsonAsync(context.Response, 200, await _browser.GetTabsAsync(cancellationToken)); return; }
            if (path == "/v1/pages" && context.Request.HttpMethod == "POST") { await CreatePageAsync(context, cancellationToken); return; }
            if (!path.StartsWith("/v1/pages/", StringComparison.Ordinal)) { await ErrorAsync(context.Response, 404, "not_found", "The API route was not found."); return; }
            var pieces = path[10..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length == 0 || !_pages.TryGetValue(pieces[0], out var page)) { await ErrorAsync(context.Response, 404, "page_not_found", "The page does not exist."); return; }
            var operation = pieces.Length == 1 ? "" : pieces[1];
            await DispatchPageAsync(context, pieces[0], page, operation, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException error) { await ErrorAsync(context.Response, 400, "invalid_request", error.Message); }
        catch (TimeoutException error) { await ErrorAsync(context.Response, 408, "timeout", error.Message); }
        catch (KeyNotFoundException error) { await ErrorAsync(context.Response, 404, "not_found", error.Message); }
        catch (FolioNavigationException error) { await ErrorAsync(context.Response, 409, error.Code, error.Message); }
        catch (NotSupportedException error) { await ErrorAsync(context.Response, 501, "unsupported_operation", error.Message); }
        catch (Exception error) when (error is InvalidOperationException or CdpException)
        { await ErrorAsync(context.Response, 409, "operation_failed", error.Message); }
        catch (Exception error) { await ErrorAsync(context.Response, 500, "engine_error", error.Message); }
    }

    private async Task CreatePageAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var body = await ReadBoundedJsonAsync<CreateRequest>(context.Request, 2 * 1024 * 1024, cancellationToken);
        if (body?.Html is { Length: > 1_048_576 }) throw new ArgumentException("inline HTML must not exceed 1 MiB.");
        if (body?.Html is not null && body.Url is not null && body.Url != "about:blank")
            throw new ArgumentException("inline HTML can only be loaded at about:blank.");
        var page = await _browser.NewPageAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        // Capture from before the document loads, so output a page logs while it loads is kept.
        var id = Guid.NewGuid().ToString("N");
        StartLogCapture(id, page);
        try
        {
            // Inline about:blank documents have no cookie origin. Existing profile
            // restoration remains in its prior order for navigated pages.
            if (body?.Html is null)
            {
                await RestoreCookiesAsync(page, cancellationToken).ConfigureAwait(false);
                if (body?.Url is not null) await page.NavigateAndWaitAsync(body.Url, cancellationToken).ConfigureAwait(false);
            }
            else await page.SetContentAsync(body.Html, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            StopLogCapture(id);
            try { await page.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        _pages[id] = page;
        await JsonAsync(context.Response, 201, new { pageId = id, url = page.CurrentUrl ?? body?.Url ?? "about:blank" });
    }

    private async Task RestoreCookiesAsync(IArcanaPageBackend page, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_profileDirectory)) return;
        var stateFile = Path.Combine(_profileDirectory, "credentials.json");
        if (!File.Exists(stateFile)) return;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(stateFile, cancellationToken).ConfigureAwait(false));
            if (document.RootElement.TryGetProperty("cookies", out var cookies) && cookies.ValueKind == JsonValueKind.Array)
                await page.SetCookiesAsync(cookies.EnumerateArray().Select(cookie => (object)cookie.Clone()).ToArray(), cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException) { }
    }

    private async Task DispatchPageAsync(HttpListenerContext context, string id, IArcanaPageBackend page, string operation, CancellationToken cancellationToken)
    {
        if (context.Request.HttpMethod == "DELETE" && operation.Length == 0) { _pages.TryRemove(id, out _); StopLogCapture(id); await page.CloseAsync(cancellationToken); await JsonAsync(context.Response, 204, null); return; }
        if (context.Request.HttpMethod == "GET" && operation == "snapshot") { await JsonAsync(context.Response, 200, await page.SnapshotAsync(cancellationToken)); return; }
        if (context.Request.HttpMethod == "GET" && operation == "cookies") { await JsonAsync(context.Response, 200, await page.GetCookiesAsync(cancellationToken)); return; }
        if (context.Request.HttpMethod == "GET" && operation == "storage") { await JsonAsync(context.Response, 200, await page.ExportStorageAsync(cancellationToken)); return; }
        if (context.Request.HttpMethod == "GET" && operation == "logs")
        {
            using var events = page.Subscribe(capacity: 1);
            await JsonAsync(context.Response, 200, _logs.TryGetValue(id, out var log) ? log.ToArray() : Array.Empty<object>()); return;
        }
        if (context.Request.HttpMethod == "PUT" && operation is "cookies" or "storage")
        {
            using var stateDocument = await ReadDocumentAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (stateDocument is null) throw new ArgumentException("request body is required.");
            if (operation == "cookies")
            {
                if (stateDocument.RootElement.ValueKind != JsonValueKind.Array) throw new ArgumentException("cookies must be an array.");
                await page.SetCookiesAsync(stateDocument.RootElement.EnumerateArray().Select(cookie => (object)cookie.Clone()).ToArray(), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var state = stateDocument.RootElement.Deserialize<PageStorageState>(JsonOptions) ?? throw new ArgumentException("storage state is invalid.");
                await page.RestoreStorageAsync(state, cancellationToken).ConfigureAwait(false);
            }
            await JsonAsync(context.Response, 200, new { ok = true }); return;
        }
        if (context.Request.HttpMethod == "GET" && operation == "screenshot")
        {
            var format = context.Request.QueryString["format"] is "jpeg" ? "jpeg" : "png";
            var quality = int.TryParse(context.Request.QueryString["quality"], out var q) ? q : (int?)null;
            await BytesAsync(context.Response, format == "jpeg" ? "image/jpeg" : "image/png", await page.CaptureScreenshotAsync(format, quality, cancellationToken)); return;
        }
        if (context.Request.HttpMethod != "POST") { await ErrorAsync(context.Response, 405, "method_not_allowed", "The method is not supported for this page route."); return; }
        using var requestJson = await ReadDocumentAsync(context.Request, cancellationToken).ConfigureAwait(false);
        var root = requestJson?.RootElement;
        var body = root is { } bodyRoot ? bodyRoot.Deserialize<ActionRequest>(JsonOptions) ?? new ActionRequest() : new ActionRequest();
        switch (operation)
        {
            case "storage":
                var state = root is { } storageRoot ? storageRoot.Deserialize<PageStorageState>(JsonOptions) : null;
                if (state is null) throw new ArgumentException("storage state is required.");
                await page.RestoreStorageAsync(state, cancellationToken); break;
            case "find":
                var query = body.Value ?? throw new ArgumentException("value is required.");
                await JsonAsync(context.Response, 200, await page.EvaluateAsync($"Array.from(document.querySelectorAll('a,button,input,textarea,select,[role]')).filter(el => (el.innerText || el.getAttribute('aria-label') || el.value || '').toLowerCase().includes({JsonSerializer.Serialize(query.ToLowerInvariant())})).map(el => ({{tag:el.tagName.toLowerCase(),text:(el.innerText||el.getAttribute('aria-label')||el.value||'').trim()}}))", cancellationToken)); return;
            case "cdp":
                var cdp = root is { } cdpRoot ? cdpRoot.Deserialize<CdpRequest>(JsonOptions) : null;
                if (cdp is null) throw new ArgumentException("CDP request is required.");
                await JsonAsync(context.Response, 200, await page.SendCdpAsync(cdp.Method ?? throw new ArgumentException("method is required."), cdp.Parameters, cancellationToken)); return;
            case "evaluate":
                var evaluated = await page.EvaluateAsync(body.Expression ?? throw new ArgumentException("expression is required."), cancellationToken);
                await JsonAsync(context.Response, 200, evaluated); return;
            case "wait":
                var condition = body.Condition ?? throw new ArgumentException("condition is required.");
                var waitValue = body.Value ?? throw new ArgumentException("value is required.");
                var timeoutMs = body.TimeoutMs is > 0 and <= 120000 ? body.TimeoutMs : 10000;
                if (condition == "networkidle")
                {
                    await page.WaitForNetworkIdleAsync(timeoutMs.Value, cancellationToken);
                    await JsonAsync(context.Response, 200, new { ok = true }); return;
                }
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs.Value);
                var expression = condition switch
                {
                    "selector" => $"document.querySelector({JsonSerializer.Serialize(waitValue)}) !== null",
                    "text" => $"(document.body?.innerText || '').includes({JsonSerializer.Serialize(waitValue)})",
                    "expression" => $"Boolean({waitValue})",
                    _ => throw new ArgumentException("condition must be selector, text, or expression.")
                };
                while (DateTime.UtcNow < deadline)
                {
                    if ((await page.EvaluateAsync(expression, cancellationToken)).ValueKind == JsonValueKind.True) { await JsonAsync(context.Response, 200, new { ok = true }); return; }
                    await Task.Delay(50, cancellationToken);
                }
                throw new TimeoutException($"Wait condition timed out after {timeoutMs} ms.");
            case "viewport": await page.SetViewportAsync(body.Width, body.Height, cancellationToken); break;
            case "click-at": await page.ClickAtAsync(body.X, body.Y, body.Button ?? "left", body.ClickCount ?? 1, cancellationToken); break;
            case "hover": await page.HoverAsync(body.Ref ?? throw new ArgumentException("ref is required."), cancellationToken); break;
            case "route": await page.SetInterceptionAsync(body.Rules ?? default, cancellationToken); break;
            case "key": await page.PressKeyAsync(body.Key ?? throw new ArgumentException("key is required."), cancellationToken); break;
            case "type": await page.TypeTextAsync(body.Value ?? "", cancellationToken); break;
            case "mouse-wheel": await page.ScrollAsync(body.DeltaX, body.DeltaY, cancellationToken); break;
            case "upload":
                var uploadPath = body.Path ?? (body.Paths is { Length: > 0 } ? body.Paths[0] : null) ?? throw new ArgumentException("path is required.");
                await page.UploadFileAsync(body.Ref ?? throw new ArgumentException("ref is required."), uploadPath, cancellationToken);
                break;
            case "navigate": await page.NavigateAndWaitAsync(body.Url ?? throw new ArgumentException("url is required."), cancellationToken); break;
            case "back": await page.GoBackAsync(cancellationToken); break;
            case "forward": await page.GoForwardAsync(cancellationToken); break;
            case "reload": await page.ReloadAsync(cancellationToken); break;
            case "click": await page.ClickAsync(body.Ref ?? throw new ArgumentException("ref is required."), cancellationToken); break;
            case "fill": await page.FillAsync(body.Ref ?? throw new ArgumentException("ref is required."), body.Value ?? throw new ArgumentException("value is required."), cancellationToken); break;
            case "select": await page.SelectOptionAsync(body.Ref ?? throw new ArgumentException("ref is required."), body.Value ?? throw new ArgumentException("value is required."), cancellationToken); break;
            case "press": await page.PressKeyAsync(body.Key ?? throw new ArgumentException("key is required."), cancellationToken); break;
            case "scroll": await page.ScrollAsync(body.DeltaX, body.DeltaY, cancellationToken); break;
            default: await ErrorAsync(context.Response, 404, "not_found", "The page operation was not found."); return;
        }
        await JsonAsync(context.Response, 200, new { ok = true });
    }

    private void StartLogCapture(string id, IArcanaPageBackend page)
    {
        IArcanaEventSubscription subscription;
        try { subscription = page.Subscribe(capacity: 256); }
        catch (NotSupportedException) { return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _logs[id] = new ConcurrentQueue<object>();
        _logLifetimes[id] = lifetime;
        _ = Task.Run(async () =>
        {
            using var events = subscription;
            try
            {
                await foreach (var evt in events.ReadAllAsync(lifetime.Token))
                {
                    if (!evt.Method.StartsWith("Runtime.console", StringComparison.Ordinal) && !evt.Method.StartsWith("Runtime.exception", StringComparison.Ordinal) && !evt.Method.StartsWith("Network.", StringComparison.Ordinal)) continue;
                    var queue = _logs.GetOrAdd(id, _ => new ConcurrentQueue<object>());
                    queue.Enqueue(new { name = evt.Method, data = evt.Parameters });
                    while (queue.Count > 256 && queue.TryDequeue(out _)) { }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally { events.Dispose(); }
        }, lifetime.Token);
    }

    private void StopLogCapture(string id)
    {
        if (_logLifetimes.TryRemove(id, out var lifetime)) lifetime.Dispose();
        _logs.TryRemove(id, out _);
    }

    private async Task EventsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var id = context.Request.QueryString["pageId"];
        if (id is null || !_pages.TryGetValue(id, out var page)) { await ErrorAsync(context.Response, 404, "page_not_found", "A pageId query parameter is required."); return; }
        var eventName = context.Request.QueryString["event"];
        if (eventName is not null && eventName.Length == 0)
        {
            await ErrorAsync(context.Response, 400, "invalid_event", "The event filter cannot be empty.");
            return;
        }
        using var events = page.Subscribe(eventName, capacity: eventName == "Page.screencastFrame" ? 2 : 256);
        var socket = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
        using var socketLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? sendEvents = null;
        Task? observeDisconnect = null;
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        var closeDescription = "closed";
        try
        {
            sendEvents = SendEventsAsync(socket, events, id, socketLifetime.Token);
            observeDisconnect = ObserveSocketDisconnectAsync(socket, socketLifetime.Token);
            var completed = await Task.WhenAny(sendEvents, observeDisconnect).ConfigureAwait(false);
            if (completed == sendEvents) await sendEvents.ConfigureAwait(false);
            else await observeDisconnect.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (IOException)
        {
            closeStatus = WebSocketCloseStatus.InternalServerError;
            closeDescription = "event stream overflow";
        }
        finally
        {
            socketLifetime.Cancel();
            await ObserveWebSocketTaskAsync(sendEvents).ConfigureAwait(false);
            await ObserveWebSocketTaskAsync(observeDisconnect).ConfigureAwait(false);
            using (socket)
            using (var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    await socket.CloseOutputAsync(closeStatus, closeDescription, closeTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private async Task SendEventsAsync(WebSocket socket, IArcanaEventSubscription events, string pageId, CancellationToken cancellationToken)
    {
        await foreach (var evt in events.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new { type = "event", pageId, name = evt.Method, data = evt.Parameters }, JsonOptions);
            await socket.SendAsync(data, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ObserveSocketDisconnectAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            while (!result.EndOfMessage)
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
            }
        }
    }

    private static async Task ObserveWebSocketTaskAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
    }

    private bool Authorize(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"];
        if (header is null || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var supplied = Encoding.UTF8.GetBytes(header[7..]);
        var expected = Encoding.UTF8.GetBytes(_token);
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static bool AllowedOrigin(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin)) return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Host is "127.0.0.1" or "localhost" or "[::1]";
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength64 == 0) return default;
        return await JsonSerializer.DeserializeAsync<T>(request.InputStream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken);
    }

    private static async Task<T?> ReadBoundedJsonAsync<T>(HttpListenerRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength64 > maxBytes) throw new ArgumentException("request body is too large.");
        using var buffer = new MemoryStream(Math.Min(maxBytes, request.ContentLength64 > 0 ? (int)request.ContentLength64 : 4096));
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await request.InputStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes) throw new ArgumentException("request body is too large.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        if (buffer.Length == 0) return default;
        return JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    private static async Task<JsonDocument?> ReadDocumentAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength64 == 0) return null;
        return await JsonDocument.ParseAsync(request.InputStream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task JsonAsync(HttpListenerResponse response, int status, object? value)
    {
        response.StatusCode = status;
        if (status == 204) { response.Close(); return; }
        response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static async Task BytesAsync(HttpListenerResponse response, string contentType, byte[] bytes)
    {
        response.StatusCode = 200; response.ContentType = contentType; response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes); response.Close();
    }

    private static async Task ErrorAsync(HttpListenerResponse response, int status, string code, string message) => await JsonAsync(response, status, new { error = new { code, message } });

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed record CreateRequest(string? Url, string? Html = null);
    private sealed record ActionRequest(string? Url = null, string? Ref = null, string? Value = null, string? Condition = null, string? Key = null, string? Expression = null, string? Path = null,
        int Width = 1280, int Height = 720, double X = 0, double Y = 0, double DeltaX = 0, double DeltaY = 0, int? TimeoutMs = null,
        string? Button = null, int? ClickCount = null, string[]? Paths = null, JsonElement? Rules = null);
    private sealed record CdpRequest(string? Method, JsonElement Parameters);
}
