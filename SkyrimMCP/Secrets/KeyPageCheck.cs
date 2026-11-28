using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SkyrimMCP.Secrets;

/// <summary>
/// The key page's checks behind `dotnet SkyrimMCP.dll --check-voice` (INFRA-026), run from WSL with a stand-in store instead of the
/// Credential Manager: wrong host, wrong token, a form from another page and a bad key are refused; a good key is stored once and the
/// page closes; no reply ever contains the key. Returns the failures (empty when all pass).
/// </summary>
internal static class KeyPageCheck
{
    public static async Task<List<string>> Run()
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        const string good = "sk_0123456789abcdef0123456789abcdef0123456789abcdef";
        const string refused = "sk_refusedrefusedrefusedrefused";
        var stored = new Dictionary<string, string>();
        var service = new ApiKeyServices.Service("testservice", "Test", "https://example.invalid/keys", "Testing.", "Paste it.",
            (key, _) => Task.FromResult(key == refused ? (false, (string?)"Refused by the test service.") : (true, (string?)null)));
        var page = KeyPage.Open("testservice", [service], (s, k) => { stored[s] = k; return Task.CompletedTask; }, s => stored.ContainsKey(s), TimeSpan.FromMinutes(1));
        var uri = new Uri(page.Url);
        var token = uri.AbsolutePath;
        var replies = new List<string>();

        async Task<(int Status, string Body)> Send(string method, string path, string? host = null, string? body = null, string? origin = null, string? fetchSite = null)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, page.Port);
            var stream = client.GetStream();
            var req = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: {host ?? $"127.0.0.1:{page.Port}"}\r\nConnection: close\r\n");
            if (origin != null) req.Append($"Origin: {origin}\r\n");
            if (fetchSite != null) req.Append($"Sec-Fetch-Site: {fetchSite}\r\n");
            var bytes = body == null ? [] : Encoding.UTF8.GetBytes(body);
            if (body != null) req.Append($"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {bytes.Length}\r\n");
            req.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(req.ToString()));
            await stream.WriteAsync(bytes);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = await reader.ReadToEndAsync();
            replies.Add(text);
            var status = text.Length > 12 && int.TryParse(text.AsSpan(9, 3), out var s) ? s : 0;
            return (status, text);
        }

        Expect((await Send("GET", token, host: $"evil.example:{page.Port}")).Status == 400, "a request for another host name wasn't refused");
        Expect((await Send("GET", token, host: $"localhost:{page.Port}")).Status == 400, "a request for localhost wasn't refused (only 127.0.0.1 is allowed)");
        Expect((await Send("GET", "/wrongtoken")).Status == 404, "a wrong token wasn't refused");
        Expect((await Send("GET", token[..^1] + (token[^1] == 'A' ? 'B' : 'A'))).Status == 404, "a token one character off wasn't refused");
        var form = await Send("GET", token);
        Expect(form.Status == 200 && form.Body.Contains("type=\"password\"") && form.Body.Contains("Content-Security-Policy"), "the form page didn't come back");
        Expect((await Send("POST", token, body: $"service=testservice&key={good}", origin: "http://evil.example")).Status == 403, "a form from another page wasn't refused");
        Expect(stored.Count == 0, "a key was stored from another page's form");
        Expect((await Send("POST", token, body: $"service=testservice&key={good}", origin: "null", fetchSite: "cross-site")).Status == 403, "a cross-site form with Origin null wasn't refused");
        Expect((await Send("POST", token, body: $"service=testservice&key={good}", origin: "null")).Status == 403, "Origin null without Sec-Fetch-Site wasn't refused");
        Expect(stored.Count == 0, "a key was stored from a form with Origin null that isn't the page's own");
        var shortKey = await Send("POST", token, body: "service=testservice&key=abc");
        Expect(shortKey.Status == 200 && shortKey.Body.Contains("whole key") && stored.Count == 0, "a too-short key wasn't refused");
        var bad = await Send("POST", token, body: $"service=testservice&key={refused}");
        Expect(bad.Body.Contains("Refused by the test service") && stored.Count == 0, "a key the service refused was stored");
        // Chrome on the page's own form: Origin null with Sec-Fetch-Site same-origin (Steam test, 2026-11-28).
        var saved = await Send("POST", token, body: $"service=testservice&key=%20{good}%0A", origin: "null", fetchSite: "same-origin");
        Expect(saved.Status == 200 && saved.Body.Contains("saved"), "a good key wasn't saved");
        Expect(stored.GetValueOrDefault("testservice") == good, "the stored key wasn't the one typed (trimmed)");
        Expect(KeyPage.LastResult("testservice")?.State == "saved", "the page's result isn't 'saved'");
        await Task.WhenAny(page.Finished, Task.Delay(3000));
        Expect(page.Finished.IsCompleted, "the page didn't close after the key was saved");
        try
        {
            using var late = new TcpClient();
            await late.ConnectAsync(IPAddress.Loopback, page.Port);
            failures.Add("the page still accepted connections after saving");
        }
        catch (SocketException) { }
        Expect(replies.All(r => !r.Contains(good) && !r.Contains(refused)), "a reply contained a key");
        Expect(replies.All(r => r.Contains("Cache-Control: no-store")), "a reply could be cached");
        return failures;
    }
}
