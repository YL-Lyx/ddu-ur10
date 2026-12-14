using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using DDU.UR10.Core.Net;

namespace DDU.UR10.Core.Rtde;

/// <summary>Controller software version, e.g. 3.15.8.</summary>
public readonly record struct ControllerVersion(uint Major, uint Minor, uint Bugfix, uint Build)
{
    public override string ToString() => $"{Major}.{Minor}.{Bugfix}.{Build}";
}

/// <summary>An output recipe as accepted by the controller.</summary>
public sealed record RtdeRecipe(int Id, IReadOnlyList<string> Names, IReadOnlyList<string> Types)
{
    /// <summary>Doubles per data package after decoding.</summary>
    public int Width => Types.Sum(RtdeProtocol.Width);

    /// <summary>Index of the first double of a variable in the decoded row, or -1.</summary>
    public int Offset(string name)
    {
        int offset = 0;
        for (int i = 0; i < Names.Count; i++)
        {
            if (Names[i] == name) return offset;
            offset += RtdeProtocol.Width(Types[i]);
        }
        return -1;
    }
}

/// <summary>Raised when the controller rejects a recipe: lists the names it does not know or that are in use.</summary>
public sealed class RtdeRecipeException(string message, IReadOnlyList<string> notFound, IReadOnlyList<string> inUse)
    : IOException(message)
{
    public IReadOnlyList<string> NotFound { get; } = notFound;
    public IReadOnlyList<string> InUse { get; } = inUse;
}

/// <summary>
/// One synchronous RTDE connection. Not thread-safe: one thread drives it.
/// Read-only use: negotiate, set up outputs, start, then <see cref="ReadData"/> in a loop.
/// </summary>
public sealed class RtdeConnection : IDisposable
{
    readonly TcpClient client;
    readonly NetworkStream stream;
    readonly byte[] header = new byte[RtdeProtocol.HeaderSize];
    byte[] payload = new byte[4096];

    RtdeConnection(TcpClient client)
    {
        this.client = client;
        stream = client.GetStream();
    }

    public int ProtocolVersion { get; private set; } = 1;

    /// <summary>Last text message from the controller (warnings, errors), if any.</summary>
    public string? LastTextMessage { get; private set; }

