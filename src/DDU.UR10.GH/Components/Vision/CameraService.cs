using DDU.UR10.Vision;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// One camera hub per Rhino, shared by every Phone Camera component, so a copied component never opens a second
/// listener. The hub starts with the first user and stops when the last one leaves or Rhino closes.
/// </summary>
internal static class CameraService
{
    static readonly object Gate = new();
    static readonly HashSet<object> Users = [];
    static CameraHub? hub;
    static IDisposable? lifetime;
    static bool localApiWanted;
    static FirewallState? firewall;
    static int firewallChecks;

    /// <summary>Keys, certificate and paired phones: machine-specific, never roaming (DESIGN.md section 7).</summary>
    public static string StateDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "vision", "hub");

    /// <summary>Raised on a background thread when the firewall check finishes.</summary>
    public static event Action? FirewallChecked;

    public static CameraHub? Current
    {
        get { lock (Gate) return hub; }
    }

    public static FirewallState? Firewall
    {
        get { lock (Gate) return firewall; }
    }

    public static bool LocalApiWanted
    {
        get { lock (Gate) return localApiWanted; }
    }

    public static CameraHub Acquire(object user)
    {
        lock (Gate)
        {
            Users.Add(user);
            if (hub is not null) return hub;
            var h = new CameraHub(new CameraHubOptions { StateDirectory = StateDirectory, Log = VisionLog.Write });
            h.Start();
            if (localApiWanted) h.StartLocalApi();
            hub = h;
            lifetime ??= PluginLifetime.Register(new Shutdown());
            CheckFirewall();
            return h;
        }
    }

    public static void Release(object user)
    {
        CameraHub? stopping;
        lock (Gate)
        {
            if (!Users.Remove(user) || Users.Count > 0) return;
            stopping = hub;
            hub = null;
        }
        // Dispose waits up to 2 s for the network watcher: keep that off the UI thread.
        if (stopping is not null) Task.Run(stopping.Dispose);
    }

    /// <summary>Turns the local API (127.0.0.1:8791, for look.py and other Python tools) on or off for the shared hub.</summary>
    public static void SetLocalApi(bool on)
    {
        CameraHub? h;
        lock (Gate)
        {
            localApiWanted = on;
            h = hub;
        }
        if (h is null) return;
        if (on) h.StartLocalApi();
        else h.StopLocalApi();
    }

    /// <summary>Runs the read-only firewall check in the background.</summary>
    public static void CheckFirewall()
    {
        int ticket = Interlocked.Increment(ref firewallChecks);
        Task.Run(() =>
        {
            var state = FirewallCheck.Check(Environment.ProcessPath ?? "", CameraHubOptionsDefaults.FirstPort);
            lock (Gate)
            {
                if (ticket != firewallChecks) return;
                firewall = state;
            }
            if (state.Problem is { } p) VisionLog.Write("Firewall: " + p);
            try { FirewallChecked?.Invoke(); }
            catch (Exception e) { VisionLog.Write("FirewallChecked handler failed: " + e.Message); }
        });
    }

    sealed class Shutdown : IDisposable
    {
        public void Dispose()
        {
            CameraHub? h;
            lock (Gate)
            {
                h = hub;
                hub = null;
                Users.Clear();
                lifetime = null;
            }
            h?.Dispose();
        }
    }
}

/// <summary>The phone ports the hub tries, first to last (same as <see cref="CameraHubOptions"/>).</summary>
internal static class CameraHubOptionsDefaults
{
    public const int FirstPort = 8443;
    public const int LastPort = 8450;
}
