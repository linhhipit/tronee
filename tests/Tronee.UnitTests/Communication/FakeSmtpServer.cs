using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MimeKit;

namespace Tronee.UnitTests.Communication;

// An SMTP server inside the test process, on loopback only. Reply overrides one step:
// "CONNECT", a command verb, or "." for the end of the message data. Return Drop to close the connection there.
internal sealed class FakeSmtpServer : IAsyncDisposable
{
    internal const string Drop = "";
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentBag<Task> sessions = [];
    private readonly Task accepting;

    internal FakeSmtpServer()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    internal int Port { get; }
    internal X509Certificate2? Certificate { get; init; }
    internal bool ImplicitTls { get; init; }
    internal bool OfferStartTls { get; init; }
    internal Func<string, string?> Reply { get; set; } = _ => null;
    internal Func<string, CancellationToken, Task> Before { get; set; } = (_, _) => Task.CompletedTask;
    internal ConcurrentQueue<Received> Messages { get; } = [];
    internal ConcurrentQueue<(string Line, bool Encrypted)> Commands { get; } = [];

    internal sealed record Received(string Raw, bool Encrypted)
    {
        internal MimeMessage Parse() => MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(Raw)));
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                sessions.Add(ServeAsync(client));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Stream stream = client.GetStream();
        try
        {
            if (ImplicitTls)
                stream = await SecureAsync(stream);
            if (!await AnswerAsync("CONNECT", "220 fixture ESMTP"))
                return;

            while (await ReadLineAsync(stream) is { } line)
            {
                var encrypted = stream is SslStream;
                Commands.Enqueue((line, encrypted));
                var verb = line.Split(' ', ':')[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                        var upgrade = OfferStartTls && !encrypted ? "250-STARTTLS\r\n" : "";
                        if (!await AnswerAsync(verb, $"250-fixture\r\n{upgrade}250-AUTH PLAIN\r\n250 8BITMIME"))
                            return;
                        break;
                    case "STARTTLS":
                        if (!await AnswerAsync(verb, "220 ready"))
                            return;
                        if (Reply(verb) is null)
                            stream = await SecureAsync(stream);
                        break;
                    case "AUTH":
                        if (!await AnswerAsync(verb, "235 authenticated"))
                            return;
                        break;
                    case "DATA":
                        if (!await AnswerAsync(verb, "354 send"))
                            return;
                        if (Reply(verb) is not null)
                            break;
                        var data = new StringBuilder();
                        while (await ReadLineAsync(stream) is { } part && part != ".")
                            data.Append(part.StartsWith('.') ? part[1..] : part).Append("\r\n");
                        // Recorded before the reply, so a dropped reply models a message that was already taken.
                        Messages.Enqueue(new(data.ToString(), encrypted));
                        if (!await AnswerAsync(".", "250 queued"))
                            return;
                        break;
                    case "QUIT":
                        await AnswerAsync(verb, "221 bye");
                        return;
                    default:
                        if (!await AnswerAsync(verb, "250 ok"))
                            return;
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            System.Security.Authentication.AuthenticationException or ObjectDisposedException)
        {
            // The client is allowed to leave at any point, including during the TLS handshake.
        }
        finally
        {
            await stream.DisposeAsync();
            client.Dispose();
        }

        async Task<bool> AnswerAsync(string step, string normal)
        {
            await Before(step, stop.Token);
            var reply = Reply(step) ?? normal;
            if (reply == Drop)
                return false;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"), stop.Token);
            return true;
        }
    }

    private async Task<SslStream> SecureAsync(Stream inner)
    {
        var secure = new SslStream(inner);
        await secure.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions { ServerCertificate = Certificate! }, stop.Token);
        return secure;
    }

    // Reads single bytes so that no TLS handshake data is consumed before the upgrade.
    private async Task<string?> ReadLineAsync(Stream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, stop.Token) == 1)
        {
            if (one[0] == '\n')
                return line.ToString().TrimEnd('\r');
            line.Append((char)one[0]);
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        // The accept loop must end first: it may be about to call the listener again, which fails once stopped.
        await accepting;
        listener.Stop();
        await Task.WhenAll(sessions);
        stop.Dispose();
    }
}

// A private authority that exists only for one test. Nothing is written to a certificate store.
internal sealed class FakeSmtpAuthority : IDisposable
{
    private readonly RSA key = RSA.Create(2048);
    private readonly X509Certificate2 root;
    private readonly List<X509Certificate2> issued = [];

    internal FakeSmtpAuthority()
    {
        var request = new CertificateRequest("CN=Tronee test authority", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    internal X509Certificate2 Issue(IPAddress? address = null, string? dnsName = null)
    {
        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=fixture", serverKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        if (address is not null)
            names.AddIpAddress(address);
        if (dnsName is not null)
            names.AddDnsName(dnsName);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(12),
            RandomNumberGenerator.GetBytes(8));
        using var withKey = certificate.CopyWithPrivateKey(serverKey);
        var result = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        issued.Add(result);
        return result;
    }

    // Trusts this authority in place of the system roots and still requires a matching server name.
    internal SmtpClient CreateClient() => new()
    {
        CheckCertificateRevocation = false,
        ServerCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(new X509Certificate2(certificate));
        }
    };

    public void Dispose()
    {
        issued.ForEach(certificate => certificate.Dispose());
        root.Dispose();
        key.Dispose();
    }
}
