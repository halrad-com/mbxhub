using System.Diagnostics;
using System.Security.Cryptography;
namespace MBXDist.App;

/// <summary>Process handoff to a staged standalone client. The staged file is held against writers while the
/// caller's check runs on it, and the file that is started is checked to be a copy of those same bytes.</summary>
public static class SelfSwap
{
    /// <param name="verify">Checks the staged file while no other process can change it. Returns null, or the reason it is refused.</param>
    /// <param name="waitForExit">CLI callers forward the child's exit code. A GUI can close once the child starts.</param>
    public static async Task<int> RunAsync(string stagedPath, string ownPath, IEnumerable<string> arguments,
        Func<string, string?>? verify = null, bool waitForExit = true)
    {
        var next = ownPath + ".new." + Guid.NewGuid().ToString("N");
        var old = ownPath + ".old." + Guid.NewGuid().ToString("N");
        bool moved = false, started = false;
        try
        {
            string verified;
            string? refused;
            // While this handle is open no other process can write to, replace or delete the staged file.
            using (var source = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                verified = Convert.ToHexString(await SHA256.HashDataAsync(source));
                refused = verify?.Invoke(stagedPath);
                if (refused is null)
                {
                    source.Position = 0;
                    // Prepare on the installation volume before moving the running executable.
                    using var dest = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await source.CopyToAsync(dest); dest.Flush(true);
                }
            }
            if (refused is not null)
            {
                Trace.TraceWarning("Discarded the staged client. {0}", refused);
                TryDelete(stagedPath);
                throw new VerificationException(refused);
            }
            File.Move(ownPath, old); moved = true;
            File.Move(next, ownPath);
            Process child;
            // Hold the placed file against writers from its check until the new process has started from it.
            using (var placed = new FileStream(ownPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (Convert.ToHexString(await SHA256.HashDataAsync(placed)) != verified)
                {
                    Trace.TraceWarning("The client placed at {0} is not the verified copy.", ownPath);
                    throw new VerificationException("replacement client changed before it could start");
                }
                var start = new ProcessStartInfo(ownPath) { UseShellExecute = false };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                child = Process.Start(start) ?? throw new IOException("replacement process could not start");
                started = true;
            }
            using (child)
            {
                Trace.TraceInformation("Started the verified client {0}.", verified);
                if (!waitForExit) return 0;
                await child.WaitForExitAsync();
                return child.ExitCode;
            }
        }
        catch
        {
            if (moved && !started)
            {
                if (File.Exists(ownPath)) File.Delete(ownPath);
                File.Move(old, ownPath);
            }
            throw;
        }
        finally
        {
            TryDelete(next);
            if (started) TryDelete(old); // running parent may hold this until exit; next launch cleans it
        }
    }
    public static void Cleanup(string ownPath)
    {
        var directory = Path.GetDirectoryName(ownPath)!;
        foreach (var path in Directory.EnumerateFiles(directory, Path.GetFileName(ownPath) + ".old.*")) TryDelete(path);
    }
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
