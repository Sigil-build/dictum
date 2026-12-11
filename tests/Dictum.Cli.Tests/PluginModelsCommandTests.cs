using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dictum.Cli.Output;
using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Plugins;
using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Cli.Tests;

/// <summary>
/// <c>dictum models pull | delete | list</c> for the models plugins run: one of Dictum's own, whose plugin comes from
/// the archive the catalog pins, and one a plugin the user added lists. Files come from <see cref="ServedFiles"/>.
/// </summary>
public sealed class PluginModelsCommandTests : IDisposable
{
    private static readonly byte[] ModelBytes = [1, 2, 3, 4];
    private static readonly byte[] TokenBytes = [5, 6];
    private static readonly byte[] OwnBytes = [9, 9, 9];

    private readonly TempDirectory _dir = new();
    private readonly ServedFiles _served = new();
    private readonly Catalog _savedCatalog = CliContext.Catalog;
    private readonly Func<HttpClient> _savedClient = CliContext.DownloadClient;
    private readonly string _configFile;
    private readonly CatalogFile _archive;

    public PluginModelsCommandTests(CliSandbox sandbox)
    {
        _configFile = sandbox.File($"models-{Guid.NewGuid():N}.json");
        var source = TestPlugins.Folder(_dir, folderName: "src");
        var (path, bytes) = TestPlugins.Archive(_dir, source, "test");
        _archive = TestCatalog.Served(Path.GetFileName(path), bytes);
        var model = TestCatalog.Served("model.bin", ModelBytes);
        var tokens = TestCatalog.Served("tokens.txt", TokenBytes);
        _served.Add(_archive.Url, bytes);
        _served.Add(model.Url, ModelBytes);
        _served.Add(tokens.Url, TokenBytes);
        _served.Add("https://example.test/own.bin", OwnBytes);

        CliContext.Catalog = TestCatalog.Create(_archive, [model, tokens]);
        CliContext.DownloadClient = _served.Client;
        Directory.CreateDirectory(Downloads);
        SaveConfig(new DictumConfig());
    }

    public void Dispose()
    {
        CliContext.Catalog = _savedCatalog;
        CliContext.DownloadClient = _savedClient;
        TestPlugins.EndAllIn(_dir);
        _served.Dispose();
        _dir.Dispose();
    }

    private string Downloads => _dir.File("downloads");

    private AppPaths Paths => AppPaths.FromEnvironment().WithDownloads(Downloads);

    private string PluginFolder => Path.Combine(Paths.PluginsDirectory, "test", "1.0.0");

    private string ModelFolder => Path.Combine(Paths.ModelsDirectory, "test", "test-model");

    [Fact]
    public async Task PullingAPluginModelInstallsItsPluginFirst()
    {
        var (code, output, error) = await RunAsync("models", "pull", "test-model");

        Assert.True(code == 0, error);
        Assert.Equal([_archive.Url, "https://example.test/model.bin", "https://example.test/tokens.txt"], _served.Requests);
        Assert.True(File.Exists(Path.Combine(PluginFolder, PluginFiles.MarkerFile)));
        Assert.Equal(ModelBytes, File.ReadAllBytes(Path.Combine(ModelFolder, "model.bin")));
        Assert.Equal(TokenBytes, File.ReadAllBytes(Path.Combine(ModelFolder, "tokens.txt")));
        Assert.Equal(ModelFolder, output.Trim());
    }

