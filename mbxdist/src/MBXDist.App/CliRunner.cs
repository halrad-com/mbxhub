using System.Text.Json;
using MBXDist.Core.Model;
using MBXDist.Core.Net;
using MBXDist.Core.Verify;
namespace MBXDist.App;

/// <summary>Console adapter; installation and verification are shared with the window.</summary>
public sealed class CliRunner
{
    private sealed class ConsoleProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
    private readonly DistributionService _service;
    private readonly ReleaseIndex? _releases;
    public CliRunner(Catalog catalog, Func<string, Manifest> manifest, ISignatureCheck signature, PinnedThumbprintPolicy policy, Func<string, IFeedClient>? client = null)
        => _service = new(catalog, manifest, signature, policy, client);
    public CliRunner(ReleaseIndex releases, ISignatureCheck signature, PinnedThumbprintPolicy policy)
    { _releases = releases; _service = new(releases, signature, policy); }
    public async Task<int> RunAsync(CliOptions options, string[] originalArgs)
    {
        if (options.Verb == "validate-feed" && _releases is not null)
        {
            _releases.Validate();
            if (Enum.GetValues<ReleaseChannel>().Any(c => !_releases.Channels.ContainsKey(c)))
                throw new VerificationException("Promotion requires both Stable and Preview.");
            foreach (var channel in _releases.Channels.Keys)
            {
                var args = new[] { "validate-feed", "--feed-root", options.FeedRoot!, "--channel", channel.ToString().ToLowerInvariant(), "--config", options.Config };
                await _service.RunAsync(CliOptions.Parse(args), args);
            }
            Console.WriteLine(options.Json ? "{\"valid\":true}" : "Both channel feeds verified."); return 0;
        }
        var result = await _service.RunAsync(options, originalArgs, new ConsoleProgress<InstallProgress>(p => Console.Error.WriteLine(p.Message)));
        if (result.Text.Length > 0) Console.WriteLine(options.Json ? JsonSerializer.Serialize(result.Value, FeedJson.Options) : result.Text);
        return result.ExitCode;
    }
}
