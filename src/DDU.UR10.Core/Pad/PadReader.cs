using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DDU.UR10.Core.Time;
using Microsoft.Win32.SafeHandles;

namespace DDU.UR10.Core.Pad;

public enum PadReaderStatus { Stopped, Searching, Reading, Faulted }

/// <summary>Report statistics over the last completed one-second window, plus counters since the pad was bound.</summary>
public readonly record struct PadStats(double RateHz, double MaxGapMs, long Accepted, long Repeated, long Rejected, double AgeMs);

/// <summary>
/// Raw-HID DualSense reader (DESIGN.md section 6). Its own thread drains the system's report queue and keeps only the newest
/// valid report, stamped with <see cref="MonoClock"/> on arrival. The device is opened for reading only: no output or
/// feature report is ever sent, so the Bluetooth report mode is never changed.
/// One pad is bound per reader: after it disconnects, only the same device path is accepted again, until
/// <see cref="Rebind"/> is called. USB is preferred over Bluetooth when binding.
/// A report that repeats the previous sensor timestamp (USB and Bluetooth full mode) is not fresh and is not accepted.
/// </summary>
public sealed class PadReader : IPadSource
{
    readonly object gate = new();
    CancellationTokenSource? cancel;
    Thread? thread;
    volatile PadState? latest;
    volatile PadReaderStatus status = PadReaderStatus.Stopped;
    volatile string? lastError;
    volatile PadDeviceInfo? device;
    volatile string? boundPath;

    long accepted, repeated, rejected, lastArrival;
    long windowStart, windowCount, windowMaxGap;
    volatile StatsSnapshot stats = new(0, 0);
    uint? lastSensorTime;

    sealed record StatsSnapshot(double RateHz, double MaxGapMs);

    public PadState? Latest => latest;
    public PadReaderStatus Status => status;
    public string? LastError => lastError;
    public PadDeviceInfo? Device => device;

    /// <summary>Called on the reader thread for every accepted report. Keep handlers short; exceptions are swallowed.</summary>
    public event Action<PadState>? StateReceived;

    public PadStats Stats
    {
        get
        {
            var s = stats;
            long last = Interlocked.Read(ref lastArrival);
            double age = last == 0 ? double.PositiveInfinity : MonoClock.ToSeconds(MonoClock.Now - last) * 1000;
            return new PadStats(s.RateHz, s.MaxGapMs, Interlocked.Read(ref accepted), Interlocked.Read(ref repeated),
                Interlocked.Read(ref rejected), age);
        }
    }

    /// <summary>Seconds since the newest accepted report (infinity before the first one).</summary>
    public double AgeSeconds => Stats.AgeMs / 1000;

