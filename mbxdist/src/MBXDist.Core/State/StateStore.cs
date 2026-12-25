using System.Text.Json;
using MBXDist.Core.Model;
namespace MBXDist.Core.State;

public sealed class StateStore
{
    private readonly string _path;
    public StateStore(string path) => _path = Path.GetFullPath(path);
    public LocalState Load()
    {
        if (!File.Exists(_path) && !File.Exists(_path + ".bak")) return new LocalState();
        try { return Read(_path); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException)
        {
            if (!File.Exists(_path + ".bak")) throw new InvalidDataException("state is unreadable and no backup exists", ex);
            return Read(_path + ".bak");
        }
    }
    private static LocalState Read(string path)
    {
        var state = JsonSerializer.Deserialize<LocalState>(File.ReadAllText(path), FeedJson.Options)
            ?? throw new InvalidDataException("state is null");
        if (state.SchemaVersion != 1 || !Enum.IsDefined(state.Channel)
            || state.PendingChannel is { } pendingChannel && !Enum.IsDefined(pendingChannel)
            || state.LiveChannel is { } liveChannel && !Enum.IsDefined(liveChannel)
            || state.Packages is null || state.TargetRoots is null || state.InProgress is null)
            throw new InvalidDataException("unsupported or malformed state");
        if (state.BeforePending is { } previous)
        {
            if (state.Replication?.Pending != true || previous.Pending)
                throw new InvalidDataException("Invalid installation saved before an update.");
            Validate(previous);
        }
        if (state.Replication is { } current) Validate(current);
        return state;

        void Validate(ReplicationState local)
        {
            static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
            var roles = local.Folder is null && !local.LiveTrueDat ? SourceComponent.Ids : SourceComponent.FolderIds;
            if (local.Folders is null) throw new InvalidDataException("Missing component destinations.");
            local.Folders.Validate();
            // The saved subscription remains active until the complete online switch succeeds.
            bool changingChannel = local.Pending && state.PendingSwitch && state.PendingChannel is null
                && local.PackageRoles is { Count: 0 } && !local.LiveTrueDat && local.Folder is null;
            if (local.TrueDatProof is not null && !local.LiveTrueDat
                || local.LiveChannel is { } channel && (!Enum.IsDefined(channel)
                    || state.LiveChannel is { } saved && channel != saved && !changingChannel))
                throw new InvalidDataException("Invalid online installation record.");
            if (local.PackageRoles is { } rolesFromPackage)
            {
                if (local.HubId is not null || local.HubAddress is not null
                    || (local.Folder is null) != (rolesFromPackage.Count == 0))
                    throw new InvalidDataException("Invalid package source in the saved comparison.");
            }
            else if (local.LiveChannel is not null || local.LiveTrueDat)
            {
                if (local.Folder is not null || local.HubId is not null || local.HubAddress is not null
                    || local.LiveTrueDat != local.TrueDat || local.DiffyCat)
                    throw new InvalidDataException("Invalid online installation record.");
            }
            else if ((local.HubId is null) == (local.Folder is null)
                || local.HubId is not null && string.IsNullOrWhiteSpace(local.HubId))
                throw new InvalidDataException("Expected one folder or Hub source.");
            if (local.Folder is not null && !Path.IsPathFullyQualified(local.Folder)
                || !Path.IsPathFullyQualified(local.Destination ?? "")
                || !state.TargetRoots.TryGetValue("musicbee-plugins", out var root)
                || !string.Equals(root, local.Destination, StringComparison.OrdinalIgnoreCase)
                || !Hash(local.SnapshotId) || local.Previous is null
                || local.Components is not { Count: >= 1 } || local.Components.Count > roles.Count
                || local.Components.Any(c => c is null || !roles.Contains(c.Id)
                    || c.Size <= 0 || !Hash(c.Sha256) || string.IsNullOrWhiteSpace(c.Version)
                    || string.IsNullOrWhiteSpace(c.ProductVersion)
                    || !local.Previous.TryGetValue(c.Id, out var old) || old is not null && !Hash(old))
                || local.Components.Select(c => c.Id).Distinct().Count() != local.Components.Count
                || local.TrueDat != local.Components.Any(c => SourceComponent.IsTrueDat(c.Id))
                || local.PackageRoles is null && local.LiveTrueDat && local.LiveChannel is null
                    && local.Components.Any(c => !SourceComponent.IsTrueDat(c.Id))
                || local.DiffyCat != local.Components.Any(c => c.Id == "diffycat")
                || local.Waiting is { } waiting && (!local.Pending || waiting.Count == 0
                    || waiting.Distinct().Count() != waiting.Count || waiting.Any(id => !local.Components.Any(c => c.Id == id)))
                || local.Kept is null
                || local.Kept.Any(k => k?.File is not { } f || !SourceComponent.FolderIds.Contains(f.Id) || !Hash(f.Sha256)
                    || f.Size <= 0 || string.IsNullOrWhiteSpace(f.Version) || string.IsNullOrWhiteSpace(f.ProductVersion)
                    || k.TrueDatProof is not null && (k.SourceFolder is not null || k.SourceHubId is not null || !SourceComponent.IsTrueDat(f.Id))
                    || k.SourceFolder is not null && (!Path.IsPathFullyQualified(k.SourceFolder) || k.SourceHubId is not null)
                    || k.SourceHubId is not null && (!SourceComponent.Ids.Contains(f.Id) || string.IsNullOrWhiteSpace(k.SourceHubId))
                    || !Path.IsPathFullyQualified(k.Folder ?? "") || local.Components.Any(c => c.Id == f.Id))
                || local.Kept.Select(k => k.File.Id).Distinct().Count() != local.Kept.Count)
                throw new InvalidDataException("Invalid replication record.");
            // A pending record retains the complete reviewed set, even if one file is waiting.
            if (local.PackageRoles is { } selected)
            {
                new SourceInventory("comparison", local.Name, local.SnapshotId, local.Components)
                    .ValidateComparison(selected, requirePair: local.Pending);
                if (local.LiveTrueDat != local.Components.Any(c => SourceComponent.IsTrueDat(c.Id) && local.FromOnline(c.Id))
                    || local.LiveChannel is not null && !local.Components.Any(c => c.Id is "hub" or "shell"))
                    throw new InvalidDataException("Invalid online selection in the saved comparison.");
            }
            else if ((local.LiveChannel is not null || local.LiveTrueDat) && local.Pending)
                new SourceInventory("online", local.Name, local.SnapshotId, local.Components)
                    .ValidateLive(local.LiveChannel is not null, local.LiveTrueDat);
        }
    }
    public IDisposable AcquireLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("another MBXDist operation is using this config", ex); }
    }
    public void Save(LocalState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(file, state, FeedJson.Options); file.Flush(true); }
            if (File.Exists(_path))
            {
                bool valid = true;
                try { Read(_path); } catch (Exception ex) when (ex is JsonException or InvalidDataException) { valid = false; }
                File.Replace(temp, _path, valid ? _path + ".bak" : null);
            }
            else File.Move(temp, _path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static string EnsureClientId(LocalState state)
    {
        if (string.IsNullOrWhiteSpace(state.ClientId)) state.ClientId = Guid.NewGuid().ToString("D");
        return state.ClientId;
    }
}
