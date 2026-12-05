// TLS on the console: SslStream over loopback with a certificate made here, certificate checking that refuses an
// untrusted one, and HttpClient over HTTPS to each URL given as an argument, its chain checked against the CA
// certificates staged as game:\ssl\cert.pem (OpenSSL's default file: build_openssl.sh's --openssldir). Each check
// prints PASS or FAIL and why; Main returns how many failed. Run by tests/host.c built with HOST_CRYPTO
// (Work\mono10\Run-Smoke.ps1 -Crypto).
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

public static class Tls
{
    static int failed;

    static void Check(string name, Func<string> test)
    {
        string problem;
        var watch = Stopwatch.StartNew();
        try
        {
            problem = test();
        }
        catch (Exception e)
        {
            problem = e.ToString();
        }
        if (problem == null)
        {
            Console.WriteLine("PASS {0} ({1} ms)", name, watch.ElapsedMilliseconds);
        }
        else
        {
            failed++;
            Console.WriteLine("FAIL {0}: {1}", name, problem);
        }
    }

    static T Within<T>(Task<T> task, int milliseconds = 30_000)
    {
        if (!task.Wait(milliseconds))
            throw new TimeoutException($"no answer in {milliseconds} ms");
        return task.Result;
    }

    static X509Certificate2 MakeServerCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
    }

    // A TLS server on loopback for one connection: answers each line with it reversed, until the client closes.
    static async Task<string> Handshake(X509Certificate2 certificate, Func<SslStream, Task<string>> client)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serving = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                using var server = new SslStream(accepted.GetStream());
                await server.AuthenticateAsServerAsync(certificate);
                var reader = new StreamReader(server, Encoding.UTF8);
                string line;
                while ((line = await reader.ReadLineAsync()) != null)
                {
                    char[] reversed = line.ToCharArray();
                    Array.Reverse(reversed);
                    await server.WriteAsync(Encoding.UTF8.GetBytes(new string(reversed) + "\n"));
                }
            });
            using var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, port);
            string result;
            using (var stream = new SslStream(connection.GetStream()))
                result = await client(stream);
            connection.Close();
            await Task.WhenAny(serving, Task.Delay(5000));
            return result;
        }
        finally
        {
            listener.Stop();
        }
    }

    public static int Main(string[] args)
    {
        X509Certificate2 certificate = MakeServerCertificate();
        Console.WriteLine("Trusted roots from {0}: {1}", "/game:/ssl/cert.pem",
            File.Exists("/game:/ssl/cert.pem") ? "there" : "missing");

        Check("SslStream over loopback", () => Within(Handshake(certificate, async stream =>
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                // The certificate was made here, so it's trusted by its thumbprint.
                RemoteCertificateValidationCallback = (_, remote, _, _) =>
                    remote != null && remote.GetCertHashString() == certificate.GetCertHashString(),
            });
            Console.WriteLine("     {0}, {1}", stream.SslProtocol, stream.NegotiatedCipherSuite);
            await stream.WriteAsync(Encoding.UTF8.GetBytes("Xbox 360 says hello\n"));
            string answer = await new StreamReader(stream, Encoding.UTF8).ReadLineAsync();
            return answer == "olleh syas 063 xobX" ? null : "answer " + answer;
        })));

        Check("an untrusted certificate is refused", () => Within(Handshake(certificate, async stream =>
        {
            try
            {
                await stream.AuthenticateAsClientAsync("localhost");
                return "the handshake succeeded";
            }
            catch (AuthenticationException e)
            {
                Console.WriteLine("     {0}", e.Message);
                return null;
            }
        })));

        foreach (string url in args)
        {
            Check("HTTPS " + url, () =>
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var watch = Stopwatch.StartNew();
                using var response = Within(http.GetAsync(url));
                string body = Within(response.Content.ReadAsStringAsync());
                Console.WriteLine("     {0} {1}, HTTP/{2}, {3} characters in {4} ms", (int)response.StatusCode,
                    response.ReasonPhrase, response.Version, body.Length, watch.ElapsedMilliseconds);
                return response.IsSuccessStatusCode ? null : "status " + (int)response.StatusCode;
            });
        }

        Console.WriteLine("Tls: {0} failed", failed);
        return failed;
    }
}
