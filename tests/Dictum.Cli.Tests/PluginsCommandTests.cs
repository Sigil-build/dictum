using System.Text.Json;
using Dictum.Cli.Output;
using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Plugins;
using Dictum.Setup;
using Dictum.Testing;
using Dictum.TestPlugin;

namespace Dictum.Cli.Tests;

/// <summary><c>dictum plugins list | add | remove</c> against the real test plugin, in the sandbox's folders.</summary>
public sealed class PluginsCommandTests : IDisposable
{
    private const string Trust = "This plugin is a program that runs on your computer. Dictum did not check it. Add it only if you trust where it came from.";

    private readonly TempDirectory _dir = new();
    private readonly string _configFile;
    private readonly PluginTrustStore _trust = new(AppPaths.FromEnvironment().PluginTrustFile, NullLog.Instance);

    private readonly Catalog _savedCatalog = CliContext.Catalog;
    private readonly Func<HttpClient> _savedClient = CliContext.DownloadClient;
    private readonly ServedFiles _served = new();

    public PluginsCommandTests(CliSandbox sandbox)
    {
        _configFile = sandbox.File($"plugins-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(Downloads);
    }

    public void Dispose()
    {
        CliContext.Catalog = _savedCatalog;
        CliContext.DownloadClient = _savedClient;
        TestPlugins.EndAllIn(_dir);
        _served.Dispose();
        _dir.Dispose();
    }

    /// <summary>Each test downloads into its own folder: the sandbox's data folder is the whole run's.</summary>
    private string Downloads => _dir.File("downloads");

    private AppPaths Paths => AppPaths.FromEnvironment().WithDownloads(Downloads);

    /// <summary>The added line points at how to use the plugin, in the guide's language that the config's UI language picks.</summary>
    [Fact]
    public async Task AddWithYesConfirmsAndRegistersThePlugin()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig { General = new GeneralSettings { UiLanguage = UiLanguages.Ukrainian } });