    /// <summary>Connects and negotiates protocol v2, falling back to v1.</summary>
    public static RtdeConnection Open(string host, int port = RtdeProtocol.Port, TimeSpan? connectTimeout = null,
        TimeSpan? readTimeout = null, CancellationToken cancel = default)
    {
        var client = ConnectFailureException.Connect(host, port, connectTimeout ?? TimeSpan.FromSeconds(3), cancel);
        var c = new RtdeConnection(client);
        try
        {
            int timeoutMs = (int)(readTimeout ?? TimeSpan.FromSeconds(1)).TotalMilliseconds;
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            if (c.RequestProtocol(2)) c.ProtocolVersion = 2;
            else if (c.RequestProtocol(1)) c.ProtocolVersion = 1;
            else throw new IOException("The controller accepted neither RTDE protocol version 2 nor 1.");
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    bool RequestProtocol(ushort version)
    {
        Send(RtdeProtocol.RequestProtocolVersion, RtdeProtocol.ProtocolVersionPayload(version));
        var reply = Expect(RtdeProtocol.RequestProtocolVersion);
        return reply.Length >= 1 && reply[0] == 1;
    }

    public ControllerVersion GetControllerVersion()
    {
        Send(RtdeProtocol.GetUrControlVersion, []);
        var r = Expect(RtdeProtocol.GetUrControlVersion);
        if (r.Length < 16) throw new InvalidDataException("Short controller version reply.");
        return new ControllerVersion(
            BinaryPrimitives.ReadUInt32BigEndian(r),
            BinaryPrimitives.ReadUInt32BigEndian(r[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(r[8..]),
            BinaryPrimitives.ReadUInt32BigEndian(r[12..]));
    }

    /// <summary>Sets up an output recipe. Throws <see cref="RtdeRecipeException"/> listing unknown or busy names.</summary>
    public RtdeRecipe SetupOutputs(IReadOnlyList<string> names, double frequency)
    {
        Send(RtdeProtocol.SetupOutputs, RtdeProtocol.SetupOutputsPayload(ProtocolVersion, frequency, names));
        var r = Expect(RtdeProtocol.SetupOutputs);
        int id = 0;
        if (ProtocolVersion >= 2)
        {
            if (r.Length < 1) throw new InvalidDataException("Empty output setup reply.");
            id = r[0];
            r = r[1..];
        }
        string[] types = Encoding.ASCII.GetString(r).Split(',');
        if (types.Length != names.Count)
            throw new InvalidDataException($"Output setup reply has {types.Length} types for {names.Count} names.");

        var notFound = new List<string>();
        var inUse = new List<string>();
        for (int i = 0; i < types.Length; i++)
        {
            if (types[i] == "NOT_FOUND") notFound.Add(names[i]);
            else if (types[i] == "IN_USE") inUse.Add(names[i]);
            else if (RtdeProtocol.SizeOf(types[i]) < 0) notFound.Add(names[i]);
        }
        if (notFound.Count > 0 || inUse.Count > 0 || (ProtocolVersion >= 2 && id == 0))
            throw new RtdeRecipeException(
                $"The controller rejected the output recipe (not found: {string.Join(", ", notFound)}; in use: {string.Join(", ", inUse)}).",
                notFound, inUse);
        return new RtdeRecipe(id, names.ToArray(), types);
    }

    public void StartStreaming()
    {
        Send(RtdeProtocol.Start, []);
        var r = Expect(RtdeProtocol.Start);
        if (r.Length < 1 || r[0] != 1) throw new IOException("The controller refused to start RTDE streaming.");
    }

    /// <summary>Asks the controller to pause streaming. Best effort; used before closing.</summary>
    public void PauseStreaming()
    {
        try { Send(RtdeProtocol.Pause, []); } catch (IOException) { } catch (SocketException) { } catch (ObjectDisposedException) { }
    }

    /// <summary>Reads packets until a data package arrives and decodes it into <paramref name="row"/>
    /// (length >= recipe.Width). Text messages are kept in <see cref="LastTextMessage"/>.
    /// Throws IOException on timeout or a closed connection.</summary>
    public void ReadData(RtdeRecipe recipe, Span<double> row)
    {
        while (true)
        {
            byte type = ReadPacket(out var data);
            if (type == RtdeProtocol.TextMessage)
            {
                LastTextMessage = DecodeText(data);
                continue;
            }
            if (type != RtdeProtocol.DataPackage) continue;   // late replies (e.g. to pause) are ignored

            int offset = 0;
            if (ProtocolVersion >= 2)
            {
                if (data.Length < 1 || data[0] != recipe.Id) continue;   // another recipe
                offset = 1;
            }
            int column = 0;
            foreach (string t in recipe.Types)
            {
                int used = RtdeProtocol.Decode(t, data[offset..], row[column..]);
                offset += used;
                column += RtdeProtocol.Width(t);
            }
            return;
        }
    }

    void Send(byte type, ReadOnlySpan<byte> body)
    {
        var p = RtdeProtocol.Packet(type, body);
        stream.Write(p, 0, p.Length);
    }

    ReadOnlySpan<byte> Expect(byte type)
    {
        while (true)
        {
            byte t = ReadPacket(out var data);
            if (t == type) return data;
            if (t == RtdeProtocol.TextMessage) { LastTextMessage = DecodeText(data); continue; }
            if (t == RtdeProtocol.DataPackage) continue;
            throw new InvalidDataException($"Expected RTDE packet '{(char)type}', got '{(char)t}'.");
        }
    }

    /// <summary>Reads one packet; <paramref name="data"/> stays valid until the next read.</summary>
    byte ReadPacket(out ReadOnlySpan<byte> data)
    {
        ReadExactly(header);
        int size = BinaryPrimitives.ReadUInt16BigEndian(header);
        if (size < RtdeProtocol.HeaderSize) throw new InvalidDataException($"Bad RTDE packet size {size}.");
        int length = size - RtdeProtocol.HeaderSize;
        if (payload.Length < length) payload = new byte[Math.Max(length, payload.Length * 2)];
        ReadExactly(payload.AsSpan(0, length));
        data = payload.AsSpan(0, length);
        return header[2];
    }

    void ReadExactly(Span<byte> buffer)
    {
        try
        {
            stream.ReadExactly(buffer);
        }
        catch (EndOfStreamException)
        {
            throw new IOException("The robot closed the RTDE connection.");
        }
    }

    string DecodeText(ReadOnlySpan<byte> data)
    {
        try
        {
            if (ProtocolVersion >= 2 && data.Length >= 1)
            {
                int n = data[0];
                string message = Encoding.ASCII.GetString(data.Slice(1, Math.Min(n, data.Length - 1)));
                int at = 1 + n;
                string source = "";
                if (at < data.Length)
                {
                    int m = data[at];
                    source = Encoding.ASCII.GetString(data.Slice(at + 1, Math.Min(m, data.Length - at - 1)));
                }
                return source.Length > 0 ? $"{source}: {message}" : message;
            }
            return Encoding.ASCII.GetString(data.Length > 0 ? data[1..] : data);
        }
        catch (ArgumentException)
        {
            return Encoding.ASCII.GetString(data);
        }
    }

    public void Dispose()
    {
        stream.Dispose();
        client.Dispose();
    }
}
