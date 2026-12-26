using System.Diagnostics;
using MBXDist.Core.Orchestration;

namespace MBXDist.App;

public sealed partial class DistributionService
{
    internal async Task<SelfUpdateResult?> CheckInstallerUpdateAsync(string feed, CancellationToken ct)
    {
        if (!IsStandalone()) return null;
        Trace.TraceInformation("Checking {0} for an update to MBXDist {1}.", UpdateSources.Current.InstallerMarker, AppInfo.Version);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var transport = _client(feed);
        using var lifetime = transport as IDisposable;
        var result = await new SelfUpdater(transport, _signature, _policy, UpdateSources.Current.InstallerMarker).CheckAsync(AppInfo.Version, timeout.Token);
        Trace.TraceInformation("MBXDist update check returned {0} ({1}).", result.Status, result.LatestVersion);
        return result;
    }

    internal async Task UpdateInstallerAsync(CliOptions options, string version, CancellationToken ct)
    {
        if (!IsStandalone() || options.NoSelfUpdate || options.DryRun || Environment.ProcessPath is not { } ownPath)
            throw new InvalidOperationException("This installer cannot replace itself.");

        // Share the CLI's lock across staging, verification, swap and launch.
        using var ownLock = new FileStream(ownPath + ".update-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SelfSwap.Cleanup(ownPath);
        var transport = _client(options.InstallerFeed);
        using var lifetime = transport as IDisposable;
        var updater = new SelfUpdater(transport, _signature, _policy, UpdateSources.Current.InstallerMarker);
        var staging = Directory.CreateTempSubdirectory("mbxdist-");
        string? staged = null;
        try
        {
            Trace.TraceInformation("Downloading the approved MBXDist version {0}.", version);
            var result = await updater.StageAsync(AppInfo.Version, version, staging.FullName, ct);
            staged = result.StagedPath;
            if (result.Status != SelfUpdateStatus.Staged || staged is null)
                throw new VerificationException(result.Error ?? "MBXDist could not stage the approved version.");
            ct.ThrowIfCancellationRequested();

            // Resume this one online check. No preference or release channel is changed here.
            List<string> args = ["gui", "--no-self-update", "--resume-online"];
            if (options.Ppe)
            {
                // The replacement authenticates the profile again before making any requests.
                UpdateSources.Ppe!.EnsureCurrent();
                args.Add("--ppe");
            }
            else args.AddRange(["--config", options.Config]);
            if (options.Channel is { } channel) args.AddRange(["--channel", channel.ToString()]);
            await SelfSwap.RunAsync(staged, ownPath, args, path => updater.Verify(path, version), waitForExit: false);
        }
        finally
        {
            try
            {
                if (staged is not null) File.Delete(staged);
                staging.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not clean up the MBXDist download. {0}", ex.Message);
            }
        }
    }
}