        var (code, output, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(0, code);
        Assert.Equal(folder, LoadConfig().Plugins["test"].Path);
        Assert.Equal(PluginTrust.Confirmed, Check(folder));
        Assert.Contains(Trust, error, StringComparison.Ordinal);
        Assert.Contains($"Test 1.0.0 by an unknown publisher from {folder}", error, StringComparison.Ordinal);
        Assert.Equal(
            ["Added Test 1.0.0 (protocol 1).", "see: https://docs.sigil.build/uk/dictum/guides/write-a-plugin/#use"],
            output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.False(TestPlugins.RunsIn(_dir));
    }

    /// <summary>Without a list, a change to the script a launcher runs goes unnoticed; the user hears so before the question.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddSaysWhenPluginJsonListsNoProgramFiles(bool emptyList)
    {
        var folder = TestPlugins.Folder(_dir, program: emptyList ? [] : null);
        var executable = PluginManifest.Load(folder).Executable[PluginProtocol.CurrentRid];
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(0, code);
        var lines = error.Split(Environment.NewLine);
        var line = Array.IndexOf(lines, $"plugin.json lists no program files, so Dictum checks only plugin.json and {executable} for changes.");
        Assert.True(line > 0, error);
        Assert.StartsWith("Test 1.0.0 by", lines[0], StringComparison.Ordinal);
        Assert.True(line < Array.IndexOf(lines, Trust), error);
    }

    [Fact]
    public async Task AddSaysNothingOfProgramFilesWhenPluginJsonListsThem()
    {
        var folder = TestPlugins.Folder(_dir, program: [TestPlugins.AssemblyFile]);
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(0, code);
        Assert.DoesNotContain("lists no program files", error, StringComparison.Ordinal);
        Assert.Equal(PluginTrust.Confirmed, Check(folder));
    }

    /// <summary>
    /// The record pins the files as the user was shown them, before the plugin first ran: a plugin that rewrites a listed
    /// file when it starts shows as changed afterwards, not as confirmed in its new state.
    /// </summary>
    [Fact]
    public async Task AddRecordsTheFilesAsTheyWereBeforeThePluginRan()
    {
        const string State = "state.txt";
        var folder = TestPlugins.Folder(_dir, behaviour: new TestPluginBehaviour { AppendAtStart = State }, program: [State]);
        File.WriteAllText(Path.Combine(folder, State), "shipped\n");
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.True(code == 0, error);
        Assert.Equal("shipped\nran\n", File.ReadAllText(Path.Combine(folder, State)));
        Assert.Equal(new PluginTrustResult(PluginTrust.Changed, State), _trust.Check("test", folder, PluginManifest.Load(folder).ExecutablePath(folder)));
    }

    /// <summary>Ledger line 48: a plugin-trust.json from a newer Dictum is left as it is, nothing is added, and the plugin never runs.</summary>
    [Fact]
    public async Task AddRefusesToOverwriteATrustFileANewerDictumWrote()
    {
        const string Ran = "ran.txt";
        var folder = TestPlugins.Folder(_dir, behaviour: new TestPluginBehaviour { AppendAtStart = Ran });
        SaveConfig(new DictumConfig());
        var trustFile = AppPaths.FromEnvironment().PluginTrustFile;
        var saved = File.Exists(trustFile) ? File.ReadAllBytes(trustFile) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(trustFile)!);
        File.WriteAllText(trustFile, """{"version":3,"custom":{}}""");
        try
        {
            var (code, _, error) = await RunAsync("add", folder, "--yes");

            Assert.Equal(1, code);
            Assert.Contains($"error: {trustFile} was written by a newer Dictum", error, StringComparison.Ordinal);
            Assert.Contains("hint: Update Dictum, then confirm the plugin again.", error, StringComparison.Ordinal);
            Assert.Equal("""{"version":3,"custom":{}}""", File.ReadAllText(trustFile));
            Assert.Empty(LoadConfig().Plugins);
            Assert.False(File.Exists(Path.Combine(folder, Ran)), "the plugin ran before Dictum refused");
        }
        finally
        {
            if (saved is null)
            {
                File.Delete(trustFile);
            }
            else
            {
                File.WriteAllBytes(trustFile, saved);
            }
        }
    }

