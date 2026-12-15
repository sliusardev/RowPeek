using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace RowPeek;

/// Why the server certificate failed the check against the chosen CA. The drivers only say that it failed, so after a
/// failure RowPeek reads the certificate over a handshake of its own (PostgreSQL's SSLRequest, MySQL's SSL request packet).
internal static class TlsDiagnosis
{
    /// The reason in words, or null when the certificate looks valid on its own (the driver's message then stands).
    internal static string? Explain(X509Certificate2 server, X509Certificate2Collection authorities, string? host, DateTime now)
    {
        if (now < server.NotBefore) return Lang.T("The server certificate is not valid until {0}.", server.NotBefore.ToString("d"));
        if (now > server.NotAfter) return Lang.T("The server certificate expired on {0}.", server.NotAfter.ToString("d"));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now;
        try
        {
            if (!chain.Build(server))
                return chain.ChainStatus.Any(s => s.Status == X509ChainStatusFlags.NotTimeValid)
                    ? Lang.T("A certificate that signs the server certificate has expired or is not valid yet.")
                    : Lang.T("The server certificate is not signed by the chosen CA.");
        }
        finally { foreach (var element in chain.ChainElements) element.Certificate.Dispose(); }
        if (host != null && !server.MatchesHostname(host))
            return Lang.T("The server certificate is for {0}, not {1}.", string.Join(", ", Names(server)), host);
        return null;
    }

    private static IEnumerable<string> Names(X509Certificate2 certificate)
    {
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(e => e.EnumerateDnsNames().Concat(e.EnumerateIPAddresses().Select(ip => ip.ToString()))).ToList();
        return names.Count > 0 ? names : [certificate.GetNameInfo(X509NameType.SimpleName, false)];
    }

    internal static X509Certificate2Collection Authorities(string file)
    {
        var all = new X509Certificate2Collection();
        try { all.ImportFromPemFile(file); }
        catch (Exception) when (all.Count == 0) { all.Add(X509CertificateLoader.LoadCertificateFromFile(file)); }
        return all;
    }

    /// The message for a failed check of the server certificate; the generic one when the server cannot be read again.
    internal static async Task<string> Describe(Profile p, CancellationToken token)
    {
        string fallback = Lang.T("The server certificate is not signed by the chosen CA.");
        try
        {
            // Through a tunnel the name is not checked (the drivers verify the CA only).
            string host = p.TunnelPort != null ? "127.0.0.1" : p.Host;
            using var server = await ServerCertificate(p.Engine, host, p.TunnelPort ?? p.Port, p.ConnectTimeout, token);
            if (server == null) return fallback;
            var authorities = Authorities(p.TlsCa!);
            try { return Explain(server, authorities, p.TunnelPort != null ? null : p.Host, DateTime.Now) ?? fallback; }
            finally { foreach (var authority in authorities) authority.Dispose(); }
        }
        catch (Exception) when (!token.IsCancellationRequested) { return fallback; }
    }

    internal static async Task<X509Certificate2?> ServerCertificate(Engine engine, string host, int port, int timeoutSeconds, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 15)));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, timeout.Token);
        var stream = tcp.GetStream();
        if (engine == Engine.PostgreSQL)
        {
            var request = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(request, 8);
            BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(4), 80877103);
            await stream.WriteAsync(request, timeout.Token);
            var answer = new byte[1];
            await stream.ReadExactlyAsync(answer, timeout.Token);
            if (answer[0] != 'S') return null;
        }
        else
        {
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, timeout.Token);
            // A real greeting is about a hundred bytes; the length comes from the server, so it is bounded.
            int length = header[0] | header[1] << 8 | header[2] << 16;
            if (length > 64 * 1024) return null;
            var greeting = new byte[length];
            await stream.ReadExactlyAsync(greeting, timeout.Token);
            if (greeting.Length == 0 || greeting[0] == 0xFF) return null;
            // SSL request: CLIENT_PROTOCOL_41 | CLIENT_SSL | CLIENT_SECURE_CONNECTION, 16 MB packets, utf8mb4.
            var packet = new byte[4 + 32];
            packet[0] = 32;
            packet[3] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 0x200 | 0x800 | 0x8000);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), 1 << 24);
            packet[12] = 45;
            await stream.WriteAsync(packet, timeout.Token);
        }
        X509Certificate2? seen = null;
        await using var ssl = new SslStream(stream, false, (_, certificate, _, _) =>
        {
            seen?.Dispose();
            if (certificate != null) seen = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return false; // only reading it
        });
        try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token); }
        catch (AuthenticationException) { }
        return seen;
    }
}
