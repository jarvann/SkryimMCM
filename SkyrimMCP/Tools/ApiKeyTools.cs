using System.ComponentModel;
using System.Diagnostics;
using ModelContextProtocol.Server;
using SkyrimMCP.Secrets;

namespace SkyrimMCP.Tools;

/// <summary>
/// INFRA-026: the player's own API keys (ElevenLabs for voice lines; the in-game AI's providers later). The player types a key into a
/// page on their PC (<see cref="KeyPage"/>); it goes to the Windows Credential Manager. These tools never see, return or ask for a key.
/// </summary>
[McpServerToolType]
public class ApiKeyTools
{
    private static string Services => string.Join(", ", ApiKeyServices.All.Select(s => $"{s.Id} ({s.Name})"));

    [McpServerTool]
    [Description("Open SkyLink's key page in the player's browser (INFRA-026), where the player types an API key for a service SkyLink uses " +
        "with their own account: elevenlabs (voice lines). The page runs only on this PC (127.0.0.1, a one-time address) and closes after a " +
        "key is saved, when the player closes it, or after 10 minutes. The key goes to the Windows Credential Manager. NEVER ask the player to " +
        "type or paste a key in the chat, and never repeat one if they do: send them to this page. Then ask them to say when it's saved and " +
        "check with ApiKeyStatus.")]
    public object OpenApiKeyPage(string service = "elevenlabs")
    {
        if (ApiKeyServices.Find(service) is not { } s) return new { error = $"Unknown service '{service}'. Known: {Services}." };
        if (!OperatingSystem.IsWindows()) return new { error = "The key page stores keys in the Windows Credential Manager, so it needs Windows." };
        KeyPage page;
        try { page = KeyPage.Open(s.Id); }
        catch (System.Net.Sockets.SocketException ex) { return new { error = "The key page couldn't start: " + ex.Message }; }
        string? notOpened = null;
        try { Process.Start(new ProcessStartInfo(page.Url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { notOpened = ex.Message; }
        return new
        {
            opened = notOpened == null,
            service = s.Name,
            closesAt = page.Expires.ToString("HH:mm"),
            // The address only lets someone save a key from this PC within ten minutes, never read one; it is given only when the
            // browser didn't open, for the player to open by hand.
            address = notOpened == null ? null : page.Url,
            problem = notOpened == null ? null : $"The browser didn't open ({notOpened}). The player can open the address by hand on this PC.",
            tellThePlayer = $"A page opened in your browser for your {s.Name} key. {s.Hint} Paste it there, not here, and press Save. " +
                "SkyLink keeps it in Windows' Credential Manager; I never see it.",
            next = "When the player says it's saved, call ApiKeyStatus.",
        };
    }

    [McpServerTool]
    [Description("Whether an API key is saved for a service (INFRA-026), and when; also what happened on the last key page (saved, closed, " +
        "timed out). Never returns the key. service: elevenlabs, or leave out for all.")]
    public object ApiKeyStatus(string? service = null)
    {
        if (!OperatingSystem.IsWindows()) return new { error = "Keys are kept in the Windows Credential Manager, so this needs Windows." };
        var list = service == null ? ApiKeyServices.All : ApiKeyServices.Find(service) is { } one ? [one] : null;
        if (list == null) return new { error = $"Unknown service '{service}'. Known: {Services}." };
        var open = KeyPage.Current;
        return new
        {
            services = list.Select(s =>
            {
                (bool Stored, DateTime? Saved) status;
                string? problem = null;
                try { status = CredentialStore.Status(s.Id); }
                catch (Win32Exception ex) { status = (false, null); problem = "Windows' Credential Manager couldn't be read: " + ex.Message; }
                var last = KeyPage.LastResult(s.Id);
                return new
                {
                    service = s.Id, name = s.Name, keyStored = status.Stored, saved = status.Saved?.ToString("yyyy-MM-dd HH:mm"),
                    storedAs = status.Stored ? "Windows Credential Manager, " + CredentialStore.Target(s.Id) : null,
                    usedFor = s.UsedFor,
                    keyPage = open?.Service == s.Id ? $"open until {open.Expires:HH:mm}" : last is { } r ? $"{r.State} at {r.When:HH:mm}" : null,
                    keyPageNote = last?.Note,
                    problem,
                };
            }).ToList(),
        };
    }

    [McpServerTool]
    [Description("Remove a service's saved API key from the Windows Credential Manager (INFRA-026), when the player asks. SkyLink's tools " +
        "for that service stop working until a key is saved again (OpenApiKeyPage). Doesn't touch the key on the service's own site: to " +
        "revoke it there, the player deletes it on the service's API keys page.")]
    public object RemoveApiKey(string service)
    {
        if (ApiKeyServices.Find(service) is not { } s) return new { error = $"Unknown service '{service}'. Known: {Services}." };
        if (!OperatingSystem.IsWindows()) return new { error = "Keys are kept in the Windows Credential Manager, so this needs Windows." };
        try
        {
            var removed = CredentialStore.Delete(s.Id);
            return new
            {
                service = s.Name, removed,
                note = removed ? $"Removed from this PC. To revoke the key itself, delete it on {s.KeyPage}." : "No key was saved for it.",
            };
        }
        catch (Win32Exception ex) { return new { error = "Windows didn't remove it: " + ex.Message }; }
    }
}
