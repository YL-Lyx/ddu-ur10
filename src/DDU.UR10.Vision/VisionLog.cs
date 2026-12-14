using System.Globalization;

namespace DDU.UR10.Vision;

/// <summary>
/// Appends camera hub messages to %LOCALAPPDATA%\DDU_UR10\logs\camera.log (kept below 1 MB, one old file kept),
/// so users can send it to us. Never throws.
/// </summary>
public static class VisionLog
{
    static readonly object Gate = new();
    const long MaxBytes = 1024 * 1024;

    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "logs", "camera.log");

    /// <summary>The last messages, newest last, for showing in the UI.</summary>
    public static IReadOnlyList<string> Recent
    {
        get { lock (Gate) return RecentLines.ToArray(); }
    }

    static readonly Queue<string> RecentLines = new();

    public static void Write(string message)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd ", CultureInfo.InvariantCulture) + message;
        lock (Gate)
        {
            RecentLines.Enqueue(line);
            while (RecentLines.Count > 50) RecentLines.Dequeue();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch (Exception)
            {
                // logging must never break the hub
            }
        }
    }
}
