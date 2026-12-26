using MBXDist.Core.Diff;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using FilePick = MBXDist.App.ThreeWaySource.Selection;

namespace MBXDist.App;

internal sealed record DiskFile(SourceComponent? File, DateTime? Modified, string? Problem = null);

internal sealed record OnlineReview(LiveRelease? Release, bool DownloadPair, LiveTrueDat? Tools, FolderSource? Package,
    SourceInventory? Bundled, IReadOnlyList<FilePick> Changes, IReadOnlyDictionary<string, DiskFile> Installed,
    string Destination, ComponentFolders Folders, ReleaseChannel? Channel, bool OtherChannel, string StateKey)
{
    // A companion-only update needs the ZIP, while the Hub pair stays in place.
    public LiveRelease? Download => DownloadPair || Changes.Any(p => !p.Packaged && p.File.Id is ("cast" or "go"))
        ? Release : null;

    internal static (string Action, FilePick? Pick) CompareCompanion(DiskFile installed,
        SourceComponent? packaged, DateTime? packageTime, SourceComponent? web, DateTime? webTime)
    {
        if (installed.Problem is not null) return (installed.Problem, null);
        var local = installed.File;
        // A newer timestamp alone cannot establish which copy of the same build to trust.
        bool mismatch = local is not null && web is not null && local.ProductVersion == web.ProductVersion
            && local.Sha256 != web.Sha256;
        if (mismatch && packaged?.ProductVersion == local?.ProductVersion) packaged = null;
        var pick = ThreeWaySource.Choose(local, installed.Modified, packaged, packageTime, mismatch ? null : web, webTime);
        if (pick is not null) return (pick.Packaged ? "Copy from package" : "Download", pick);
        if (mismatch) return ("Hash mismatch", null);
        if (local is null) return ("Not installed", null);
        if (web is null) return (local == packaged ? "Up to date" : "Keep installed file", null);
        return (BuildComparison.Compare(local, web, installed.Modified, webTime) switch
        {
            BuildChange.Identical => "Up to date",
            BuildChange.Older => "Installed version is newer",
            BuildChange.Conflict => "Conflicting build",
            _ => "Keep installed file"
        }, null);
    }

    public ThreeWaySource Resolve(LiveChannelSource? online, bool switching = false)
    {
        if (Download != online?.Release)
            throw new InvalidDataException("Review the selected channel again.");
        var selected = Changes.ToList();
        if (DownloadPair)
        {
            if (online?.Release is not { } release) throw new InvalidDataException("The Hub bundle is missing.");
            var layout = Folders.Layout ?? InstallManifest.Default;
            foreach (var id in layout.PeerRoles)
            {
                var installed = Installed[id];
                var offered = online.Inventory.Components.SingleOrDefault(f => f.Id == id);
                if (layout.Group(id) == "hub")
                {
                    if (offered is null || installed.Problem is not null)
                        throw new InvalidDataException("The Hub bundle or destination is incomplete.");
                    selected.Add(new FilePick(offered, false));
                    continue;
                }

                // Legacy lists disclose their companions only after download. A channel switch
                // also starts without a comparison, so it must evaluate the signed files here.
                if ((release.HasCompanions && !switching) || installed.Problem is not null) continue;
                var package = OtherChannel ? null : Bundled?.Components.SingleOrDefault(f => f.Id == id);
                var pick = CompareCompanion(installed, package, Package?.ModifiedUtc(id), offered, online.ModifiedUtc(id)).Pick;
                if (pick is not null) selected.Add(pick);
            }
        }

        var tools = Changes.Where(item => !item.Packaged && SourceComponent.IsTrueDat(item.File.Id))
            .Select(item => item.File).ToList();
        if (tools.Count > 0)
            online = LiveChannelSource.WithTrueDat(online,
                Tools ?? throw new InvalidDataException("Review the TrueDat download again."), tools);
        return new ThreeWaySource(Package, Bundled, online, Channel, selected);
    }
}
