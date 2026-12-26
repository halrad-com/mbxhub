using MBXDist.Core.Model;
namespace MBXDist.App;

public sealed class CliOptions
{
    public string Verb { get; private set; } = "check";
    public List<string> Words { get; } = new();
    internal string? ExpectedState { get; set; }
    public ReleaseChannel? Channel { get; private set; }
    public bool SwitchChannel { get; private set; }
    public string? Destination { get; private set; }
    public bool Json { get; private set; }
    public bool DryRun { get; private set; }
    public bool Yes { get; private set; }
    public bool NoSelfUpdate { get; private set; }
    internal bool ResumeOnline { get; private set; }
    internal bool Ppe { get; private set; }
    public string Feed => UpdateSources.Ppe?.Sources.InstallerFeed.AbsoluteUri ?? AppInfo.DefaultFeedBaseUrl;
    internal string InstallerFeed => UpdateSources.Current.InstallerFeed.AbsoluteUri;
    public string Config { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBXDist", "mbxdist-state.json");
    public string? FeedRoot { get; private set; }
    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions(); var positional = new List<string>();
        bool customState = false;
        for (int i = 0; i < args.Length; i++)
        {
            var option = args[i].ToLowerInvariant();
            string Value()
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw new ArgumentException($"{option} requires a value");
                return args[++i];
            }
            switch (option)
            {
                case "--channel":
                    options.Channel = Value().ToLowerInvariant() switch { "stable" => ReleaseChannel.Stable, "preview" => ReleaseChannel.Preview, _ => throw new ArgumentException("channel must be stable or preview") }; break;
                case "--switch-channel": options.SwitchChannel = true; break;
                case "--destination": options.Destination = Value(); break;
                case "--json": options.Json = true; break;
                case "--dry-run": options.DryRun = true; break;
                case "--yes": options.Yes = true; break;
                case "--no-self-update": options.NoSelfUpdate = true; break;
                case "--resume-online": options.ResumeOnline = true; break;
                case "--feed": throw new ArgumentException(
                    "MBXDist no longer accepts --feed. For a test installation, reopen this copy with gui --ppe and a signed PPE configuration.");
                case "--ppe": options.Ppe = true; break;
                case "--config": customState = true; options.Config = Path.GetFullPath(Value()); break;
                case "--feed-root": options.FeedRoot = Path.GetFullPath(Value()); break;
                case "--version": positional.Add("version"); break;
                case "--help": case "-h": positional.Add("help"); break;
                default:
                    if (args[i].StartsWith('-')) throw new ArgumentException($"unknown option '{args[i]}'");
                    positional.Add(args[i]); break;
            }
        }
        if (options.Ppe)
        {
            if (customState) throw new ArgumentException("--ppe uses separate state. Omit --config.");
            options.Config = PpeProfile.StatePath;
        }
        if (positional.Count > 0) { options.Verb = positional[0].ToLowerInvariant(); options.Words.AddRange(positional.Skip(1)); }
        else if (options.Ppe && !options.Json && !options.Yes && !options.DryRun) options.Verb = "gui";
        else if (!Console.IsInputRedirected && !Console.IsOutputRedirected && !options.Json && !options.Yes && !options.DryRun) options.Verb = "ux";
        if (options.ResumeOnline && (options.Verb != "gui" || !options.NoSelfUpdate))
            throw new ArgumentException("--resume-online requires gui --no-self-update");
        if (options.SwitchChannel && (options.Verb != "update" || options.Channel is null)) throw new ArgumentException("--switch-channel requires update and an explicit --channel");
        if (options.Destination is not null && (options.Verb != "update" || !Path.IsPathFullyQualified(options.Destination))) throw new ArgumentException("--destination requires update and an absolute path");
        if (options.Verb == "ux" && positional.Count > 0)
            throw new ArgumentException("interactive mode is selected by running without a verb; use check or update for automation");
        if (options.Verb is not ("check" or "update" or "verify" or "repair" or "status" or "list" or "init" or "version" or "help" or "validate-feed" or "ux" or "gui"))
            throw new ArgumentException($"unknown verb '{options.Verb}'");
        if (options.Verb == "init")
        { if (options.Words.Count is not (0 or 2)) throw new ArgumentException("usage: init <root> <absolute-path>"); }
        else if (options.Verb is not ("update" or "verify" or "repair") && options.Words.Count > 0)
            throw new ArgumentException($"{options.Verb} does not accept positional arguments");
        if (options.DryRun && options.Verb is not ("update" or "repair" or "check")) throw new ArgumentException("--dry-run is valid for update, repair or check");
        if (options.FeedRoot is not null && options.Verb != "validate-feed") throw new ArgumentException("--feed-root is only valid for validate-feed");
        if (options.Verb == "validate-feed" && options.FeedRoot is null) throw new ArgumentException("validate-feed requires --feed-root");
        return options;
    }
}
