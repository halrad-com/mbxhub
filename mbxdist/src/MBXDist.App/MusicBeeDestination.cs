using System.ComponentModel;
using System.Diagnostics;
using MBXDist.Core.Model;

namespace MBXDist.App;

// Discovery is advisory. A match in a backup or staging folder never grants permission to replace it.
internal sealed class MusicBeeDestination
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal sealed record Copy(string Folder, string Version, DateTime Modified);
    private readonly Dictionary<string, List<Copy>> _copies = new();
    public List<string> Libraries { get; } = new();
    public string? SuggestedLibrary { get; private set; }
    public string? SuggestedTrueDat { get; private set; }
    public bool Incomplete { get; private set; }
    public IEnumerable<string> Duplicates => _copies.Where(x => x.Value.Count > 1).Select(x => x.Key);
    public IReadOnlyList<Copy> Copies(string id) => _copies.TryGetValue(id, out var found) ? found : [];

    public static string Resolve(string selected)
    {
        if (!Path.IsPathFullyQualified(selected)) throw new InvalidDataException("Choose an absolute destination.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        if (Paths.Equals(Path.GetFileName(root), "Plugins")) return root;
        var child = Path.Combine(root, "Plugins");
        if (Directory.Exists(child)) return FeedValidation.UnderRoot(root, "Plugins");
        if (File.Exists(Path.Combine(root, "MusicBee.exe")))
            throw new DirectoryNotFoundException($"MusicBee was found, but its Plugins folder is missing. Check {child}.");
        // An explicitly chosen standalone directory is also valid for disposable trials.
        return root;
    }

    public static string[] Running()
    {
        var folders = new HashSet<string>(Paths);
        try
        {
            foreach (var process in Process.GetProcessesByName("MusicBee"))
            {
                using (process)
                {
                    try
                    {
                        if (process.MainModule?.FileName is not { } exe || !Paths.Equals(Path.GetFileName(exe), "MusicBee.exe")
                            || Path.GetDirectoryName(exe) is not { } root) continue;
                        var path = FeedValidation.UnderRoot(root, "Plugins");
                        if (Directory.Exists(path)) folders.Add(path);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException
                        or IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        Trace.TraceInformation("Skipping an unavailable MusicBee process. {0}", ex.Message);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("MusicBee discovery failed. {0}", ex.Message);
        }
        Trace.TraceInformation("Found {0} running MusicBee installation(s).", folders.Count);
        return folders.Order(Paths).ToArray();
    }

    public static bool IsInstallation(string plugins)
    {
        if (string.IsNullOrEmpty(plugins) || !Directory.Exists(plugins)) return false;
        var root = ComponentFolders.MusicBeeRoot(plugins);
        return !Paths.Equals(root, Path.TrimEndingDirectorySeparator(plugins)) &&
            File.Exists(Path.Combine(root, "MusicBee.exe"));
    }

    // Portable copies are located by process path or an explicit folder choice.
    // Never guess between multiple installations.
    public static string? StandardInstallation()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        };
        var found = roots.Where(Path.IsPathFullyQualified)
            .Select(root => Path.Combine(root, "MusicBee", "Plugins"))
            .Distinct(Paths).Where(IsInstallation).ToArray();
        Trace.TraceInformation("Found {0} standard MusicBee installation(s).", found.Length);
        return found.Length == 1 ? found[0] : null;
    }

    public static MusicBeeDestination Scan(string plugins, ComponentFolders folders, CancellationToken token)
    {
        var result = new MusicBeeDestination();
        if (plugins.Length == 0 || !Directory.Exists(plugins)) return result;
        var root = ComponentFolders.MusicBeeRoot(plugins);
        var visited = new HashSet<string>(Paths);
        var filenames = SourceComponent.FolderIds.ToDictionary(SourceComponent.FileNameFor, id => id, Paths);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        const int limit = 512;
        var queue = new Queue<(string Folder, int Depth)>();

        void Inspect(string directory, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(directory) || !Directory.Exists(directory)) return;
            try
            {
                FeedValidation.UnderRoot(directory, "mb_MBXHub.dll");
                bool library = false;
                foreach (var path in Directory.EnumerateFiles(directory, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    if (Paths.Equals(name, "MusicBeeLibrarySettings.ini") || Paths.Equals(name, "MusicBeeLibrary.mbl"))
                        library = true;
                    if (!filenames.TryGetValue(name, out var id)) continue;
                    string version;
                    try { version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "Version unavailable"; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        Trace.TraceInformation("Cannot read {0} metadata. {1}", name, ex.Message);
                        version = "Version unavailable";
                    }
                    if (string.IsNullOrWhiteSpace(version)) version = "Version unavailable";
                    if (!result._copies.TryGetValue(id, out var list)) result._copies[id] = list = new();
                    list.Add(new(directory, version, File.GetLastWriteTime(path)));
                }
                if (library && depth == 1) result.Libraries.Add(directory);
                if (depth < 0 || depth >= 3 || Path.GetPathRoot(directory) == directory) return;
                foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
                {
                    if (visited.Count + queue.Count >= limit) { result.Incomplete = true; break; }
                    queue.Enqueue((child, depth + 1));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                result.Incomplete = true;
                Trace.TraceWarning("Skipped a destination folder during discovery. {0}", ex.Message);
            }
        }

        queue.Enqueue((root, 0));
        while (queue.TryDequeue(out var entry)) Inspect(entry.Folder, entry.Depth);
        // Include explicitly selected locations even when they are outside the installation.
        foreach (var id in SourceComponent.FolderIds) Inspect(folders.For(plugins, id), -1);
        // Portable MusicBee can keep TrueDat outside its libraries. Do not infer a target from a backup.
        var appData = Path.Combine(root, "AppData", "TrueDat");
        Inspect(appData, -1);
        result.Libraries.Sort(Paths);
        var layout = folders.Layout ?? InstallManifest.Default;
        var tools = layout.Roles.Where(id => !layout.PeerRoles.Contains(id) && !layout.Helpers.Contains(id)).ToArray();
        var withTools = new List<string>();
        foreach (var library in result.Libraries)
        {
            foreach (var id in tools)
            {
                var directory = layout.DefaultFolder(plugins, library, id);
                Inspect(directory, -1);
                if (result.Copies(id).Any(copy => Paths.Equals(copy.Folder, directory)) && !withTools.Contains(library))
                    withTools.Add(library);
            }
        }
        if (!result.Incomplete && result.Copies("truedat") is [var only] && Paths.Equals(only.Folder, appData))
            result.SuggestedTrueDat = only.Folder;
        result.SuggestedLibrary = result.Libraries.Count == 1 ? result.Libraries[0]
            : withTools.Count == 1 ? withTools[0] : null;
        Trace.TraceInformation("Scanned {0} folders. Found {1} libraries and {2} duplicate filenames.",
            visited.Count, result.Libraries.Count, result.Duplicates.Count());
        return result;
    }
}
