using Renci.SshNet;
using Renci.SshNet.Common;

namespace RowPeek;

/// A local port forwarded over SSH to the profile's database host and port, open while the profile is connected.
internal sealed class SshTunnel : IDisposable
{
    private readonly SshClient client;
    private readonly ForwardedPortLocal forward;

    /// The server's host key as "SHA256:…", for remembering it in the profile.
    public string Fingerprint { get; }
    public int LocalPort => checked((int)forward.BoundPort);

    private SshTunnel(SshClient client, ForwardedPortLocal forward, string fingerprint)
    {
        this.client = client;
        this.forward = forward;
        Fingerprint = fingerprint;
    }

    /// The SSH server refused the login, or a password or key passphrase is needed: ask for one and try again.
    public static bool IsAuthFailure(Exception ex) => ex is SshAuthenticationException or SshPassPhraseNullOrEmptyException
        || ex is InvalidOperationException { Data: { } data } && data.Contains(nameof(SshTunnel));

    public static async Task<SshTunnel> Open(Profile p, CancellationToken token)
    {
        var ssh = p.Ssh ?? throw new InvalidOperationException("No SSH settings.");
        var methods = new List<AuthenticationMethod>();
        if (ssh.KeyFile is { Length: > 0 } key)
            methods.Add(new PrivateKeyAuthenticationMethod(ssh.User, p.SshPassword.Length > 0 ? new PrivateKeyFile(key, p.SshPassword) : new PrivateKeyFile(key)));
        else if (p.SshPassword.Length > 0)
        {
            methods.Add(new PasswordAuthenticationMethod(ssh.User, p.SshPassword));
            var interactive = new KeyboardInteractiveAuthenticationMethod(ssh.User);
            interactive.AuthenticationPrompt += (_, e) => { foreach (var prompt in e.Prompts) prompt.Response = p.SshPassword; };
            methods.Add(interactive);
        }
        else
        {
            var missing = new InvalidOperationException(Lang.T("Enter the SSH password."));
            missing.Data[nameof(SshTunnel)] = true;
            throw missing;
        }

        var info = new ConnectionInfo(ssh.Host, ssh.Port, ssh.User, [.. methods]) { Timeout = TimeSpan.FromSeconds(p.ConnectTimeout) };
        var client = CreateClient(info);
        string fingerprint = "";
        bool changed = false;
        client.HostKeyReceived += (_, e) =>
        {
            fingerprint = "SHA256:" + e.FingerPrintSHA256;
            changed = ssh.Fingerprint != null && ssh.Fingerprint != fingerprint;
            e.CanTrust = !changed;
        };
        try
        {
            await client.ConnectAsync(token);
            var forward = new ForwardedPortLocal("127.0.0.1", 0, p.Host, checked((uint)p.Port));
            client.AddForwardedPort(forward);
            forward.Start();
            return new SshTunnel(client, forward, fingerprint);
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (changed)
                throw new InvalidOperationException(Lang.T("The SSH server's host key has changed (now {0}, expected {1}). If the server was reinstalled, clear the remembered key in the connection settings.",
                    fingerprint, ssh.Fingerprint!), ex);
            throw;
        }
    }

    internal static SshClient CreateClient(ConnectionInfo info) => new(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };

    public void Dispose()
    {
        try { if (forward.IsStarted) forward.Stop(); } catch (Exception) { /* the server may already be gone */ }
        forward.Dispose();
        client.Dispose();
    }
}
