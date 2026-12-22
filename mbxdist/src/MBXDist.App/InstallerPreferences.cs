using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MBXDist.Core.Model;

namespace MBXDist.App;

// A browsing choice is never an installation, target mapping or recovery instruction.
internal sealed record InstallerPreferences(bool Peer, string Folder, string? HubId,
    string Destination, bool Cast, bool Go)
{
    public ComponentFolders Folders { get; init; } = new();
    public bool TrueDat { get; init; }
    public bool DiffyCat { get; init; }

    private sealed record Draft(string State, InstallerPreferences Choices);

    internal static string? OwnedDestination(LocalState state) =>
        state.Replication?.Destination ?? (state.Packages.Count != 0 || state.InProgress.Count != 0
            ? state.TargetRoots.GetValueOrDefault("musicbee-plugins") : null);

    internal static string StateKey(LocalState state) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state, FeedJson.Options)));

    private static string Location(string config) =>
        FeedValidation.UnderRoot(Path.GetFullPath(config) + ".work", "selection.json");

    public static InstallerPreferences? Load(string config, LocalState state)
    {
        if (state.Replication?.Pending == true || state.PendingChannel.HasValue || state.InProgress.Count != 0)
            return null;
        try
        {
            var path = Location(config);
            if (!File.Exists(path)) return null;
            var draft = JsonSerializer.Deserialize<Draft>(File.ReadAllBytes(path), FeedJson.Options);
            // Applying a build, switching channels or recovering changes the installation record.
            if (draft?.Choices is not { } choices || draft.State != StateKey(state)) return null;
            if (!ValidPath(choices.Destination) || !ValidPath(choices.Folder) || choices.Folders is null) return null;
            choices.Folders.Validate();
            return choices with { Destination = OwnedDestination(state) ?? choices.Destination };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Ignoring unreadable installer preferences: {0}", ex.Message);
            return null;
        }
    }

    private static bool ValidPath(string? path) => path is "" || path is not null && Path.IsPathFullyQualified(path);

    public void Save(string config, LocalState state)
    {
        var path = Location(config);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Draft(StateKey(state), this), FeedJson.Options));
            File.Move(temp, path, true);
            Trace.TraceInformation("Saved MBXDist {0} selection.", Peer ? "peer" : "folder");
        }
        finally { File.Delete(temp); }
    }
}
