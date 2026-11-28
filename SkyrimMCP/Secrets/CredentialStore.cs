using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SkyrimMCP.Secrets;

/// <summary>
/// INFRA-026: the player's API keys in the Windows Credential Manager (generic credentials, "SkyLinkAI/&lt;service&gt;", kept for
/// this Windows user on this PC and encrypted by Windows). Never in settings.json, a mod folder, a log or a tool reply: tools only
/// learn whether a key is there. The player can also see or delete it in Control Panel > Credential Manager > Windows Credentials.
/// </summary>
public static class CredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;   // this user on this PC; not roamed to other PCs with the profile
    private const int ErrorNotFound = 1168;
    private const int MaxBlobBytes = 5 * 512;         // CRED_MAX_CREDENTIAL_BLOB_SIZE

    /// <summary>The Credential Manager name of a service's key.</summary>
    public static string Target(string service) => "SkyLinkAI/" + service;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;   // FILETIME
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Windows Credential Manager is only on Windows.");
    }

    /// <summary>Stores (or replaces) a service's key. Throws with Windows' reason when it can't.</summary>
    public static void Write(string service, string key)
    {
        RequireWindows();
        var blob = Encoding.UTF8.GetBytes(key);
        if (blob.Length > MaxBlobBytes) throw new ArgumentException("The key is longer than Windows can store.");
        var target = Marshal.StringToHGlobalUni(Target(service));
        var user = Marshal.StringToHGlobalUni("SkyLinkAI");
        var comment = Marshal.StringToHGlobalUni("API key saved by SkyLink AI's key page");
        var native = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        try
        {
            Marshal.Copy(blob, 0, native, blob.Length);
            var cred = new Credential
            {
                Type = CredTypeGeneric, TargetName = target, Comment = comment, UserName = user, Persist = CredPersistLocalMachine,
                CredentialBlobSize = (uint)blob.Length, CredentialBlob = native,
            };
            if (!CredWrite(ref cred, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            // Clear the copies of the key this method made.
            Marshal.Copy(new byte[Math.Max(1, blob.Length)], 0, native, Math.Max(1, blob.Length));
            Array.Clear(blob);
            Marshal.FreeHGlobal(native);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
            Marshal.FreeHGlobal(comment);
        }
    }

    /// <summary>
    /// A service's key, or null when none is stored. Only for the code that sends it to that service: never put it in a reply,
    /// an exception message or a log.
    /// </summary>
    internal static string? Read(string service)
    {
        RequireWindows();
        if (!CredRead(Target(service), CredTypeGeneric, 0, out var ptr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(ptr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            var key = Encoding.UTF8.GetString(bytes);
            Array.Clear(bytes);
            return key;
        }
        finally { CredFree(ptr); }
    }

    /// <summary>Whether a key is stored, and when it was last saved (local time). Never reads the key out.</summary>
    public static (bool Stored, DateTime? Saved) Status(string service)
    {
        RequireWindows();
        if (!CredRead(Target(service), CredTypeGeneric, 0, out var ptr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return (false, null);
            throw new Win32Exception(error);
        }
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(ptr);
            DateTime? saved = cred.LastWritten > 0 ? DateTime.FromFileTime(cred.LastWritten) : null;
            return (cred.CredentialBlobSize > 0, saved);
        }
        finally { CredFree(ptr); }
    }

    /// <summary>Removes a service's key. False when there was none.</summary>
    public static bool Delete(string service)
    {
        RequireWindows();
        if (CredDelete(Target(service), CredTypeGeneric, 0)) return true;
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound) return false;
        throw new Win32Exception(error);
    }
}
