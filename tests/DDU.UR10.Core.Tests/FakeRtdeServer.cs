using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DDU.UR10.Core.Rtde;

namespace DDU.UR10.Core.Tests;

/// <summary>
/// A minimal RTDE controller on 127.0.0.1 for tests: protocol negotiation, controller version, output setup,
/// start/pause, and data packages every <see cref="SendInterval"/> with a robot timestamp advancing 8 ms per package.
/// Joint j of package n is 0.1 * j + 0.008 * n (so q0 equals the robot timestamp).
/// </summary>
sealed class FakeRtdeServer : IDisposable
{
    static readonly Dictionary<string, string> Types = new()
    {
        ["timestamp"] = "DOUBLE",
        ["actual_q"] = "VECTOR6D",
        ["actual_qd"] = "VECTOR6D",
        ["actual_TCP_pose"] = "VECTOR6D",
        ["robot_mode"] = "INT32",
        ["safety_mode"] = "INT32",
        ["runtime_state"] = "UINT32",
        ["speed_scaling"] = "DOUBLE",
        ["target_speed_fraction"] = "DOUBLE",
    };

    readonly TcpListener listener;
    readonly CancellationTokenSource stop = new();
    readonly Thread acceptThread;
    readonly List<TcpClient> clients = [];
    long packageCounter;

    public FakeRtdeServer(int maxProtocol = 2, IEnumerable<string>? notFound = null, int dropAfterPackages = 0)
    {
        MaxProtocol = maxProtocol;
        NotFound = new HashSet<string>(notFound ?? []);
        DropAfterPackages = dropAfterPackages;
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "FakeRtdeServer accept" };
        acceptThread.Start();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int MaxProtocol { get; }
    public HashSet<string> NotFound { get; }
    public int DropAfterPackages { get; }
    public TimeSpan SendInterval { get; init; } = TimeSpan.FromMilliseconds(2);
    public int Connections;

    void AcceptLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch { return; }
            lock (clients) clients.Add(client);
            Interlocked.Increment(ref Connections);
            new Thread(() => Serve(client)) { IsBackground = true, Name = "FakeRtdeServer client" }.Start();
        }
    }

    void Serve(TcpClient client)
    {
        var stream = client.GetStream();
        var writeLock = new object();
        int protocol = 1;
        string[] names = [];
        string[] types = [];
        CancellationTokenSource? streaming = null;
        void Send(byte type, byte[] payload)
        {
            var p = RtdeProtocol.Packet(type, payload);
            lock (writeLock) stream.Write(p, 0, p.Length);
        }

        try
        {
            var header = new byte[3];
            while (!stop.IsCancellationRequested)
            {
                stream.ReadExactly(header);
                int size = BinaryPrimitives.ReadUInt16BigEndian(header);
                var payload = new byte[size - 3];
                stream.ReadExactly(payload);
                switch (header[2])
                {
                    case RtdeProtocol.RequestProtocolVersion:
                        int requested = BinaryPrimitives.ReadUInt16BigEndian(payload);
                        bool ok = requested <= MaxProtocol;
                        if (ok) protocol = requested;
                        Send(RtdeProtocol.RequestProtocolVersion, [(byte)(ok ? 1 : 0)]);
                        break;
                    case RtdeProtocol.GetUrControlVersion:
                        var v = new byte[16];
                        BinaryPrimitives.WriteUInt32BigEndian(v, 3);
                        BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(4), 15);
                        BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(8), 8);
                        BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(12), 106);
                        Send(RtdeProtocol.GetUrControlVersion, v);
                        break;
                    case RtdeProtocol.SetupOutputs:
                        string list = Encoding.ASCII.GetString(protocol >= 2 ? payload.AsSpan(8) : payload);
                        names = list.Split(',');
                        types = names.Select(n => NotFound.Contains(n) || !Types.ContainsKey(n) ? "NOT_FOUND" : Types[n]).ToArray();
                        byte[] typeBytes = Encoding.ASCII.GetBytes(string.Join(",", types));
                        Send(RtdeProtocol.SetupOutputs, protocol >= 2 ? [1, .. typeBytes] : typeBytes);
                        break;
                    case RtdeProtocol.Start:
                        Send(RtdeProtocol.Start, [1]);
                        streaming = new CancellationTokenSource();
                        var token = streaming.Token;
                        int p = protocol;
                        string[] n = names, t = types;
                        new Thread(() => StreamLoop(client, Send, p, n, t, token)) { IsBackground = true }.Start();
                        break;
                    case RtdeProtocol.Pause:
                        streaming?.Cancel();
                        Send(RtdeProtocol.Pause, [1]);
                        break;
                }
            }
        }
        catch
        {
            // client went away
        }
        finally
        {
            streaming?.Cancel();
            client.Dispose();
        }
    }

    void StreamLoop(TcpClient client, Action<byte, byte[]> send, int protocol, string[] names, string[] types, CancellationToken token)
    {
        int sent = 0;
        try
        {
            // One text message first, as a controller may send.
            byte[] msg = Encoding.ASCII.GetBytes("hello");
            byte[] src = Encoding.ASCII.GetBytes("fake");
            send(RtdeProtocol.TextMessage, protocol >= 2 ? [(byte)msg.Length, .. msg, (byte)src.Length, .. src, 0] : [0, .. msg]);

            while (!token.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                long n = Interlocked.Increment(ref packageCounter);
                double ts = 0.008 * n;
                var data = new List<byte>();
                if (protocol >= 2) data.Add(1);
                for (int i = 0; i < names.Length; i++)
                {
                    switch (names[i])
                    {
                        case "timestamp": AddDouble(data, ts); break;
                        case "actual_q": for (int j = 0; j < 6; j++) AddDouble(data, 0.1 * j + ts); break;
                        case "actual_qd": for (int j = 0; j < 6; j++) AddDouble(data, 0); break;
                        case "actual_TCP_pose": for (int j = 0; j < 6; j++) AddDouble(data, j); break;
                        case "robot_mode": AddInt(data, 7); break;
                        case "safety_mode": AddInt(data, 1); break;
                        case "runtime_state": AddInt(data, 1); break;
                        case "speed_scaling": AddDouble(data, 1.0); break;
                        case "target_speed_fraction": AddDouble(data, 0.5); break;
                    }
                }
                send(RtdeProtocol.DataPackage, data.ToArray());
                sent++;
                if (DropAfterPackages > 0 && sent >= DropAfterPackages)
                {
                    client.Close();
                    return;
                }
                Thread.Sleep(SendInterval);
            }
        }
        catch
        {
            // connection closed
        }
    }

    static void AddDouble(List<byte> data, double value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, value);
        data.AddRange(b.ToArray());
    }

    static void AddInt(List<byte> data, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        data.AddRange(b.ToArray());
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        lock (clients) foreach (var c in clients) c.Dispose();
        acceptThread.Join(TimeSpan.FromSeconds(1));
    }
}