    [Fact]
    public async Task AddStoresTheFolderTheWayTheDaemonSpellsIt()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());

        var (code, _, _) = await RunAsync("add", folder + Path.DirectorySeparatorChar, "--yes");

        Assert.Equal(0, code);
        Assert.Equal(folder, LoadConfig().Plugins["test"].Path);
    }

    [Fact]
    public async Task AddWithoutYesOnARedirectedInputChangesNothing()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder);

        Assert.Equal(2, code);
        Assert.Contains("Input is not a terminal", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
        Assert.Equal(PluginTrust.NotConfirmed, Check(folder));
    }

    [Fact]
    public async Task AddWithoutAConfigRefusesBeforeReadingThePlugin()
    {
        var (code, _, error) = await RunAsync("add", _dir.File("nowhere"), "--yes");

        Assert.Equal(2, code);
        Assert.Contains("No config yet; run 'dictum init' first.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInvalidManifestIsRefusedWithItsProblems()
    {
        var folder = TestPlugins.Folder(_dir);
        File.WriteAllText(
            Path.Combine(folder, PluginProtocol.ManifestFile),
            """{ "protocol": 2, "id": "test", "name": "Test", "version": "1.0.0" }""");
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(2, code);
        Assert.Contains("needs protocol 2", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
    }

    /// <summary>
    /// A program file that cannot be read when the plugin is added cannot be recorded: the plugin is not added, and the
    /// message names the file, its path spelt out, as for a plugin that cannot start, rather than as a failure Dictum
    /// did not expect. The folder's name holds a right-to-left override, which both systems allow in a name.
    /// </summary>
    [Fact]
    public async Task AProgramFileThatCannotBeReadIsReportedAndNothingIsAdded()
    {
        const string Extra = "extra.py";
        var folder = TestPlugins.Folder(_dir, folderName: "plug\u202ein", program: [Extra]);
        var path = Path.Combine(folder, Extra);
        File.WriteAllText(path, "print()");
        SaveConfig(new DictumConfig());
        using var held = OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            Assert.SkipWhen(CanRead(path), "This account reads a file it has no right to, as root does");
        }

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(3, code);
        Assert.Contains("error: Plugin test cannot be added, since a file of its program cannot be read: ", error, StringComparison.Ordinal);
        Assert.Contains(@"plug\u202ein", error, StringComparison.Ordinal);
        Assert.DoesNotContain('\u202e', error);
        Assert.DoesNotContain("--verbose", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
        Assert.False(TestPlugins.RunsIn(_dir));
    }

    [Fact]
    public async Task APluginThatCannotStartIsNotAdded()
    {
        var folder = TestPlugins.Folder(_dir, behaviour: new TestPluginBehaviour { ExitAtStart = 3, Stderr = ["no CUDA here"] });
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(3, code);
        Assert.Contains("  | no CUDA here", error, StringComparison.Ordinal);
        Assert.Contains("hint:", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
        Assert.Equal(PluginTrust.NotConfirmed, Check(folder));
    }

    [Fact]
    public async Task ASecondFolderWithTheSameIdIsRefused()
    {
        var first = TestPlugins.Folder(_dir, folderName: "first");
        var second = TestPlugins.Folder(_dir, folderName: "second");
        SaveConfig(new DictumConfig { Plugins = { ["test"] = new PluginRegistration { Path = first } } });

        var (code, _, error) = await RunAsync("add", second, "--yes");

        Assert.Equal(2, code);
        Assert.Contains($"A plugin named test is already added from {first}.", error, StringComparison.Ordinal);
        Assert.Equal(first, LoadConfig().Plugins["test"].Path);
    }

    [Fact]
    public async Task AddingAgainConfirmsTheChangedProgram()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());
        await RunAsync("add", folder, "--yes");
        var manifest = PluginManifest.Load(folder);
        await using (var program = File.Open(manifest.ExecutablePath(folder), FileMode.Append))
        {
            program.WriteByte(0);
        }

        Assert.Equal(PluginTrust.Changed, Check(folder));

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(0, code);
        Assert.Equal(PluginTrust.Confirmed, Check(folder));
        Assert.Contains("test is already added; confirming it again.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconfirmingTheSameFolderLeavesTheConfigUntouched()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());
        await RunAsync("add", folder, "--yes");
        var before = File.ReadAllBytes(_configFile);
        var old = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(_configFile, old);
        string[] spellings = OperatingSystem.IsWindows()
            ? [folder + Path.DirectorySeparatorChar, folder.ToUpperInvariant()]
            : [folder + Path.DirectorySeparatorChar];

        foreach (var spelling in spellings)
        {
            File.AppendAllText(PluginManifest.Load(folder).ExecutablePath(folder), "x");
            Assert.Equal(PluginTrust.Changed, Check(folder));

            var (code, _, _) = await RunAsync("add", spelling, "--yes");

            Assert.Equal(0, code);
            Assert.Equal(PluginTrust.Confirmed, Check(folder));
            Assert.Equal(before, File.ReadAllBytes(_configFile));
            Assert.Equal(old, File.GetLastWriteTimeUtc(_configFile));
        }
    }

    [Fact]
    public async Task AManifestWithAnEscapeSequenceIsRefusedBeforeAnyQuestion()
    {
        var folder = TestPlugins.Folder(_dir);
        var executable = PluginManifest.Load(folder).ExecutablePath(folder);
        var manifest = Path.Combine(folder, PluginProtocol.ManifestFile);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"Test\"", "\"Test\\u001b[2J\"", StringComparison.Ordinal));
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(2, code);
        Assert.Contains("name must not contain control or invisible formatting characters", error, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', error);
        Assert.DoesNotContain(Trust, error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
        Assert.Equal(PluginTrust.NotConfirmed, _trust.Check("test", folder, executable).Trust);
    }

    [Fact]
    public async Task RemoveRefusesAPluginAProviderUses()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(WithProvider(folder));

        var (code, _, error) = await RunAsync("remove", "test");

        Assert.Equal(2, code);
        Assert.Contains("test is used by the speech provider(s) p; change or remove them first.", error, StringComparison.Ordinal);
        Assert.Contains("test", LoadConfig().Plugins.Keys);
    }

    [Fact]
    public async Task RemoveRefusesAnIdThatIsNotAdded()
    {
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("remove", "test");

        Assert.Equal(2, code);
        Assert.Contains("test is not added.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveUnregistersAndLeavesTheFolder()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());
        await RunAsync("add", folder, "--yes");

        var (code, output, _) = await RunAsync("remove", "test");

        Assert.Equal(0, code);
        Assert.Empty(LoadConfig().Plugins);
        Assert.Equal(PluginTrust.NotConfirmed, Check(folder));
        Assert.True(Directory.Exists(folder));
        Assert.Contains($"Removed test. Its folder {folder} was left as it was.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListShowsWhisperAndEachAddedPlugin()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());
        await RunAsync("add", folder, "--yes");

        var (_, text, _) = await RunAsync("list");
        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Matches(@"^whisper\s+Whisper\s+built in$", lines[0]);
        Assert.Equal($"test  Test 1.0.0  your own · {folder} · confirmed", lines[1]);

        // As the start's failure does, the state names the first file that differs.
        var program = PluginManifest.Load(folder).ExecutablePath(folder);
        File.AppendAllText(program, "x");
        var (_, changed, _) = await RunAsync("list");
        Assert.Contains($"changed since you added it ({Path.GetFileName(program)})", changed, StringComparison.Ordinal);

        var (_, json, _) = await RunAsync("list", "--json");
        var rows = JsonSerializer.Deserialize(json, CliJsonContext.Readable.ListPluginJson)!;
        Assert.Equal(["whisper", "test"], rows.Select(r => r.Id));
        Assert.Equal(["built-in", "custom"], rows.Select(r => r.Kind));
        Assert.Equal($"changed since you added it ({Path.GetFileName(program)})", rows[1].State);
    }

    [Fact]
    public async Task ListWorksWithoutAConfig()
    {
        var (code, text, _) = await RunAsync("list");

        Assert.Equal(0, code);
        Assert.Single(text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("built in", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListSaysWhatIsWrongWithAPluginInsteadOfFailing()
    {
        var invalid = TestPlugins.Folder(_dir, "broken");
        File.WriteAllText(Path.Combine(invalid, PluginProtocol.ManifestFile), """{ "protocol": 2 }""");
        var missing = _dir.File("gone");
        SaveConfig(new DictumConfig
        {
            Plugins =
            {
                ["broken"] = new PluginRegistration { Path = invalid },
                ["gone"] = new PluginRegistration { Path = missing },
                ["fresh"] = new PluginRegistration { Path = TestPlugins.Folder(_dir, "fresh") },
            },
        });

        var (code, text, _) = await RunAsync("list");

        Assert.Equal(0, code);
        Assert.Contains("broken  your own", text, StringComparison.Ordinal);
        Assert.Contains("plugin.json is not valid: it needs protocol 2", text, StringComparison.Ordinal);
        Assert.Contains($"gone  your own · {missing} · the folder is missing", text, StringComparison.Ordinal);
        Assert.Contains("not confirmed on this computer", text, StringComparison.Ordinal);
    }

    /// <summary>A null in plugin.json, or a folder no path can name, is that row's state; the other rows still list.</summary>
    [Fact]
    public async Task ListNeverFailsBecauseOfOneRegistration()
    {
        var nulls = TestPlugins.Folder(_dir, "nulls");
        WriteModels(nulls, "[null]");
        var unreadable = _dir.File("bad\0name");
        SaveConfig(new DictumConfig
        {
            Plugins =
            {
                ["nulls"] = new PluginRegistration { Path = nulls },
                ["unreadable"] = new PluginRegistration { Path = unreadable },
                ["fresh"] = new PluginRegistration { Path = TestPlugins.Folder(_dir, "fresh") },
            },
        });

        var (code, text, error) = await RunAsync("list");

        Assert.True(code == 0, error);
        Assert.Contains("nulls  your own", text, StringComparison.Ordinal);
        Assert.Contains("plugin.json is not valid: models[0] is empty", text, StringComparison.Ordinal);
        Assert.Contains("unreadable  your own", text, StringComparison.Ordinal);
        Assert.Contains("plugin.json cannot be read: ", text, StringComparison.Ordinal);
        Assert.Contains("fresh  Test 1.0.0  your own", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddReportsANullEntryAsAProblemOfTheManifest()
    {
        var folder = TestPlugins.Folder(_dir);
        WriteModels(folder, """[{"id":"m","title":"M","files":[null],"languages":["en"]}]""");
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(2, code);
        Assert.Contains("model m: files[0] is empty", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Object reference", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
    }

    [Fact]
    public async Task SttListDescribesAPluginProvider()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(WithProvider(folder));

        var (_, text, _) = await RunAsync("stt", "list");

        Assert.Contains("plugin test · model m1", text, StringComparison.Ordinal);
    }

    /// <summary>One of Dictum's own plugins is listed whether or not it is installed, with what a pull would fix.</summary>
    [Fact]
    public async Task ListShowsAnOfficialPluginAndItsState()
    {
        UseTestCatalog();
        SaveConfig(new DictumConfig());

        var (_, before, _) = await RunAsync("list");
        Assert.Equal("test  Test 1.0.0  official · not installed", Lines(before)[1]);

        Assert.Equal(0, (await RunAsync("models", "pull", "test-model")).Code);
        var (_, installed, _) = await RunAsync("list");
        Assert.Equal("test  Test 1.0.0  official · installed", Lines(installed)[1]);

        var folder = Path.Combine(Paths.PluginsDirectory, "test", "1.0.0");
        File.AppendAllText(Path.Combine(folder, PluginProtocol.ManifestFile), " ");
        var (_, changed, _) = await RunAsync("list");
        Assert.Equal("test  Test 1.0.0  official · changed since Dictum installed it (plugin.json)", Lines(changed)[1]);

        var (_, json, _) = await RunAsync("list", "--json");
        var row = JsonSerializer.Deserialize(json, CliJsonContext.Readable.ListPluginJson)![1];
        Assert.Equal(new PluginJson("test", "Test", "1.0.0", "official", folder, "changed since Dictum installed it (plugin.json)"), row);
    }

    [Fact]
    public async Task ListSaysWhenAnOlderVersionIsInstalled()
    {
        UseTestCatalog();
        SaveConfig(new DictumConfig());
        var old = Directory.CreateDirectory(Path.Combine(Paths.PluginsDirectory, "test", "0.9.0")).FullName;
        File.WriteAllText(Path.Combine(old, PluginFiles.MarkerFile), "");

        var (_, text, _) = await RunAsync("list");

        Assert.Equal("test  Test 1.0.0  official · outdated: 0.9.0 is installed, this Dictum needs 1.0.0", Lines(text)[1]);
    }

    [Fact]
    public async Task AddRefusesTheIdOfAnOfficialPlugin()
    {
        UseTestCatalog();
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("add", folder, "--yes");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("test is one of Dictum's own plugins; give yours another id in its plugin.json.", error, StringComparison.Ordinal);
        Assert.Empty(LoadConfig().Plugins);
        Assert.False(TestPlugins.RunsIn(_dir));
    }

    [Fact]
    public async Task RemoveRefusesAnOfficialPlugin()
    {
        UseTestCatalog();
        SaveConfig(new DictumConfig());

        var (code, _, error) = await RunAsync("remove", "test");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("test is one of Dictum's own plugins; it leaves with its last model (dictum models delete <model>).", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveCanDeleteTheModelsItDownloaded()
    {
        var models = await AddedWithAModelAsync();

        var (code, output, error) = await RunAsync("remove", "test", "--delete-models");

        Assert.True(code == 0, error);
        Assert.False(Directory.Exists(models));
        Assert.Contains($"Deleted its models in {models}.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSaysWhereItsModelsStay()
    {
        var models = await AddedWithAModelAsync();

        var (code, output, error) = await RunAsync("remove", "test");

        Assert.True(code == 0, error);
        Assert.True(Directory.Exists(models));
        Assert.Contains($"Its models stay in {models}.", output, StringComparison.Ordinal);
    }

    /// <summary>The test plugin, added, with a file in its models folder as a pull leaves one; the folder.</summary>
    private async Task<string> AddedWithAModelAsync()
    {
        var folder = TestPlugins.Folder(_dir);
        SaveConfig(new DictumConfig());
        Assert.Equal(0, (await RunAsync("add", folder, "--yes")).Code);
        var models = Path.Combine(Paths.ModelsDirectory, "test");
        Directory.CreateDirectory(Path.Combine(models, "m1"));
        File.WriteAllBytes(Path.Combine(models, "m1", "a.bin"), [1]);
        return models;
    }

    /// <summary>A catalog whose plugin <c>test</c> is the test plugin's archive, served with its model's files.</summary>
    private void UseTestCatalog()
    {
        var source = TestPlugins.Folder(_dir, folderName: "src");
        var (path, bytes) = TestPlugins.Archive(_dir, source, "test");
        var archive = TestCatalog.Served(Path.GetFileName(path), bytes);
        byte[] model = [1, 2], tokens = [3];
        _served.Add(archive.Url, bytes);
        _served.Add("https://example.test/model.bin", model);
        _served.Add("https://example.test/tokens.txt", tokens);
        CliContext.Catalog = TestCatalog.Create(archive, [TestCatalog.Served("model.bin", model), TestCatalog.Served("tokens.txt", tokens)]);
        CliContext.DownloadClient = _served.Client;
    }

    private static string[] Lines(string text) => text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private static DictumConfig WithProvider(string folder) => new()
    {
        Stt = { ["p"] = new PluginSttConfig { Plugin = "test", Model = "m1" } },
        Plugins = { ["test"] = new PluginRegistration { Path = folder } },
    };

    /// <summary>Gives the test plugin's manifest in <paramref name="folder"/> these <c>models</c>.</summary>
    private static void WriteModels(string folder, string models)
    {
        var manifest = Path.Combine(folder, PluginProtocol.ManifestFile);
        var json = File.ReadAllText(manifest);
        File.WriteAllText(manifest, json[..json.LastIndexOf('}')] + $",\"models\":{models}}}");
    }

    private static bool CanRead(string path)
    {
        try
        {
            File.OpenRead(path).Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private PluginTrust Check(string folder) =>
        _trust.Check("test", folder, PluginManifest.Load(folder).ExecutablePath(folder)).Trust;

    private void SaveConfig(DictumConfig config) =>
        new ConfigStore(_configFile, NullLog.Instance).Save(config with { General = config.General with { DownloadsDirectory = Downloads } });

    private DictumConfig LoadConfig() => new ConfigStore(_configFile, NullLog.Instance).Load();

    /// <summary>Runs <c>dictum plugins …</c> (or another command) on the test's config; the exit code, stdout and stderr.</summary>
    private async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        using var console = new ConsoleCapture();
        var full = args[0] is "stt" or "models" ? args : ["plugins", .. args];
        var code = await console.RunAsync([.. full, "--config", _configFile]);
        return (code, console.Out.ToString(), console.Error.ToString());
    }
}
