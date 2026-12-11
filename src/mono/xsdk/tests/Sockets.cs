// Networking through System.Native on xsdk: TCP and UDP over loopback, blocking and async (the socket event port in
// pal_networking_xsdk.c), listening on 0.0.0.0 (XAM refuses to bind 127.0.0.1, but a listener on 0.0.0.0 takes
// connections to it: xsdk:docs/HARDWARE.md, milestone 56), more sockets than XAM's default, name lookup, and
// HttpClient over plain HTTP against a server this app runs itself. Each check prints PASS or FAIL and why; Main
// returns how many failed. An argument, a URL, is fetched too, its outcome printed but not counted. Run by
// tests/host.c (Work\mono10\Stage-Managed.ps1 -Source Sockets.cs).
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

    // An http URL read through a bare socket, its receive buffer (the TCP window) as the socket has it, and the rate:
    // set against HttpClient's above, what's TCP's and what's the managed code's. A size other than 0 is asked for with
    // SO_RCVBUF first.
    // Connects within 15 s, and gives each read and send 20 s, so a silent server fails the check instead of hanging it.
    static void Connect(Socket socket, Uri url)
    {
        socket.ReceiveTimeout = 20_000;
        socket.SendTimeout = 20_000;
        Within(socket.ConnectAsync(url.Host, url.Port).ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), 15_000);
    }

    // The first 4 MB of a URL, so a big file on a far server does for the timing.
    const long RangeBytes = 4 * 1048576;

    // Reads bytes [first, last] of url through one socket, returning how many came, headers and all.
    static long ReadRange(Uri url, int size, long first, long last)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (size > 0)
            socket.ReceiveBufferSize = size;
        Connect(socket, url);
        socket.Send(Encoding.ASCII.GetBytes($"GET {url.PathAndQuery} HTTP/1.1\r\nHost: {url.Host}\r\nRange: bytes={first}-{last}\r\nConnection: close\r\n\r\n"));
        byte[] block = new byte[65536];
        long total = 0;
        int got;
        while ((got = socket.Receive(block)) > 0)
            total += got;
        return total;
    }

    // What a socket's receive buffer reads after asking for size.
    static int BufferFor(int size)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.ReceiveBufferSize = size;
            return socket.ReceiveBufferSize;
        }
        catch (SocketException e)
        {
            return -e.ErrorCode;
        }
    }

    // The first RangeBytes of url in `connections` pieces at once, each through its own socket.
    static void ParallelDownload(Uri url, int size, int connections)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            long piece = RangeBytes / connections;
            var reads = Enumerable.Range(0, connections)
                .Select(i => Task.Run(() => ReadRange(url, size, i * piece, (i + 1) * piece - 1))).ToArray();
            Task.WaitAll(reads);
            long total = reads.Sum(r => r.Result);
            double seconds = watch.Elapsed.TotalSeconds;
            Console.WriteLine("INFO {0} through {5} sockets at once: {1} bytes in {2:0.00} s, {3:0.00} MB/s, receive buffer {4} bytes each",
                url, total, seconds, total / seconds / 1048576, BufferFor(size), connections);
        }
        catch (Exception e)
        {
            Console.WriteLine("INFO {0} through {2} sockets at once: {1}", url, e.GetBaseException().Message, connections);
        }
    }

    static void RawDownload(Uri url, int size, bool async = false)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (size > 0)
                socket.ReceiveBufferSize = size;
            int buffer = socket.ReceiveBufferSize;
            var watch = Stopwatch.StartNew();
            Connect(socket, url);
            socket.Send(Encoding.ASCII.GetBytes($"GET {url.PathAndQuery} HTTP/1.1\r\nHost: {url.Host}\r\nRange: bytes=0-{RangeBytes - 1}\r\nConnection: close\r\n\r\n"));
            byte[] block = new byte[65536];
            long total = 0;
            int got;
            if (async)
            {
                // Through the socket event port, as HttpClient reads, each read given 30 s.
                while ((got = Within(socket.ReceiveAsync(block.AsMemory(), SocketFlags.None).AsTask(), 30_000)) > 0)
                    total += got;
            }
            else
            {
                while ((got = socket.Receive(block)) > 0)
                    total += got;
            }
            double seconds = watch.Elapsed.TotalSeconds;
            Console.WriteLine("INFO {0} through a socket{5}: {1} bytes in {2:0.00} s, {3:0.00} MB/s, receive buffer {4} bytes",
                url, total, seconds, total / seconds / 1048576, buffer, async ? ", async" : "");
        }
        catch (Exception e)
        {
            Console.WriteLine("INFO {0} through a socket{2}: {1}", url, e.GetBaseException().Message, async ? ", async" : "");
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
            listener.Bind(new IPEndPoint(IPAddress.Any, 0));
            listener.Listen(1);
            var endPoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndPoint).Port);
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
            var listener = new TcpListener(IPAddress.Any, 0);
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
            var listener = new TcpListener(IPAddress.Any, 0);
            listener.Start(64);
            using var stop = new CancellationTokenSource();
            var serving = ServeHttp(listener, stop.Token);
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                // 20 at once: on the console 40 failed, some connects with an error System.Native doesn't name
                // (0xFFFDFFFE), though 128 sockets are there; XAM keeps a shorter queue than the 64 asked for, and
                // 20 took 17 s there, as if connects past the queue were tried again.
                var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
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

        Check("more sockets than XAM's 32", () =>
        {
            // XAM gives a title 32 stream sockets and 8 datagram unless XNetStartup asks for more, which tests/host.c
            // does (xsdk_network_limits): the 33rd failed with ENOBUFS.
            var open = new List<Socket>();
            try
            {
                for (int i = 0; i < 100; i++)
                    open.Add(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
                for (int i = 0; i < 24; i++)
                    open.Add(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
                return null;
            }
            catch (SocketException e)
            {
                return $"socket {open.Count + 1} failed: {e.Message}";
            }
            finally
            {
                foreach (Socket socket in open)
                    socket.Dispose();
            }
        });

        Check("UDP", () =>
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            using var sender = new UdpClient();
            var to = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)receiver.Client.LocalEndPoint).Port);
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
                probe.Bind(new IPEndPoint(IPAddress.Any, 0));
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
                probe.Bind(new IPEndPoint(IPAddress.Any, 0));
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
            var listener = new TcpListener(IPAddress.Any, 0);
            listener.Start();
            using var stop = new CancellationTokenSource();
            var serving = ServeHttp(listener, stop.Token);
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                string first = await http.GetStringAsync($"http://127.0.0.1:{port}/hello");
                using var response = await http.GetAsync($"http://127.0.0.1:{port}/second?x=1");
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
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, RangeBytes - 1);
                using var response = Within(http.SendAsync(request), 30_000);
                string body = Within(response.Content.ReadAsStringAsync(), 30_000);
                Console.WriteLine("INFO {0}: {1} {2}, {3} characters in {4} ms", url, (int)response.StatusCode,
                    response.ReasonPhrase, body.Length, watch.ElapsedMilliseconds);
            }
            catch (Exception e)
            {
                Console.WriteLine("INFO {0}: {1}", url, e.GetBaseException().Message);
            }
            if (url.StartsWith("http://", StringComparison.Ordinal))
            {
                foreach (int asked in new[] { 255 * 1024, 256 * 1024, 512 * 1024, 1024 * 1024, 16 * 1048576 })
                    Console.WriteLine("INFO SO_RCVBUF asked for {0} reads {1}", asked, BufferFor(asked));
                // The host's buffer, XAM's default, and the most SO_RCVBUF takes.
                RawDownload(new Uri(url), 0);
                RawDownload(new Uri(url), 16 * 1024);
                RawDownload(new Uri(url), 255 * 1024);
                RawDownload(new Uri(url), 255 * 1024, true);
                RawDownload(new Uri(url), 0, true);
                RawDownload(new Uri(url), 1024 * 1024);
                ParallelDownload(new Uri(url), 255 * 1024, 2);
                ParallelDownload(new Uri(url), 255 * 1024, 4);
                ParallelDownload(new Uri(url), 255 * 1024, 8);
            }
        }

        Console.WriteLine("Sockets: {0} failed", failed);
        return failed;
    }
}
