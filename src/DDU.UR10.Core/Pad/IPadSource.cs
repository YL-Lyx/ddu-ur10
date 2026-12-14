namespace DDU.UR10.Core.Pad;

/// <summary>Where the teleop gets the controller from: <see cref="PadReader"/>, or a fake in tests.</summary>
public interface IPadSource : IDisposable
{
    /// <summary>The newest accepted report (its T is the arrival time), or null before the first one.</summary>
    PadState? Latest { get; }

    PadReaderStatus Status { get; }

    string? LastError { get; }

    PadDeviceInfo? Device { get; }

    PadStats Stats { get; }

    void Start();

    /// <summary>Forget the bound pad; the next pad found (USB first) is bound.</summary>
    void Rebind();
}
