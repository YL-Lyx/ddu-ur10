using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Robot;

/// <summary>What our program last wrote to its output registers, and when the control link read it.</summary>
public sealed record UrProgramFeedback(int Heartbeat, int Session, UrProgramState State, UrHaltReason Reason, long Arrival);

/// <summary>
/// The RTDE connection that carries commands: an input recipe on our register block (claimed for as long as the
/// connection is open) and a small output recipe with the program's four feedback registers, read on its own thread.
/// Separate from the always-on read-only <see cref="RtdeReader"/>; <see cref="UrController"/> writes one input package
/// per packet the reader receives, from the reader thread.
/// </summary>
sealed class ControlLink
{
    const double Frequency = 125;

    readonly RtdeConnection connection;
    readonly RtdeRecipe outputs;
    readonly RtdeInputRecipe inputs;
    readonly Action onPacket;
    readonly Thread thread;
    readonly object closeGate = new();
    volatile UrProgramFeedback? feedback;
    volatile string? error;
    volatile bool closing;     // no more sends, errors are expected
    volatile bool stopDrain;   // the link thread ends
    long heartbeatChangedAt;
    int heartbeatChanges;

    ControlLink(RtdeConnection connection, RegisterBlock block, RtdeRecipe outputs, RtdeInputRecipe inputs, Action onPacket)
    {
        this.connection = connection;
        Block = block;
        this.outputs = outputs;
        this.inputs = inputs;
        this.onPacket = onPacket;
        heartbeatChangedAt = MonoClock.Now;
        thread = new Thread(Drain) { IsBackground = true, Name = "DDU UR10 RTDE control link", Priority = ThreadPriority.AboveNormal };
    }

    public RegisterBlock Block { get; }
    public UrProgramFeedback? Feedback => feedback;
    public string? Error => error;
    public bool IsClosed => closing;

    /// <summary>MonoClock time of the last heartbeat change (or of opening).</summary>
    public long HeartbeatChangedAt => Interlocked.Read(ref heartbeatChangedAt);

    public int HeartbeatChanges => Volatile.Read(ref heartbeatChanges);

    /// <summary>
    /// Opens the connection, sets up outputs and inputs and starts streaming. Throws <see cref="RtdeRecipeException"/>
    /// when a register is IN_USE (another client took it since the survey) and IOException on network errors.
    /// <paramref name="onPacket"/> runs on the link thread after every feedback packet and after a failure.
    /// </summary>
    public static ControlLink Open(string host, int port, RegisterBlock block, Action onPacket)
    {
        var c = RtdeConnection.Open(host, port, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));
        try
        {
            var outputs = c.SetupOutputs(block.OutputNames, Frequency);
            var inputs = c.SetupInputs(block.InputNames);
            c.StartStreaming();
            var link = new ControlLink(c, block, outputs, inputs, onPacket);
            link.thread.Start();
            return link;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    /// <summary>Writes one input package (values in <see cref="RegisterBlock.InputNames"/> order). Throws
    /// IOException after recording it in <see cref="Error"/>.</summary>
    public void Send(ReadOnlySpan<double> values)
    {
        if (closing) return;
        try
        {
            connection.SendInputs(inputs, values);
        }
        catch (Exception e)
        {
            if (closing) return;
            error ??= e.Message;
            throw new IOException(e.Message, e);
        }
    }

    void Drain()
    {
        var row = new double[outputs.Width];
        try
        {
            while (!stopDrain)
            {
                connection.ReadData(outputs, row);
                long now = MonoClock.Now;
                int heartbeat = (int)row[RegisterBlock.Heartbeat];
                var previous = feedback;
                if (previous is null || previous.Heartbeat != heartbeat)
                {
                    Interlocked.Exchange(ref heartbeatChangedAt, now);
                    if (previous is not null) Interlocked.Increment(ref heartbeatChanges);
                }
                feedback = new UrProgramFeedback(heartbeat, (int)row[RegisterBlock.SessionEcho],
                    (UrProgramState)(int)row[RegisterBlock.State], (UrHaltReason)(int)row[RegisterBlock.HaltReason], now);
                Notify();
            }
        }
        catch (Exception e)
        {
            if (closing) return;
            error ??= $"control link: {e.Message}";
            Notify();
        }
    }

    void Notify()
    {
        try { onPacket(); } catch { /* supervision must never stop the link thread */ }
    }

    /// <summary>
    /// Closes the link; idempotent, never throws. With <paramref name="zero"/> it first writes an all-zero package
    /// (velocities, counter, session, token, command), pauses streaming and keeps reading for a moment, so the
    /// controller has taken the zeros before the socket closes (closing with unread data resets the connection).
    /// </summary>
    public void Close(bool zero)
    {
        lock (closeGate)
        {
            if (closing) return;
            closing = true;
        }
        try
        {
            if (zero)
            {
                Span<double> zeros = stackalloc double[RegisterBlock.DoubleCount + RegisterBlock.IntCount];
                connection.SendInputs(inputs, zeros);
                connection.PauseStreaming();
                if (Thread.CurrentThread != thread) Thread.Sleep(50);   // the link thread keeps draining meanwhile
            }
        }
        catch
        {
            // best effort: the connection may already be gone
        }
        stopDrain = true;
        try { connection.Dispose(); } catch { }
        if (Thread.CurrentThread != thread) thread.Join(TimeSpan.FromSeconds(2));
    }
}
