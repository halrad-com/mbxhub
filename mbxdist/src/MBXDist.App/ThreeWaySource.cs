using System.Security.Cryptography;
using System.Text.Json;
using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;

namespace MBXDist.App;

// An approved comparison has one snapshot and one recovery journal. A role
// always reads from the source that supplied the reviewed file identity.
internal sealed class ThreeWaySource : IReplicationSource
{
    public FolderSource? Package { get; }
    public LiveChannelSource? Online { get; }
    public ReleaseChannel? Channel { get; }
    public SourceInventory Inventory { get; }
    private readonly HashSet<string> _packageRoles;
    private readonly string? _packageSnapshot;

    public ThreeWaySource(FolderSource? package, SourceInventory? bundled, LiveChannelSource? online,
        ReleaseChannel? channel, IReadOnlyList<Selection> selected)
    {
        _packageRoles = selected.Where(item => item.Packaged).Select(item => item.File.Id).ToHashSet();
        Package = _packageRoles.Count == 0 ? null : package;
        _packageSnapshot = Package is null ? null : bundled?.SnapshotId;
        Online = selected.All(item => item.Packaged) ? null : online;
        Channel = channel;
        foreach (var item in selected)
        {
            var origin = item.Packaged ? bundled : Online?.Inventory;
            if (origin is null || !origin.Components.Contains(item.File) || item.Packaged && Package is null)
                throw new InvalidDataException($"Review the source of {item.File.FileName} again.");
        }

        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            package = _packageSnapshot, online = Online?.Inventory.SnapshotId, channel, selected
        }));
        var name = Package is null ? Online?.Inventory.Name ?? "Online"
            : Online is null ? Package.Root : $"{Package.Root} and {Online.Inventory.Name}";
        Inventory = new SourceInventory("comparison", name, Convert.ToHexStringLower(digest),
            selected.Select(item => item.File).ToArray());
        Inventory.ValidateComparison(_packageRoles.ToArray());
    }

    public bool FromPackage(string id) => _packageRoles.Contains(id);
    public DateTime? ModifiedUtc(string id) => FromPackage(id) ? Package!.ModifiedUtc(id) : Online?.ModifiedUtc(id);

    public Task<SourceInventory> ReadInventoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var id in _packageRoles)
        {
            var path = Package!.PathFor(id);
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) != Package.ModifiedUtc(id))
                throw new IOException($"The package changed. Review {SourceComponent.FileNameFor(id)} again.");
        }
        return Task.FromResult(Inventory);
    }

    public Task StageAsync(string componentId, string snapshotId, string destination, CancellationToken ct)
    {
        if (snapshotId != Inventory.SnapshotId || !Inventory.Components.Any(c => c.Id == componentId))
            throw new InvalidDataException("The selected update changed. Review the files again.");
        return FromPackage(componentId)
            ? Package!.StageAsync(componentId, _packageSnapshot!, destination, ct)
            : Online!.StageAsync(componentId, Online.Inventory.SnapshotId, destination, ct);
    }

    internal sealed record Selection(SourceComponent File, bool Packaged);

    // Keep the installed copy when neither candidate is demonstrably newer.
    // When both would work, avoid a transfer for identical content.
    internal static Selection? Choose(SourceComponent? installed, DateTime? installedTime,
        SourceComponent? packaged, DateTime? packageTime, SourceComponent? online, DateTime? onlineTime)
    {
        bool Eligible(SourceComponent? file, DateTime? time) =>
            file is not null && BuildComparison.Compare(installed, file, installedTime, time)
                is BuildChange.Newer or BuildChange.Absent;

        if (!Eligible(packaged, packageTime))
            return Eligible(online, onlineTime) ? new(online!, false) : null;
        if (!Eligible(online, onlineTime)) return new(packaged!, true);
        var change = BuildComparison.Compare(packaged, online, packageTime, onlineTime);
        return change == BuildChange.Newer ? new(online!, false) : new(packaged!, true);
    }
}
