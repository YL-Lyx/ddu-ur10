using System.Buffers.Binary;
using System.Net.Sockets;
using DDU.UR10.Core.Net;

namespace DDU.UR10.Core.Modbus;

/// <summary>A Modbus exception reply (function code with the high bit set).</summary>
public sealed class ModbusException(byte function, byte code)
    : IOException($"Modbus exception: function 0x{function:X2} -> exception code 0x{code:X2}")
{
    public byte Function { get; } = function;
    public byte Code { get; } = code;
}

/// <summary>
/// Minimal Modbus TCP client (MBAP framing): read holding (3), read input (4), write single (6), write multiple (16).
/// Synchronous and serialised by a lock; one request at a time. Socket timeout 0.5 s, NoDelay.
/// </summary>
public sealed class ModbusTcpClient : IDisposable
{
    readonly object gate = new();
    readonly string host;
    readonly int port;
    readonly byte unitId;
    readonly TimeSpan timeout;
    TcpClient? client;
    NetworkStream? stream;
    ushort transactionId;

    public ModbusTcpClient(string host, int port = 502, byte unitId = 1, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        this.host = host;
        this.port = port;
        this.unitId = unitId;
        this.timeout = timeout ?? TimeSpan.FromSeconds(0.5);
    }

    public string Host => host;
    public bool Connected { get { lock (gate) return client?.Connected == true; } }

    /// <summary>Opens the connection (3 s connect timeout: Windows reports "refused" after about 2 s).</summary>
    public void Connect(CancellationToken cancel = default)
    {
        lock (gate)
        {
            CloseLocked();
            client = ConnectFailureException.Connect(host, port, TimeSpan.FromSeconds(3), cancel);
            client.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            client.SendTimeout = (int)timeout.TotalMilliseconds;
            stream = client.GetStream();
        }
    }

    public ushort[] ReadHoldingRegisters(ushort address, ushort count) => Read(3, address, count);

    public ushort[] ReadInputRegisters(ushort address, ushort count) => Read(4, address, count);

    public void WriteRegister(ushort address, ushort value)
    {
        Span<byte> pdu = stackalloc byte[5];
        pdu[0] = 6;
        BinaryPrimitives.WriteUInt16BigEndian(pdu[1..], address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu[3..], value);
        Request(pdu);
    }

    public void WriteRegisters(ushort address, ReadOnlySpan<ushort> values)
    {
        if (values.Length is 0 or > 123) throw new ArgumentOutOfRangeException(nameof(values));
        var pdu = new byte[6 + 2 * values.Length];
        pdu[0] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Length);
        pdu[5] = (byte)(2 * values.Length);
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + 2 * i), values[i]);
        Request(pdu);
    }

    ushort[] Read(byte function, ushort address, ushort count)
    {
        if (count is 0 or > 125) throw new ArgumentOutOfRangeException(nameof(count));
        Span<byte> pdu = stackalloc byte[5];
        pdu[0] = function;
        BinaryPrimitives.WriteUInt16BigEndian(pdu[1..], address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu[3..], count);
        byte[] body = Request(pdu);
        if (body.Length < 2 || body[1] != 2 * count || body.Length < 2 + 2 * count)
            throw new InvalidDataException($"Modbus read reply has the wrong length ({body.Length} bytes for {count} registers).");
        var result = new ushort[count];
        for (int i = 0; i < count; i++) result[i] = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2 + 2 * i));
        return result;
    }

    /// <summary>Sends a PDU and returns the reply PDU (function code first).</summary>
    byte[] Request(ReadOnlySpan<byte> pdu)
    {
        lock (gate)
        {
            if (stream is null) throw new IOException("Modbus client is not connected.");
            try
            {
                ushort tid = ++transactionId;
                var frame = new byte[7 + pdu.Length];
                BinaryPrimitives.WriteUInt16BigEndian(frame, tid);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
                frame[6] = unitId;
                pdu.CopyTo(frame.AsSpan(7));
                stream.Write(frame);

                var header = new byte[7];
                while (true)
                {
                    stream.ReadExactly(header);
                    ushort replyTid = BinaryPrimitives.ReadUInt16BigEndian(header);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if (length < 2 || length > 260) throw new InvalidDataException($"Bad Modbus length {length}.");
                    var body = new byte[length - 1];
                    stream.ReadExactly(body);
                    if (replyTid != tid) continue;   // a late reply to an earlier (timed-out) request
                    if ((body[0] & 0x80) != 0) throw new ModbusException((byte)(body[0] & 0x7F), body.Length > 1 ? body[1] : (byte)0);
                    if (body[0] != pdu[0]) throw new InvalidDataException($"Unexpected Modbus function {body[0]}.");
                    return body;
                }
            }
            catch (ModbusException)
            {
                throw;   // a proper reply: the connection is fine
            }
            catch (InvalidDataException)
            {
                CloseLocked();   // out of step with the stream: not reused
                throw;
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                CloseLocked();   // a timed-out or broken stream is not reused
                throw new IOException($"Modbus communication with {host} failed: {e.Message}", e);
            }
        }
    }

    void CloseLocked()
    {
        stream?.Dispose();
        client?.Dispose();
        stream = null;
        client = null;
    }

    public void Dispose()
    {
        lock (gate) CloseLocked();
    }
}