    [Fact]
    public async Task PullPrintsWhatItDownloadsAndFromWhere()
    {
        var (code, _, error) = await RunAsync("models", "pull", "test-model");

        Assert.True(code == 0, error);
        var lines = error.Split(Environment.NewLine);
        Assert.Contains(lines, l => l.StartsWith("Dictum will download ", StringComparison.Ordinal) && l.EndsWith(':'));
        Assert.Contains(lines, l => l.StartsWith("  Test plugin 1.0.0, ", StringComparison.Ordinal) && l.EndsWith(", from example.test", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  Test model, ", StringComparison.Ordinal) && l.EndsWith(", from example.test", StringComparison.Ordinal));
    }

    /// <summary>A plugin whose files are no longer those installed is downloaded and installed again, not run.</summary>
    [Fact]
    public async Task PullReinstallsAChangedPlugin()
    {
        await RunAsync("models", "pull", "test-model");
        File.AppendAllText(Path.Combine(PluginFolder, PluginProtocol.ManifestFile), " ");

        var (code, _, error) = await RunAsync("models", "pull", "test-model");

        Assert.True(code == 0, error);
        Assert.Equal(2, _served.Requests.Count(r => r == _archive.Url));
        var plugin = CliContext.Catalog.FindPlugin("test")!;
        Assert.Equal(PluginTrust.Confirmed, new PluginTrustStore(Paths.PluginTrustFile, NullLog.Instance).CheckOfficial("test", "1.0.0", PluginFolder).Trust);
        Assert.True(PluginFiles.HasMarker(Paths, plugin));
    }

    [Fact]
    public async Task PullingAYourOwnModelDownloadsIntoItsPluginsFolder()
    {
        var own = OwnPlugin();
        Assert.Equal(0, (await RunAsync("plugins", "add", own, "--yes")).Code);

        var (code, output, error) = await RunAsync("models", "pull", "mine/m1");

        Assert.True(code == 0, error);
        Assert.Equal(["https://example.test/own.bin"], _served.Requests);
        var folder = Path.Combine(Paths.ModelsDirectory, "mine", "m1");
        Assert.Equal(OwnBytes, File.ReadAllBytes(Path.Combine(folder, "own.bin")));
        Assert.Equal(folder, output.Trim());
    }

    [Fact]
    public async Task AYourOwnPluginThatChangedCannotPull()
    {
        var own = OwnPlugin();
        Assert.Equal(0, (await RunAsync("plugins", "add", own, "--yes")).Code);
        File.AppendAllText(PluginManifest.Load(own).ExecutablePath(own), "x");

        var (code, _, error) = await RunAsync("models", "pull", "mine/m1");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Empty(_served.Requests);
        Assert.Contains("Plugin mine changed since you added it (", error, StringComparison.Ordinal);
        Assert.Contains($"confirm it again with 'dictum plugins add \"{own}\"' before downloading its models.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingTheLastModelOfAPluginRemovesThePlugin()
    {
        Assert.Equal(0, (await RunAsync("models", "pull", "test-model")).Code);

        var (code, output, error) = await RunAsync("models", "delete", "test-model");

        Assert.True(code == 0, error);
        Assert.False(Directory.Exists(ModelFolder));
        Assert.False(Directory.Exists(Path.Combine(Paths.PluginsDirectory, "test")));
        Assert.Contains("Removed plugin Test 1.0.0, which no other model uses.", error, StringComparison.Ordinal);
        Assert.Equal(ModelFolder, output.Trim());
    }

    [Fact]
    public async Task DeletingAPluginModelAProfileUsesIsRefused()
    {
        Assert.Equal(0, (await RunAsync("models", "pull", "test-model")).Code);
        SaveConfig(new DictumConfig
        {
            Stt = { ["p"] = new PluginSttConfig { Plugin = "test", Model = "test-model" } },
            Profiles = [new ProfileConfig { Id = "talk", Stt = "p" }],
        });

        var (code, _, error) = await RunAsync("models", "delete", "test-model");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("test-model is used by profile(s) talk", error, StringComparison.Ordinal);
        Assert.True(Directory.Exists(ModelFolder));
        Assert.True(Directory.Exists(PluginFolder));
    }

    [Fact]
    public async Task ListShowsPluginModelsWithTheirPluginAndTheLanguageNote()
    {
        var own = OwnPlugin();
        Assert.Equal(0, (await RunAsync("plugins", "add", own, "--yes")).Code);

        var (_, json, _) = await RunAsync("models", "list", "--json");
        var (_, text, _) = await RunAsync("models", "list");

        var rows = JsonSerializer.Deserialize(json, CliJsonContext.Readable.ListModelJson)!;
        var catalogRow = Assert.Single(rows, r => r.Id == "test-model");
        Assert.Equal("plugin-model", catalogRow.Kind);
        Assert.Equal("test", catalogRow.Plugin);
        Assert.False(catalogRow.SetLanguage);
        Assert.True(catalogRow.InCatalog);
        var ownRow = Assert.Single(rows, r => r.Id == "mine/m1");
        Assert.Equal("mine", ownRow.Plugin);
        Assert.False(ownRow.InCatalog);
        Assert.Contains(text.Split(Environment.NewLine), l => l.Contains("test-model", StringComparison.Ordinal) && l.EndsWith(" · the language can't be set", StringComparison.Ordinal));
    }

    /// <summary>The test plugin as the user's own, <c>mine</c>, since <c>test</c> is the catalog's; its <c>plugin.json</c> lists model <c>m1</c>, one served file.</summary>
    private string OwnPlugin()
    {
        var models = new JsonArray(new JsonObject
        {
            ["id"] = "m1",
            ["title"] = "Own model",
            ["languages"] = new JsonArray("en"),
            ["files"] = new JsonArray(new JsonObject
            {
                ["file"] = "own.bin",
                ["url"] = "https://example.test/own.bin",
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(OwnBytes)),
                ["size"] = OwnBytes.Length,
            }),
        });
        return TestPlugins.Folder(_dir, id: "mine", folderName: "own", models: models);
    }

    private void SaveConfig(DictumConfig config) =>
        new ConfigStore(_configFile, NullLog.Instance).Save(config with { General = config.General with { DownloadsDirectory = Downloads } });

    private async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        using var console = new ConsoleCapture();
        var code = await console.RunAsync([.. args, "--config", _configFile]);
        return (code, console.Out.ToString(), console.Error.ToString());
    }
}
