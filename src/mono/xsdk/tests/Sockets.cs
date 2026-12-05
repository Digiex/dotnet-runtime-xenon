// Networking through System.Native on xsdk: TCP and UDP over loopback, blocking and async (the socket event port in
// pal_networking_xsdk.c), name lookup, and HttpClient over plain HTTP against a server this app runs itself. Each
// check prints PASS or FAIL and why; Main returns how many failed. An argument, a URL, is fetched too, its outcome
// printed but not counted. Run by tests/host.c (Work\mono10\Stage-Managed.ps1 -Source Sockets.cs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class Sockets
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

    // Runs a task to its end or a deadline, so a lost wakeup fails the check instead of hanging the run.
    static T Within<T>(Task<T> task, int milliseconds = 10_000)
    {
        if (!task.Wait(milliseconds))
            throw new TimeoutException($"no answer in {milliseconds} ms");
        return task.Result;
    }

    static byte[] Pattern(int length) => Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();

    static async Task<int> ReadFully(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total));
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    // Answers each HTTP request on the listener with its own path in a small body, until stopped.
    static async Task ServeHttp(TcpListener listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    string requestLine = await reader.ReadLineAsync();
                    string line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                    }
                    string path = requestLine?.Split(' ')[1] ?? "?";
                    byte[] body = Encoding.UTF8.GetBytes("you asked for " + path);
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + body.Length +
                        "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(body);
                }
            });
        }
    }

    public static int Main(string[] args)
    {
        Check("name lookup", () =>
        {
            Console.WriteLine("     host name {0}", Dns.GetHostName());
            IPAddress[] addresses = Dns.GetHostAddresses("localhost");
            Console.WriteLine("     localhost is {0}", string.Join(", ", addresses.Select(a => a.ToString())));
            return addresses.Any(IPAddress.IsLoopback) ? null : "no loopback address for localhost";
        });

        Check("TCP, blocking", () =>
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var endPoint = (IPEndPoint)listener.LocalEndPoint;
            Console.WriteLine("     listening on {0}", endPoint);
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(endPoint);
            using var server = listener.Accept();
            client.NoDelay = true;
            byte[] sent = Pattern(100_000);
            var sending = Task.Run(() => client.Send(sent));
            byte[] received = new byte[sent.Length];
            int total = 0;
            while (total < received.Length)
            {
                int read = server.Receive(received, total, received.Length - total, SocketFlags.None);
                if (read == 0)
                    return $"the connection closed after {total} bytes";
                total += read;
            }
            Within(sending);
            if (!received.SequenceEqual(sent))
                return "the bytes changed on the way";
            server.Send(Encoding.ASCII.GetBytes("bye"));
            client.Shutdown(SocketShutdown.Send);
            byte[] reply = new byte[16];
            int length = client.Receive(reply);
            if (Encoding.ASCII.GetString(reply, 0, length) != "bye")
                return "reply " + Encoding.ASCII.GetString(reply, 0, length);
            return server.Receive(reply) == 0 ? null : "no end of stream after Shutdown";
        });

        Check("TCP, async", () => Within(Task.Run(async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var accepting = listener.AcceptTcpClientAsync();
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var server = await accepting;
                byte[] sent = Pattern(256 * 1024);
                var clientStream = client.GetStream();
                var serverStream = server.GetStream();
                // Both ways at once, more than the socket buffers hold, so each side waits on the other.
                var echo = Task.Run(async () =>
                {
                    byte[] buffer = new byte[sent.Length];
                    int got = await ReadFully(serverStream, buffer);
                    await serverStream.WriteAsync(buffer.AsMemory(0, got));
                    return got;
                });
                var writing = clientStream.WriteAsync(sent).AsTask();
                byte[] back = new byte[sent.Length];
                int total = await ReadFully(clientStream, back);
                await writing;
                int echoed = await echo;
                if (echoed != sent.Length || total != sent.Length)
                    return $"echoed {echoed}, read back {total} of {sent.Length}";
                return back.SequenceEqual(sent) ? null : "the bytes changed on the way";
            }
            finally
            {
                listener.Stop();
            }
        })));

        // 40 clients and the 40 sockets serving them: more than one XAM select set holds.
        Check("many connections at once", () => Within(Task.Run(async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            using var stop = new CancellationTokenSource();
            var serving = ServeHttp(listener, stop.Token);
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    var stream = client.GetStream();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /{i} HTTP/1.1\r\nHost: x\r\n\r\n"));
                    return await new StreamReader(stream).ReadToEndAsync();
                }));
                for (int i = 0; i < answers.Length; i++)
                {
                    if (!answers[i].EndsWith("you asked for /" + i))
                        return $"connection {i} got {answers[i]}";
                }
                return null;
            }
            finally
            {
                stop.Cancel();
                listener.Stop();
            }
        }), 30_000));

        Check("UDP", () =>
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var sender = new UdpClient();
            var to = (IPEndPoint)receiver.Client.LocalEndPoint;
            var receiving = receiver.ReceiveAsync();
            sender.Send(Encoding.ASCII.GetBytes("datagram"), 8, to);
            UdpReceiveResult result = Within(receiving);
            string text = Encoding.ASCII.GetString(result.Buffer);
            return text == "datagram" ? null : "received " + text;
        });

        Check("connection refused", () =>
        {
            // A port nothing listens on: bind one, note it, close it.
            int port;
            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                port = ((IPEndPoint)probe.LocalEndPoint).Port;
            }
            using var client = new TcpClient();
            try
            {
                client.Connect(IPAddress.Loopback, port);
                return "connected to a closed port";
            }
            catch (SocketException e)
            {
                Console.WriteLine("     {0}: {1}", e.SocketErrorCode, e.Message);
                return e.SocketErrorCode == SocketError.ConnectionRefused ? null : "error " + e.SocketErrorCode;
            }
        });

        Check("connection refused, async", () =>
        {
            int port;
            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                port = ((IPEndPoint)probe.LocalEndPoint).Port;
            }
            using var client = new TcpClient();
            // The event port reports the failure as an error event, and xsdk's SO_ERROR can't name the cause (EIO), so
            // any SocketException will do. A hang would mean the failure was never reported.
            Exception failure = Within(client.ConnectAsync(IPAddress.Loopback, port)
                .ContinueWith(t => (Exception)t.Exception?.GetBaseException()));
            if (failure is not SocketException e)
                return failure == null ? "connected to a closed port" : failure.ToString();
            Console.WriteLine("     {0}: {1}", e.SocketErrorCode, e.Message);
            return null;
        });

        Check("HttpClient, plain HTTP", () => Within(Task.Run(async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var stop = new CancellationTokenSource();
            var serving = ServeHttp(listener, stop.Token);
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                string first = await http.GetStringAsync($"http://127.0.0.1:{port}/hello");
                using var response = await http.GetAsync($"http://localhost:{port}/second?x=1");
                string second = await response.Content.ReadAsStringAsync();
                Console.WriteLine("     {0} {1}, {2}", (int)response.StatusCode, response.Content.Headers.ContentType, second);
                if (first != "you asked for /hello")
                    return "first answer " + first;
                return second == "you asked for /second?x=1" ? null : "second answer " + second;
            }
            finally
            {
                stop.Cancel();
                listener.Stop();
            }
        }), 30_000));

        foreach (string url in args)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                var watch = Stopwatch.StartNew();
                using var response = Within(http.GetAsync(url), 30_000);
                string body = Within(response.Content.ReadAsStringAsync(), 30_000);
                Console.WriteLine("INFO {0}: {1} {2}, {3} characters in {4} ms", url, (int)response.StatusCode,
                    response.ReasonPhrase, body.Length, watch.ElapsedMilliseconds);
            }
            catch (Exception e)
            {
                Console.WriteLine("INFO {0}: {1}", url, e.GetBaseException().Message);
            }
        }

        Console.WriteLine("Sockets: {0} failed", failed);
        return failed;
    }
}
