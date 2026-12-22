using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MBXDist.Core.Model;

namespace MBXDist.Core.Net;

/// <summary>Read exactly the recognized files in the operator-selected local or UNC directory.</summary>
public sealed class FolderSource : IReplicationSource
{
    private SourceInventory? _inventory;
    public string Root { get; }

    public FolderSource(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("Select an absolute local or UNC folder.", nameof(root));
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    // Only a new folder selection may resolve to a build's publish subfolder.
    // Recovery always uses the exact directory recorded with the installed files.
    public static FolderSource FromSelection(string path)
    {
        var selected = new FolderSource(path);
        if (!Directory.Exists(selected.Root))
            throw new DirectoryNotFoundException("Source folder unavailable. Reconnect the share or choose another source.");

        static bool HasCoreFile(string root) =>
            new[] { "mb_MBXHub.dll", "MBXHub.exe" }.Any(name =>
                File.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name + ".pending")));

        if (HasCoreFile(selected.Root)) return selected;
        var publish = FeedValidation.UnderRoot(selected.Root, "publish");
        if (HasCoreFile(publish)) return new FolderSource(publish);
        throw new InvalidDataException("Choose a source containing mb_MBXHub.dll and MBXHub.exe, directly or in its publish subfolder.");
    }

    // Windows path and PE metadata APIs can block on a network share. Keep them off the window thread.
    public Task<SourceInventory> ReadInventoryAsync(CancellationToken ct) =>
        Task.Run(() => ReadAsync(ct), ct);

    private async Task<SourceInventory> ReadAsync(CancellationToken ct)
    {
        _inventory = null;
        var components = new List<SourceComponent>();
        foreach (var id in SourceComponent.Ids)
        {
            ct.ThrowIfCancellationRequested();
            var path = FeedValidation.UnderRoot(Root, SourceComponent.FileNameFor(id));
            if (File.Exists(path + ".pending"))
                throw new InvalidDataException("The source folder has a pending replacement. Finish that update first.");
            if (!File.Exists(path)) continue;
            await using var file = Open(path);
            if (file.Length is <= 0 or > SourceComponent.MaxBytes)
                throw new InvalidDataException($"Invalid size for {Path.GetFileName(path)}.");
            var info = FileVersionInfo.GetVersionInfo(path);
            var hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
            components.Add(new SourceComponent(id, NumericVersion(info), info.ProductVersion ?? "",
                file.Length, Convert.ToHexStringLower(hash)));
        }

        if (!components.Any(c => c.Id == "hub") || !components.Any(c => c.Id == "shell"))
            throw new InvalidDataException("The source must contain both mb_MBXHub.dll and MBXHub.exe.");

        var idHash = SHA256.HashData(Encoding.UTF8.GetBytes(Root.ToUpperInvariant()));
        var key = "folder-" + Convert.ToHexStringLower(idHash);
        var snapshot = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, components }));
        var result = new SourceInventory(key, Root, Convert.ToHexStringLower(snapshot), components.AsReadOnly());
        result.Validate();
        Trace.TraceInformation("Read {0} components from the selected folder.", components.Count);
        return _inventory = result;
    }

    private static string NumericVersion(FileVersionInfo info) =>
        new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart).ToString();

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var component = SourceInventory.Require(_inventory, componentId, snapshotId);
            var path = FeedValidation.UnderRoot(Root, component.FileName);
            await using var file = Open(path);
            var info = FileVersionInfo.GetVersionInfo(path);
            if (file.Length != component.Size || NumericVersion(info) != component.Version
                || info.ProductVersion != component.ProductVersion || File.Exists(path + ".pending"))
                throw new InvalidDataException("The source build has changed. Review the folder again.");
            await SourceTransfer.CopyAsync(file, destination, component, ct).ConfigureAwait(false);
        }, ct);
}
