using System.Net.Sockets;
using System.Text;
using DDU.UR10.Core.Net;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Robot;

/// <summary>
/// Sends a URScript program to the controller's secondary client interface (port 30002). The controller compiles and
/// runs it at once, replacing (stopping) any program that runs. Used only by <see cref="UrController.TryStartProgram"/>.
/// </summary>
public static class SecondaryClient
{
    public const int Port = 30002;

    /// <summary>
    /// Opens a fresh connection, writes the script (plus a final newline) in one piece, half-closes the connection
    /// and reads (and discards) what the controller sends until it closes or <paramref name="drain"/> has passed, then
    /// closes. Reading before closing matters on Windows: closing a socket with unread received data sends a reset,
    /// which may make the peer drop data it has not read yet. Throws <see cref="IOException"/>
    /// (ConnectFailureException for connection problems).
    /// </summary>
    public static void SendScript(string host, string script, int port = Port, TimeSpan? drain = null,
        CancellationToken cancel = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        string text = script.EndsWith('\n') ? script : script + "\n";
        byte[] bytes = Encoding.ASCII.GetBytes(text);

        using var client = ConnectFailureException.Connect(host, port, TimeSpan.FromSeconds(3), cancel);
        client.SendTimeout = 2000;
        var socket = client.Client;
        try
        {
            var stream = client.GetStream();
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException e)
        {
            throw new IOException($"Sending the program to {host}:{port} failed: {e.Message}", e);
        }

        // Drain until the controller closes its side or the time is up.
        var buffer = new byte[4096];
        long end = MonoClock.Now + MonoClock.FromSeconds((drain ?? TimeSpan.FromSeconds(0.5)).TotalSeconds);
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                int left = (int)(MonoClock.SecondsBetween(MonoClock.Now, end) * 1000);
                if (left <= 0) break;
                if (!socket.Poll(Math.Min(left, 50) * 1000, SelectMode.SelectRead)) continue;
                if (socket.Receive(buffer) == 0) break;   // closed by the controller
            }
        }
        catch (SocketException)
        {
            // The controller reset the connection after taking the program: nothing left to do.
        }
    }
}
