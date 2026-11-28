using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SkyrimMCP.Secrets;

/// <summary>
/// INFRA-026: a page on the player's own PC where they type an API key, so it never passes through an AI chat. It listens only on
/// 127.0.0.1, on a port Windows picks, at a path holding a one-time token (http://127.0.0.1:&lt;port&gt;/&lt;token&gt;). Requests with another
/// Host header (a web page trying DNS rebinding), another path, or a form posted from another page are refused. It closes after a key
/// is saved, when the player presses Close, or after ten minutes. The key goes straight to the Windows Credential Manager; it is never
/// written to a file, logged, or sent back in any page or tool reply.
/// </summary>
public sealed class KeyPage
{
    private static readonly object Gate = new();
    private static KeyPage? _current;
    private static readonly Dictionary<string, (string State, string? Note, DateTime When)> Results = new(StringComparer.OrdinalIgnoreCase);

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);
    private const int MaxHeaderBytes = 16 * 1024, MaxBodyBytes = 8 * 1024, MaxRefused = 30, MaxConnections = 8;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop;
    private readonly byte[] _token;
    private readonly string _tokenText;
    private readonly Func<string, string, Task> _store;
    private readonly Func<string, bool> _isStored;
    private readonly IReadOnlyList<ApiKeyServices.Service> _services;
    private readonly SemaphoreSlim _connections = new(MaxConnections);
    private int _refused;
    private bool _finished;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/{_tokenText}";
    public string Service { get; }
    public DateTime Expires { get; }
    public Task Finished { get; }

    /// <summary>What happened on the last page opened for a service: open, saved, closed by the player, timed out, or replaced.</summary>
    public static (string State, string? Note, DateTime When)? LastResult(string service)
    {
        lock (Gate) return Results.TryGetValue(service, out var r) ? r : null;
    }

    /// <summary>Whether a page is open now, and for which service.</summary>
    public static KeyPage? Current { get { lock (Gate) return _current; } }

    private KeyPage(string service, IReadOnlyList<ApiKeyServices.Service> services, Func<string, string, Task> store, Func<string, bool> isStored, TimeSpan lifetime)
    {
        Service = service;
        _services = services;
        _store = store;
        _isStored = isStored;
        _token = RandomNumberGenerator.GetBytes(32);
        _tokenText = Convert.ToBase64String(_token).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _listener = new TcpListener(IPAddress.Loopback, 0);   // 127.0.0.1 only; port 0: Windows picks a free one
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Expires = DateTime.Now + lifetime;
        _stop = new CancellationTokenSource(lifetime);
        Finished = Task.Run(AcceptLoop);
    }

    /// <summary>
    /// Opens a page for the service (closing any page already open). store saves a key (Credential Manager by default);
    /// isStored says whether a service has one. The caller opens Url in the browser.
    /// </summary>
    public static KeyPage Open(string service, IReadOnlyList<ApiKeyServices.Service>? services = null, Func<string, string, Task>? store = null,
        Func<string, bool>? isStored = null, TimeSpan? lifetime = null)
    {
        lock (Gate)
        {
            if (_current != null)
            {
                Finish(_current, "replaced", "Another key page was opened.");
                _current.Close();
            }
            var page = new KeyPage(service, services ?? ApiKeyServices.All,
                store ?? ((s, key) => { CredentialStore.Write(s, key); return Task.CompletedTask; }),
                isStored ?? (s => CredentialStore.Status(s).Stored), lifetime ?? DefaultLifetime);
            _current = page;
            Results[service] = ("open", null, DateTime.Now);
            return page;
        }
    }

    public void Close()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    // The first outcome of a page is its result; a page replaced by a newer one no longer writes over the newer one's.
    private static void Finish(KeyPage page, string state, string? note)
    {
        lock (Gate)
        {
            if (page._finished || _current != page) return;
            page._finished = true;
            Results[page.Service] = (state, note, DateTime.Now);
        }
    }

    private async Task AcceptLoop()
    {
        var ct = _stop.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                if (!await _connections.WaitAsync(0, ct)) { client.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await Serve(client, ct); }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                    finally { client.Dispose(); _connections.Release(); }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _listener.Stop();
            Finish(this, "timed out", "The page closed after ten minutes without a key being saved.");
            lock (Gate) if (_current == this) _current = null;
        }
    }

    private sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

    private async Task Serve(TcpClient client, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stream = client.GetStream();
        var (request, empty) = await Read(stream, timeout.Token);
        if (empty) return;   // a connection the browser opened ahead and closed unused
        if (request == null) { await Respond(stream, 400, Page("Bad request", "<p>That request couldn't be read.</p>"), timeout.Token); Refused(); return; }

        // The address bar must say 127.0.0.1 and this port: anything else is a web page reaching here under another name.
        if (!request.Headers.TryGetValue("host", out var host) || host != $"127.0.0.1:{Port}")
        {
            await Respond(stream, 400, Page("Wrong address", "<p>Open the page with the address SkyLink gave.</p>"), timeout.Token);
            Refused();
            return;
        }
        var path = request.Path.Split('?')[0];
        if (!TokenMatches(path))
        {
            await Respond(stream, 404, Page("Not found", "<p>This page has closed or the address is wrong. Ask the AI to open the key page again.</p>"), timeout.Token);
            Refused();
            return;
        }
        if (request.Method == "GET")
        {
            await Respond(stream, 200, Form(null, null), timeout.Token);
            return;
        }
        if (request.Method != "POST") { await Respond(stream, 405, Page("Not allowed", ""), timeout.Token); Refused(); return; }

        // Only this page's own form: a browser names the page a form came from. Steam test 2026-11-28: Chrome sent "Origin: null"
        // for the page's own form (the page used to say Referrer-Policy: no-referrer, under which a form's origin is "null"), so
        // a real key was refused. Sec-Fetch-Site, which no page can set, decides when the browser sends it; "null" is accepted
        // only with it saying same-origin.
        var origin = $"http://127.0.0.1:{Port}";
        var hasSite = request.Headers.TryGetValue("sec-fetch-site", out var site);
        var hasOrigin = request.Headers.TryGetValue("origin", out var o);
        var sameSite = hasSite && site is ("same-origin" or "none");
        var originOk = !hasOrigin || o == origin || (o == "null" && sameSite);
        if (!originOk || (hasSite && !sameSite))
        {
            await Respond(stream, 403, Page("Refused", "<p>Keys are only taken from this page's own form.</p>"), timeout.Token);
            Refused();
            return;
        }
        var form = ParseForm(Encoding.UTF8.GetString(request.Body));
        Array.Clear(request.Body);
        if (form.GetValueOrDefault("action") == "close")
        {
            Finish(this, "closed", "The player closed the page without saving a key.");
            await Respond(stream, 200, Page("Closed", "<p>Nothing was saved. You can close this tab.</p>"), timeout.Token);
            Close();
            return;
        }
        var service = _services.FirstOrDefault(s => string.Equals(s.Id, form.GetValueOrDefault("service"), StringComparison.OrdinalIgnoreCase));
        if (service == null) { await Respond(stream, 200, Form(null, "Pick one of the services on this page."), timeout.Token); return; }
        var key = (form.GetValueOrDefault("key") ?? "").Trim();
        form.Clear();
        if (ApiKeyServices.Shape(key) is string bad) { await Respond(stream, 200, Form(service.Id, bad), timeout.Token); return; }

        string? note = null;
        if (service.Verify != null)
        {
            var (accept, said) = await service.Verify(key, timeout.Token);
            if (!accept) { await Respond(stream, 200, Form(service.Id, said ?? "The service didn't accept this key."), timeout.Token); return; }
            note = said;
        }
        try { await _store(service.Id, key); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException or ArgumentException)
        {
            await Respond(stream, 200, Form(service.Id, "Windows didn't store it: " + ex.Message), timeout.Token);
            return;
        }
        Finish(this, "saved", note);
        await Respond(stream, 200, Page("Saved", $"<p class=\"ok\">Your {Html(service.Name)} key is saved in Windows' Credential Manager " +
            $"(as {Html(CredentialStore.Target(service.Id))}).</p>{(note != null ? $"<p>{Html(note)}</p>" : "")}" +
            "<p>You can close this tab and tell the AI it's done. The AI never sees the key; it only learns that one is saved.</p>"), timeout.Token);
        Close();   // one key per page
    }

    private bool TokenMatches(string path)
    {
        if (!path.StartsWith('/')) return false;
        var given = Encoding.ASCII.GetBytes(path[1..]);
        var expected = Encoding.ASCII.GetBytes(_tokenText);
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private void Refused()
    {
        // Something is guessing: stop listening.
        if (Interlocked.Increment(ref _refused) >= MaxRefused)
        {
            Finish(this, "closed", "The page closed after too many wrong requests.");
            Close();
        }
    }

    /// <summary>The request, or null when it can't be read; Empty when the connection closed before sending anything.</summary>
    private static async Task<(Request? Request, bool Empty)> Read(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        var end = -1;
        while (end < 0)
        {
            if (length == buffer.Length) return (null, false);
            var n = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (n == 0) return (null, length == 0);
            length += n;
            end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
        }
        var head = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        var first = head[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.")) return (null, false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) return (null, false);
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        if (headers.ContainsKey("transfer-encoding")) return (null, false);   // the form never sends chunked bodies
        var bodyLength = 0;
        if (headers.TryGetValue("content-length", out var cl) && (!int.TryParse(cl, out bodyLength) || bodyLength is < 0 or > MaxBodyBytes)) return (null, false);
        var body = new byte[bodyLength];
        var have = Math.Min(bodyLength, length - end - 4);
        Array.Copy(buffer, end + 4, body, 0, have);
        Array.Clear(buffer);
        while (have < bodyLength)
        {
            var n = await stream.ReadAsync(body.AsMemory(have), ct);
            if (n == 0) return (null, false);
            have += n;
        }
        return (new Request(first[0], first[1], headers, body), false);
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = WebUtility.UrlDecode(eq < 0 ? pair : pair[..eq]);
            form[name] = eq < 0 ? "" : WebUtility.UrlDecode(pair[(eq + 1)..]);
        }
        return form;
    }

    private static async Task Respond(NetworkStream stream, int status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\nPragma: no-cache\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: same-origin\r\n" +
                   "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'\r\n" +
                   "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static string Html(string? s) => WebUtility.HtmlEncode(s ?? "");

    private string Form(string? errorFor, string? error)
    {
        var sb = new StringBuilder();
        sb.Append("<p>Type or paste a key below. It goes to Windows' Credential Manager on this PC: not into SkyLink's files, not to the AI. " +
                  "This page works only on this PC and closes after one key is saved or in ten minutes.</p>");
        foreach (var s in _services.OrderBy(s => s.Id == Service ? 0 : 1))
        {
            bool stored;
            try { stored = _isStored(s.Id); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException) { stored = false; }
            sb.Append("<form method=\"post\" autocomplete=\"off\"><fieldset>")
              .Append($"<legend>{Html(s.Name)}</legend>")
              .Append($"<p class=\"muted\">{Html(s.UsedFor)} {(stored ? "A key is saved now; saving replaces it." : "No key saved yet.")}</p>")
              .Append($"<input type=\"hidden\" name=\"service\" value=\"{Html(s.Id)}\">")
              .Append($"<label for=\"key-{Html(s.Id)}\">{Html(s.Name)} API key</label>")
              .Append($"<input id=\"key-{Html(s.Id)}\" name=\"key\" type=\"password\" autocomplete=\"off\" spellcheck=\"false\" autocapitalize=\"off\" required minlength=\"16\" maxlength=\"256\"{(s.Id == Service ? " autofocus" : "")}>")
              .Append($"<p class=\"muted\">{Html(s.Hint)} <a href=\"{Html(s.KeyPage)}\" target=\"_blank\" rel=\"noopener noreferrer\">Get a key</a></p>");
            if (errorFor == s.Id && error != null) sb.Append($"<p class=\"error\" role=\"alert\">{Html(error)}</p>");
            sb.Append("<button type=\"submit\" name=\"action\" value=\"save\">Save key</button></fieldset></form>");
        }
        if (errorFor == null && error != null) sb.Append($"<p class=\"error\" role=\"alert\">{Html(error)}</p>");
        sb.Append("<form method=\"post\"><button type=\"submit\" name=\"action\" value=\"close\" class=\"secondary\">Close without saving</button></form>");
        return Page("SkyLink AI keys", sb.ToString());
    }

    private static string Page(string title, string body) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
        $"<meta name=\"referrer\" content=\"no-referrer\"><title>{Html(title)}</title><style>" +
        ":root{--bg:#f6f5f2;--fg:#1d1d1b;--muted:#5d5b55;--card:#fff;--line:#d6d3cc;--accent:#2d5d8a;--err:#a32020;--ok:#24683a}" +
        "@media (prefers-color-scheme:dark){:root{--bg:#181816;--fg:#ecebe6;--muted:#a9a69e;--card:#22221f;--line:#3a3934;--accent:#86b4e0;--err:#f08a8a;--ok:#86d39b}}" +
        "body{margin:0;background:var(--bg);color:var(--fg);font:16px/1.5 system-ui,sans-serif}main{max-width:36rem;margin:0 auto;padding:2rem 1rem}" +
        "h1{font-size:1.4rem;margin:0 0 1rem}fieldset{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:1rem;margin:0 0 1rem}" +
        "legend{font-weight:600;padding:0 .3rem}label{display:block;font-weight:600;margin:.5rem 0 .25rem}" +
        "input[type=password]{box-sizing:border-box;width:100%;padding:.55rem;border:1px solid var(--line);border-radius:6px;background:var(--bg);color:var(--fg);font:inherit}" +
        "button{font:inherit;padding:.5rem 1rem;border-radius:6px;border:1px solid var(--accent);background:var(--accent);color:var(--card);cursor:pointer}" +
        "button.secondary{background:transparent;color:var(--fg);border-color:var(--line)}.muted{color:var(--muted);font-size:.92rem}" +
        ".error{color:var(--err);font-weight:600}.ok{color:var(--ok);font-weight:600}a{color:var(--accent)}" +
        $"</style></head><body><main><h1>{Html(title)}</h1>{body}</main></body></html>";
}
