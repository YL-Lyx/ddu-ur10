using System.Net.Sockets;

namespace DDU.UR10.Core.Net;

/// <summary>Why a TCP connection failed, in terms a user can act on.</summary>
public enum ConnectFailureKind
{
    /// <summary>The host answered but nothing listens on the port (or a service is disabled).</summary>
    Refused,
    /// <summary>No answer in time: wrong IP, cable, subnet, or the host is off.</summary>
    Timeout,
    /// <summary>Windows refused the connection (WSAEACCES, 10013): usually a firewall rule for this program.</summary>
    BlockedByFirewall,
    /// <summary>No route to the host or network: wrong subnet, adapter down, VPN; on macOS also no local network permission.</summary>
    Unreachable,
    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>A connection failure with a short English explanation.</summary>
public sealed class ConnectFailureException : IOException
{
    public ConnectFailureException(ConnectFailureKind kind, string host, int port, Exception? inner = null)
        : base(Describe(kind, host, port, OperatingSystem.IsMacOS()), inner)
    {
        Kind = kind;
        Host = host;
        Port = port;
    }

    public ConnectFailureKind Kind { get; }
    public string Host { get; }
    public int Port { get; }

    public static ConnectFailureKind Classify(SocketException e) => e.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => ConnectFailureKind.Refused,
        SocketError.TimedOut => ConnectFailureKind.Timeout,
        SocketError.AccessDenied => ConnectFailureKind.BlockedByFirewall,
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown
            or SocketError.HostDown => ConnectFailureKind.Unreachable,
        _ => ConnectFailureKind.Other,
    };

    internal static string Describe(ConnectFailureKind kind, string host, int port, bool mac) => kind switch
    {
        ConnectFailureKind.Refused =>
            $"{host}:{port} refused the connection: the device is on, but the service on port {port} is not running or is disabled.",
        ConnectFailureKind.Timeout =>
            $"{host}:{port} did not answer: check the IP address, the network cable, and that this computer is on the robot's subnet.",
        ConnectFailureKind.BlockedByFirewall =>
            $"Windows blocked the connection to {host}:{port}: a firewall rule stops this program from reaching that address.",
        // macOS 15 and later report "no route" when the user has not allowed local network access (Apple TN3179).
        ConnectFailureKind.Unreachable when mac =>
            $"No route to {host}: allow Rhino in System Settings > Privacy & Security > Local Network; if it is allowed, " +
            "check the network adapter, the subnet and any VPN.",
        ConnectFailureKind.Unreachable =>
            $"No route to {host}: the network adapter is down, the subnet is wrong, or a VPN takes the traffic.",
        _ => $"Cannot connect to {host}:{port}.",
    };

    /// <summary>Connects with a timeout and turns every failure into a <see cref="ConnectFailureException"/>.
    /// The returned client has NoDelay set. Windows retries a refused SYN and reports "refused" only after about
    /// 2 s (measured 2.09 s), so use a timeout of at least 3 s or a refusal is reported as a timeout.</summary>
    public static TcpClient Connect(string host, int port, TimeSpan timeout, CancellationToken cancel = default)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout);
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return client;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            client.Dispose();
            throw new ConnectFailureException(ConnectFailureKind.Timeout, host, port);
        }
        catch (SocketException e)
        {
            client.Dispose();
            throw new ConnectFailureException(Classify(e), host, port, e);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