    public void Start()
    {
        lock (gate)
        {
            if (thread is not null) return;
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            thread = new Thread(() => Run(token))
            {
                IsBackground = true,
                Name = "DDU UR10 pad reader",
                Priority = ThreadPriority.AboveNormal,
            };
            status = PadReaderStatus.Searching;
            thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (gate)
        {
            t = thread;
            if (t is null) return;
            cancel?.Cancel();
            thread = null;
        }
        t.Join(TimeSpan.FromSeconds(2));
        cancel?.Dispose();
        cancel = null;
        status = PadReaderStatus.Stopped;
    }

    /// <summary>Forget the bound pad; the next pad found (USB first) is bound.</summary>
    public void Rebind() => boundPath = null;

    public void Dispose() => Stop();

    void Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                status = PadReaderStatus.Searching;
                var candidates = PadDevices.Find();
                var pick = boundPath is null
                    ? candidates.FirstOrDefault()
                    : candidates.FirstOrDefault(d => string.Equals(d.Path, boundPath, StringComparison.OrdinalIgnoreCase));
                if (pick is null)
                {
                    latest = null;
                    lastError = boundPath is null
                        ? "No DualSense found. Use a data cable (not a charge-only one), or pair it over Bluetooth."
                        : candidates.Count > 0
                            ? "A different controller is connected. Rebind to use it."
                            : "The controller disconnected. Reconnect the same controller.";
                    token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                    continue;
                }
                boundPath = pick.Path;
                device = pick;
                ReadDevice(pick, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                latest = null;
                lastError = e.Message;
                status = PadReaderStatus.Faulted;
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // stopping
            }
        }
    }

    void ReadDevice(PadDeviceInfo info, CancellationToken token)
    {
        try
        {
            if (OperatingSystem.IsWindows()) ReadWindows(info, token);
            else if (OperatingSystem.IsMacOS())
                MacHid.Read(info.Path, info.ToString(), info.InputReportLength, Started, r => Accept(r.Span, info.Transport, MonoClock.Now), token);
        }
        finally { latest = null; }
    }

    void Started()
    {
        ResetStats();
        status = PadReaderStatus.Reading;
        lastError = null;
    }

    [SupportedOSPlatform("windows")]
    void ReadWindows(PadDeviceInfo info, CancellationToken token)
    {
        using SafeFileHandle h = HidNative.CreateFileW(info.Path, HidNative.GenericRead,
            HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting,
            HidNative.FileFlagOverlapped, IntPtr.Zero);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open the {info}");
        HidNative.HidD_FlushQueue(h);   // drop reports queued before we started

        int length = Math.Max(info.InputReportLength, 10);
        using var signal = new ManualResetEvent(false);
        IntPtr buffer = Marshal.AllocHGlobal(length);
        IntPtr overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        var managed = new byte[length];
        bool pending = false;
        try
        {
            Started();
            while (!token.IsCancellationRequested)
            {
                Marshal.StructureToPtr(new NativeOverlapped { EventHandle = signal.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);
                signal.Reset();
                if (!HidNative.ReadFile(h, buffer, length, IntPtr.Zero, overlapped))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != HidNative.ErrorIoPending) throw new Win32Exception(error, $"The {info} stopped responding");
                }
                pending = true;
                while (!signal.WaitOne(100))
                {
                    if (token.IsCancellationRequested) return;   // finally cancels the pending read
                }
                pending = false;
                if (!HidNative.GetOverlappedResult(h, overlapped, out int read, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"The {info} disconnected");
                long arrival = MonoClock.Now;
                Marshal.Copy(buffer, managed, 0, read);
                Accept(managed.AsSpan(0, read), info.Transport, arrival);
            }
        }
        finally
        {
            if (pending)
            {
                HidNative.CancelIoEx(h, overlapped);
                HidNative.GetOverlappedResult(h, overlapped, out _, true);   // the buffers must outlive the read
            }
            Marshal.FreeHGlobal(overlapped);
            Marshal.FreeHGlobal(buffer);
        }
    }

    void Accept(ReadOnlySpan<byte> report, PadTransport transport, long arrival)
    {
        if (!DualSenseReport.TryParse(report, transport, arrival, out var state, out _))
        {
            Interlocked.Increment(ref rejected);
            return;
        }
        if (state!.SensorTime is uint sensor)
        {
            if (lastSensorTime == sensor)
            {
                Interlocked.Increment(ref repeated);   // same device data again: not fresh
                return;
            }
            lastSensorTime = sensor;
        }
        latest = state;
        Interlocked.Increment(ref accepted);
        CountReport(arrival);
        var handlers = StateReceived;
        if (handlers is not null)
        {
            try { handlers(state); } catch { /* a handler must never stop the reader */ }
        }
    }

    void ResetStats()
    {
        Interlocked.Exchange(ref accepted, 0);
        Interlocked.Exchange(ref repeated, 0);
        Interlocked.Exchange(ref rejected, 0);
        Interlocked.Exchange(ref lastArrival, 0);
        lastSensorTime = null;
        windowStart = MonoClock.Now;
        windowCount = 0;
        windowMaxGap = 0;
        stats = new StatsSnapshot(0, 0);
    }

    void CountReport(long arrival)
    {
        long previous = Interlocked.Exchange(ref lastArrival, arrival);
        if (previous != 0) windowMaxGap = Math.Max(windowMaxGap, arrival - previous);
        windowCount++;
        double elapsed = MonoClock.ToSeconds(arrival - windowStart);
        if (elapsed >= 1.0)
        {
            stats = new StatsSnapshot(windowCount / elapsed, MonoClock.ToSeconds(windowMaxGap) * 1000);
            windowStart = arrival;
            windowCount = 0;
            windowMaxGap = 0;
        }
    }
}
