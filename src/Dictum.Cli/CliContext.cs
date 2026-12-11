using System.CommandLine;
using Dictum.Audio;
using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Core.Text;
using Dictum.Host;
using Dictum.Host.Ipc;
using Dictum.Platform;
using Dictum.Plugins;
using Dictum.Setup;

namespace Dictum.Cli;

/// <summary>Per-invocation state: paths, logging, config, the platform and a lazily built host.</summary>
internal sealed class CliContext : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private DictumHost? _host;
    private DictumConfig? _config;
    private bool _configLoaded;
    private PlatformServices? _platform;
    private PluginHost? _plugins;

    /// <param name="consoleLevel">
    /// For a process whose console is its log, as the daemon's is: the stderr log level, and every warning prints.
    /// </param>
    public CliContext(ParseResult parse, LogLevel? consoleLevel = null)
    {
        Out = Console.Out;
        Error = Console.Error;
        Paths = AppPaths.FromEnvironment().WithDownloads(ConfiguredDownloads);
        Verbose = parse.GetValue(CliApp.VerboseOption);
        ConfigPath = Paths.ConfigFileFrom(parse.GetValue(CliApp.ConfigOption));
        Log = new DictumLog(Verbose ? LogLevel.Debug : consoleLevel ?? LogLevel.Warning, includeText: Verbose, Error, Paths.LogsDirectory)
        {
            // A plugin's first start that fails is thrown to the command, which reports it as its error; the same warning would
            // print it twice. The log file keeps it. A restart's failure reaches no command, so it prints. In a daemon no
            // command reports anything on this console: whoever asked is another process, so there every warning prints.
            ConsoleFilter = consoleLevel is null ? PrintsOnConsole : null,
        };
        NativeStderr.ShowDiagnostics = Verbose;
        Store = new ConfigStore(ConfigPath, Log);
    }

    /// <summary>
    /// Whether a message the level allowed also goes to the console: not a plugin's first-start warning, since the command
    /// that started it reports the failure itself.
    /// </summary>
    internal static bool PrintsOnConsole(LogLevel level, string message, Exception? exception) =>
        level != LogLevel.Warning || exception is not PluginStartFailedException;

    /// <summary>Whether stdout is a terminal, rather than a file or another program. A test says which it means.</summary>
    internal static bool OutputIsTerminal { get; set; } = !Console.IsOutputRedirected;

    /// <summary>The catalog every command and every host this CLI makes reads; tests set one that serves local files.</summary>
    internal static Catalog Catalog { get; set; } = Dictum.Setup.Catalog.BuiltIn;

    /// <summary>The client <c>init</c> and <c>models pull</c> download through; tests set one that serves files from memory.</summary>
    internal static Func<HttpClient> DownloadClient { get; set; } = () => FileDownloader.CreateHttpClient(CliApp.UserAgent);

    /// <summary>The OS paths, with the downloads folder of the config as loaded (and as the daemon reloads it).</summary>
    public AppPaths Paths { get; }

    public bool Verbose { get; }

    public string ConfigPath { get; }

    public DictumLog Log { get; }

    /// <summary>Dictum's own plugins in the downloads folder of <paramref name="paths"/>, their records in this data folder.</summary>
    public OfficialPlugins OfficialPlugins(AppPaths paths) => new(paths, new PluginTrustStore(Paths.PluginTrustFile, Log), Log);

    public ConfigStore Store { get; }

    public TextWriter Out { get; }

    public TextWriter Error { get; }

    public string SocketPath => IpcEndpoint.SocketPath(Paths);

    /// <summary>
    /// Prints a value that a script may read, such as a path or a word: whole for a file or another program, since a joiner
    /// spelt out would name another path or word; spelt out on a terminal, which must not be given it raw.
    /// </summary>
    public void WriteValue(string value) => Out.WriteLine(OutputIsTerminal ? TerminalText.Show(value) : value);

    /// <summary>Platform services; settings are re-read from the current config at use time.</summary>
    public PlatformServices Platform => _platform ??= PlatformFactory.Create(
        Log,
        () =>
        {
            var general = _config?.General ?? new GeneralSettings();
            return new PlatformSettings(general.TerminalApps, general.Injector);
        },
        Paths.DataDirectory);

    /// <summary>
    /// The plugin processes this invocation starts, which end with it. Made on first use, so that a command that makes
    /// no plugin provider starts no plugin client; a provider asks for it as it is made, on whichever thread.
    /// </summary>
    public PluginHost Plugins
    {
        get
        {
            lock (_gate)
            {
                return _plugins ??= new PluginHost(new PluginTrustStore(Paths.PluginTrustFile, Log), PlatformFactory.CreateProcessGroups(), Log);
            }
        }
    }

    /// <summary>The config, or null when the file does not exist. Invalid files throw <see cref="ConfigException"/>.</summary>
    public DictumConfig? TryLoadConfig()
    {
        if (!_configLoaded)
        {
            if (Store.Exists)
            {
                var (config, warnings) = Store.LoadWithIssues();
                foreach (var warning in warnings)
                {
                    Log.Warn($"config: {warning}");
                }

                _config = config;
            }

            _configLoaded = true;
        }

        return _config;
    }

    public DictumConfig LoadConfig() => TryLoadConfig() ?? Store.Load();

    /// <summary>An invalid config names no folder here; the command that loads it reports why.</summary>
    private string? ConfiguredDownloads()
    {
        try
        {
            return TryLoadConfig()?.General.DownloadsDirectory;
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    /// <summary>Saves an edited config, refusing an edit that makes it invalid.</summary>
    public void SaveValidated(DictumConfig config)
    {
        var errors = ConfigValidator.Validate(config).Where(i => i.Severity == ConfigIssueSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new ConfigException("The change would make the config invalid.", errors);
        }

        Store.Save(config);
    }

    /// <summary>Replaces the config seen by later platform calls (the daemon updates it on reload).</summary>
    public void UseConfig(DictumConfig config)
    {
        _config = config;
        _configLoaded = true;
    }

    public DictumHost Host() => _host ??= CreateHost(TryLoadConfig());

    /// <summary>
    /// A host for <paramref name="config"/>. It gets <see cref="Plugins"/> when it first makes a plugin provider, one
    /// that the config names or one made ad hoc.
    /// </summary>
    public DictumHost CreateHost(DictumConfig? config) =>
        DictumHost.Create(Paths, Log, config, Platform.Secrets, Platform.ActiveApp, () => Plugins, Catalog);

    /// <summary>The host first, which lets go of its plugins, then the plugins, which log while they stop.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync().ConfigureAwait(false);
        }

        if (_plugins is not null)
        {
            await _plugins.DisposeAsync().ConfigureAwait(false);
        }

        Log.Dispose();
    }
}
