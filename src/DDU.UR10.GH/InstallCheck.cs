using Rhino;

namespace DDU.UR10.GH;

/// <summary>
/// Finds other copies of DDU_UR10.gha when Grasshopper loads the plugin: a Package Manager install next to a manually
/// copied or developer-folder copy (Grasshopper loads only one of them, the other is reported as a conflict) or
/// installs for this user and for all users. Reads folders only; never deletes or moves anything.
/// </summary>
internal static class InstallCheck
{
    internal const string FileName = "DDU_UR10.gha";
    internal const string PackageName = "DDU-UR10";

    /// <summary>The text written to the command line at load, or null when only one copy exists.</summary>
    internal static string? Message { get; private set; }

    /// <summary>Every DDU_UR10.gha in the package folders and the given developer folders, except the loaded one.</summary>
    internal static IReadOnlyList<string> OtherCopies(string? loadedFrom, IEnumerable<string> packageFolders, IEnumerable<string> developerFolders)
    {
        var found = new List<string>();
        foreach (string folder in packageFolders)
            if (Directory.Exists(folder))
                found.AddRange(Directory.EnumerateFiles(folder, FileName, SearchOption.AllDirectories));
        foreach (string folder in developerFolders)
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                found.AddRange(Directory.EnumerateFiles(folder, FileName, SearchOption.TopDirectoryOnly));
        string? self = string.IsNullOrEmpty(loadedFrom) ? null : Path.GetFullPath(loadedFrom);
        return found.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => self is null || !p.Equals(self, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Package Manager folders of this Rhino major: per user and all users.</summary>
    internal static IEnumerable<string> PackageFolders(int rhinoMajor)
    {
        string version = rhinoMajor + ".0";
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "McNeel", "Rhinoceros", "packages", version, PackageName);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "McNeel", "Rhinoceros", "packages", version, PackageName);
    }

    internal static string Describe(string? loadedFrom, IReadOnlyList<string> others) =>
        "DDU UR10: more than one copy of " + FileName + " is installed. Grasshopper loads only one" +
        (string.IsNullOrEmpty(loadedFrom) ? "" : " (this session: " + loadedFrom + ")") + ". Other copies: " +
        string.Join("; ", others) + ". Keep one: uninstall DDU-UR10 in the Package Manager, or remove the folder from " +
        "Grasshopper > File > Special Folders > Developer Settings, then restart Rhino.";

    /// <summary>Runs once at load. Never throws: a failed check must not stop the plugin from loading.</summary>
    internal static void Run()
    {
        try
        {
            string loadedFrom = typeof(InstallCheck).Assembly.Location;
            var others = OtherCopies(loadedFrom, PackageFolders(RhinoApp.ExeVersion), Grasshopper.Folders.CustomAssemblyFolders ?? []);
            if (others.Count == 0) return;
            Message = Describe(loadedFrom, others);
            RhinoApp.WriteLine(Message);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("DDU UR10: install check failed: " + e.Message);
        }
    }
}
