using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Model;

namespace MBXDist.App;

// Only a verified, staged update can request a restart. The CLI never enters this flow.
internal static class MusicBeeRestart
{
    internal static async Task<DistributionResult> FinishAsync(Form owner, string destination,
        DistributionResult pending, string updating, Func<Task<DistributionResult>> finish, Action<string> status,
        Action<string?, string> restartResult)
    {
        var plugins = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (!string.Equals(Path.GetFileName(plugins), "Plugins", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(plugins) is not { } root) return pending;

        var playerPath = FeedValidation.UnderRoot(root, "MusicBee.exe");
        var shellPath = FeedValidation.UnderRoot(plugins, "MBXHub.exe");
        using var player = Find(playerPath);
        using var shell = Find(shellPath);
        if (player is null && shell is null) return pending;

        var restart = player is not null;
        var closing = !restart ? "MBXHub Shell" : shell is null ? "MusicBee" : "MusicBee and MBXHub Shell";
        var message = restart ? "MusicBee will reopen after the update." : "MusicBee will stay closed.";
        if (!InstallerDialog.Confirm(owner,
            restart ? "Restart MusicBee to finish updating?" : "Close MBXHub Shell to finish updating?",
            message + " Choose Later to finish the next time you open MBXDist.",
            restart ? "Restart and update" : "Close Shell and update", "Later",
            fields: [("Location", root), ("Updating", updating), ("Status", pending.Text), ("Will close", closing)]))
        {
            Trace.TraceInformation("Restart deferred for {0}.", root);
            return pending with { Text = pending.Text + " Choose Finish update when you’re ready." };
        }

        // Do not stop a newly launched process that was not covered by the prompt.
        bool reopen = player is not null && !player.HasExited;
        status($"Closing {closing}…");
        if (shell is not null && !await CloseAsync(shell, true))
            return pending with { Text = "The update is saved. Quit MBXHub Shell from the tray, then finish the update." };
        if (reopen && !await CloseAsync(player!, false))
            return pending with { Text = "The update is saved. Exit MusicBee completely, then finish the update." };

        // MBXHub stops MBXGO as MusicBee closes. Give it a moment to exit.
        var goPath = FeedValidation.UnderRoot(plugins, "mbxgo.exe");
        for (int wait = 0; wait < 40; wait++)
        {
            using var go = Find(goPath);
            if (go is null) break;
            await Task.Delay(250);
        }

        using var runningPlayer = Find(playerPath);
        using var runningShell = Find(shellPath);
        if (runningPlayer is not null || runningShell is not null)
            return pending with { Text = "MusicBee or its Shell reopened. Close it and finish the saved update." };

        status("Finishing the update and verifying files…");
        var result = await finish();
        if (result.ExitCode != 0 || result.HandedOff) return result;
        if (!reopen)
        {
            restartResult(null, "The Shell closed. MusicBee was left closed.");
            return result;
        }

        status("Restarting MusicBee…");
        var error = TryReopen(root);
        restartResult(error is null ? null : root, error ?? "MusicBee restarted.");
        return result;
    }

    // A retry can only launch the original host. Never run the placement a second time.
    internal static string? TryReopen(string root)
    {
        try
        {
            var playerPath = FeedValidation.UnderRoot(root, "MusicBee.exe");
            using var existing = Find(playerPath);
            if (existing is not null) return null;
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = playerPath,
                WorkingDirectory = root,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("Windows did not start MusicBee.");
            Trace.TraceInformation("Restarted MusicBee at {0} (PID {1}).", playerPath, started.Id);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("MusicBee restart failed. {0}", ex.Message);
            return $"MusicBee could not reopen. {ex.Message}";
        }
    }

    private static Process? Find(string path)
    {
        using var current = Process.GetCurrentProcess();
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        Process? match = null;
        try
        {
            foreach (var process in candidates)
            {
                try
                {
                    if (process.SessionId != current.SessionId || process.HasExited ||
                        !string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) continue;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    Trace.TraceInformation("Cannot identify process {0}. {1}", process.Id, ex.Message);
                    continue;
                }
                if (match is not null)
                    throw new InvalidOperationException($"Several copies of {path} are running. Close them and finish the update.");
                match = process;
            }
            return match;
        }
        catch
        {
            match = null;
            throw;
        }
        finally
        {
            foreach (var process in candidates)
                if (process != match) process.Dispose();
        }
    }

    private static async Task<bool> CloseAsync(Process process, bool shell)
    {
        if (process.HasExited) return true;
        try
        {
            Trace.TraceInformation("Requesting graceful exit for PID {0}.", process.Id);
            // A tray-only Shell has no main window. Use the same PID-specific signal as HubController.
            if (shell && EventWaitHandle.TryOpenExisting($@"Global\MBXHub.Shutdown.{process.Id}", out var shutdown))
            {
                using (shutdown) shutdown.Set();
            }
            else if (!process.CloseMainWindow()) return process.HasExited;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            Trace.TraceWarning("Could not close PID {0}. {1}", process.Id, ex.Message);
            return process.HasExited;
        }
    }
}
