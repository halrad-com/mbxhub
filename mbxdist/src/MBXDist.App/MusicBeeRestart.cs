using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Forms;
using MBXDist.Core.Model;

namespace MBXDist.App;

// Only a verified, staged update can request a restart. The CLI never enters this flow.
internal static class MusicBeeRestart
{
    internal static async Task<DistributionResult> FinishAsync(Form owner, string destination,
        DistributionResult pending, Func<Task<DistributionResult>> finish, Action<string> status)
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
        var now = new TaskDialogButton(restart ? "Restart now" : "Close Shell and update");
        var later = new TaskDialogButton("Later");
        var prompt = new TaskDialogPage
        {
            Caption = "MBXHub installer",
            Heading = restart ? "Restart MusicBee now?" : "Close MBXHub Shell now?",
            Text = (restart
                ? "MBXDist will close MusicBee and its Shell, finish the update, then reopen MusicBee."
                : "MBXDist will close the Shell and finish the update. MusicBee will stay closed.")
                + $"\n\n{pending.Text}\n\n{root}",
            Buttons = { now, later },
            DefaultButton = later,
            AllowCancel = true
        };
        if (TaskDialog.ShowDialog(owner, prompt) != now)
        {
            Trace.TraceInformation("Restart deferred for {0}.", root);
            return pending with { Text = pending.Text + " Choose Finish update when you’re ready." };
        }

        // Do not stop a newly launched process that was not covered by the prompt.
        bool reopen = player is not null && !player.HasExited;
        status("Closing MBXHub Shell and MusicBee…");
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
        if (result.ExitCode != 0 || result.HandedOff || !reopen) return result;

        // Only restart the original MusicBee host. Its own settings control Shell startup.
        try
        {
            using var existing = Find(playerPath);
            if (existing is not null) return result;
            status("Restarting MusicBee…");
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = FeedValidation.UnderRoot(root, "MusicBee.exe"),
                WorkingDirectory = root,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("Windows did not start MusicBee.");
            Trace.TraceInformation("Restarted MusicBee at {0} (PID {1}).", playerPath, started.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("MusicBee restart failed. {0}", ex.Message);
            throw new InvalidOperationException($"Update finished. Open MusicBee manually. {ex.Message}", ex);
        }
        return result;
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
