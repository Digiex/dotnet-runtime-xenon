// Tries the socket reads SslStream makes, one at a time on a loopback connection, and prints what each gives:
// for finding which System.Native call a failure comes from. Run by tests/host.c.
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

public static class SocketProbe
{
    static void Try(string name, Func<object> step)
    {
        try
        {
            Console.WriteLine("{0}: {1}", name, step());
        }
        catch (Exception e)
        {
            Console.WriteLine("{0}: {1}: {2} ({3})", name, e.GetType().Name, e.Message,
                (e as SocketException)?.SocketErrorCode);
        }
    }

    public static int Main()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint);
        using var server = listener.Accept();
        server.Send(new byte[] { 1, 2, 3 });
        System.Threading.Thread.Sleep(100);
        Try("Available", () => client.Available);
        Try("Poll", () => client.Poll(1000, SelectMode.SelectRead));
        Try("blocking zero-byte Receive", () => client.Receive(Array.Empty<byte>()));
        Try("async zero-byte ReceiveAsync", () => client.ReceiveAsync(Memory<byte>.Empty).AsTask().Wait(5000));
        Try("NetworkStream zero-byte ReadAsync", () =>
            new NetworkStream(client, false).ReadAsync(Memory<byte>.Empty).AsTask().Wait(5000));
        Try("async ReceiveAsync", () =>
        {
            var buffer = new byte[16];
            var task = client.ReceiveAsync(buffer.AsMemory()).AsTask();
            return task.Wait(5000) ? $"{task.Result} bytes" : "timed out";
        });
        Try("async ReceiveAsync, nothing yet", () =>
        {
            var buffer = new byte[16];
            var task = client.ReceiveAsync(buffer.AsMemory()).AsTask();
            server.Send(new byte[] { 4 });
            return task.Wait(5000) ? $"{task.Result} bytes" : "timed out";
        });
        Try("async zero-byte, nothing yet", () =>
        {
            var task = client.ReceiveAsync(Memory<byte>.Empty).AsTask();
            server.Send(new byte[] { 5 });
            return task.Wait(5000) ? $"{task.Result} bytes" : "timed out";
        });
        return 0;
    }
}
