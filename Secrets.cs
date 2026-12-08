using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RowPeek;

/// A place outside RowPeek's files where the operating system keeps passwords encrypted for the current user.
internal interface ISecretStore
{
    /// Shown to the user, e.g. "Windows Credential Manager".
    string Name { get; }
    string? Read(string key);
    void Write(string key, string secret);
    void Delete(string key);
}

/// Saved connection passwords: the database password and the SSH password or key passphrase of each profile that asks
/// for it (<see cref="Profile.SavePassword"/>). Nothing secret is ever written to connections.json.
internal static class Secrets
{
    /// Null when this system has no usable store; passwords are then kept for the session only.
    public static ISecretStore? Store { get; set; } = CreateDefault();

    private static string Key(Guid id, string kind) => $"RowPeek/{id}/{kind}";

    /// Fills the profile's empty passwords from the store. False when the store could not be read (it may be locked).
    public static bool Load(Profile p)
    {
        if (Store == null || !p.SavePassword || p.Engine == Engine.SQLite) return true;
        try
        {
            if (p.Password.Length == 0) p.Password = Store.Read(Key(p.Id, "db")) ?? "";
            if (p.Ssh != null && p.SshPassword.Length == 0) p.SshPassword = Store.Read(Key(p.Id, "ssh")) ?? "";
            return true;
        }
        catch (Exception) { return false; }
    }

    /// Stores the profile's passwords if it saves them, otherwise removes any stored ones. Throws when the store fails.
    public static void Save(Profile p)
    {
        if (Store == null) return;
        if (!p.SavePassword || p.Engine == Engine.SQLite) { Forget(p.Id); return; }
        Put(Key(p.Id, "db"), p.Password);
        Put(Key(p.Id, "ssh"), p.Ssh != null ? p.SshPassword : "");
    }

    public static void Forget(Guid id)
    {
        if (Store == null) return;
        Store.Delete(Key(id, "db"));
        Store.Delete(Key(id, "ssh"));
    }

    private static void Put(string key, string secret)
    {
        if (secret.Length > 0) Store!.Write(key, secret);
        else Store!.Delete(key);
    }

    private static ISecretStore? CreateDefault()
    {
        if (OperatingSystem.IsWindows()) return new WindowsCredentialStore();
        if (OperatingSystem.IsMacOS()) return new MacKeychainStore();
        if (OperatingSystem.IsLinux() && SecretToolStore.Find() is { } tool) return new SecretToolStore(tool);
        return null;
    }
}

/// Generic credentials in Windows Credential Manager, encrypted by Windows for the signed-in user.
internal sealed class WindowsCredentialStore : ISecretStore
{
    private const uint Generic = 1, PersistLocalMachine = 2;
    private const int NotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    public string Name => Lang.T("Windows Credential Manager");

    public string? Read(string key)
    {
        if (!CredRead(key, Generic, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            return error == NotFound ? null : throw new System.ComponentModel.Win32Exception(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var bytes = new byte[credential.CredentialBlobSize];
            if (bytes.Length > 0) Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally { CredFree(pointer); }
    }

    public void Write(string key, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = Generic, TargetName = key, UserName = "RowPeek", Persist = PersistLocalMachine,
                CredentialBlob = blob, CredentialBlobSize = (uint)bytes.Length
            };
            if (!CredWrite(ref credential, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void Delete(string key)
    {
        if (CredDelete(key, Generic, 0)) return;
        int error = Marshal.GetLastWin32Error();
        if (error != NotFound) throw new System.ComponentModel.Win32Exception(error);
    }
}

/// Generic passwords in the user's login keychain (service "RowPeek", account = key).
internal sealed class MacKeychainStore : ISecretStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;
    private static readonly byte[] Service = Encoding.UTF8.GetBytes("RowPeek");

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint passwordLength, byte[] password, IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint passwordLength, out IntPtr password, out IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint length, byte[] data);
    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr item);

    public string Name => Lang.T("macOS Keychain");

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException(Lang.T("Keychain error {0}.", status));
    }

    /// Runs <paramref name="use"/> with the keychain item and its data; false when there is no such item.
    private static bool Find(string key, Action<IntPtr, byte[]> use)
    {
        var account = Encoding.UTF8.GetBytes(key);
        int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
            out uint length, out var data, out var item);
        if (status == ItemNotFound) return false;
        Check(status);
        try
        {
            var bytes = new byte[length];
            if (length > 0) Marshal.Copy(data, bytes, 0, (int)length);
            use(item, bytes);
            return true;
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }
    }

    public string? Read(string key)
    {
        string? secret = null;
        Find(key, (_, bytes) => secret = Encoding.UTF8.GetString(bytes));
        return secret;
    }

    public void Write(string key, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (Find(key, (item, _) => Check(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)bytes.Length, bytes)))) return;
        var account = Encoding.UTF8.GetBytes(key);
        Check(SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account,
            (uint)bytes.Length, bytes, IntPtr.Zero));
    }

    public void Delete(string key) => Find(key, (item, _) => Check(SecKeychainItemDelete(item)));
}

/// The freedesktop Secret Service (GNOME Keyring, KWallet) through libsecret's secret-tool; the secret goes over stdin.
internal sealed class SecretToolStore(string tool) : ISecretStore
{
    public static string? Find() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir, "secret-tool"))
        .FirstOrDefault(File.Exists);

    public string Name => Lang.T("Secret Service");

    private (int Code, string Output, string Error) Run(string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("secret-tool");
        if (input != null) process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        string error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000)) { process.Kill(); throw new TimeoutException("secret-tool"); }
        return (process.ExitCode, output.Result, error.Trim());
    }

    public string? Read(string key)
    {
        var (code, output, error) = Run(null, "lookup", "service", "RowPeek", "account", key);
        if (code == 0) return output;
        return error.Length == 0 ? null : throw new InvalidOperationException(error); // exit 1 without a message: not found
    }

    public void Write(string key, string secret)
    {
        var (code, _, error) = Run(secret, "store", "--label", "RowPeek " + key, "service", "RowPeek", "account", key);
        if (code != 0) throw new InvalidOperationException(error.Length > 0 ? error : "secret-tool");
    }

    public void Delete(string key)
    {
        var (code, _, error) = Run(null, "clear", "service", "RowPeek", "account", key);
        if (code != 0 && error.Length > 0) throw new InvalidOperationException(error);
    }
}
