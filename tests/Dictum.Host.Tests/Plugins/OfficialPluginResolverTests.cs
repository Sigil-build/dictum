using Dictum.Core;
using Dictum.Core.Audio;
using Dictum.Core.Configuration;
using Dictum.Core.Stt;
using Dictum.Plugins;
using Dictum.Setup;
using Dictum.Testing;
using Dictum.TestPlugin;

namespace Dictum.Host.Tests.Plugins;

/// <summary>A speech provider on one of Dictum's own plugins: the pinned version, installed from its archive, and a catalog model.</summary>
public sealed class OfficialPluginResolverTests : IAsyncDisposable
{
    private static readonly byte[] ModelBytes = [1, 2, 3, 4];
    private static readonly byte[] TokenBytes = [5, 6];

    private readonly TempDirectory _dir = new();
    private readonly ListLog _log = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private Catalog _catalog = TestCatalog.Create();

    public async ValueTask DisposeAsync()
    {
        TestPlugins.EndAllIn(_dir);
        await Task.Yield();
        _dir.Dispose();
    }

    private AppPaths Paths => new AppPaths(_dir.File("config"), _dir.File("data")).WithDownloads(_dir.File("downloads"));

    private PluginTrustStore Trust => new(Paths.PluginTrustFile, _log);

    private CatalogPlugin Plugin => _catalog.FindPlugin(TestCatalog.PluginId)!;

    private CatalogEntry Model => _catalog.Get(TestCatalog.ModelId);

    private PluginResolver Resolver(IReadOnlyDictionary<string, PluginRegistration>? registrations = null) =>
        new(Paths, registrations ?? new Dictionary<string, PluginRegistration>(), _catalog, Trust);

    private static PluginSttConfig Config(string model = TestCatalog.ModelId) => new() { Plugin = TestCatalog.PluginId, Model = model };

    /// <summary>Installs the test plugin as the catalog's plugin <c>test</c>, from an archive of it, the way setup does.</summary>
    private async Task InstallAsync(TestPluginBehaviour? behaviour = null)
    {
        var folder = TestPlugins.Folder(_dir, folderName: "src", behaviour: behaviour);
        var (path, bytes) = TestPlugins.Archive(_dir, folder, "test");
        _catalog = TestCatalog.Create(
            archive: TestCatalog.Served(Path.GetFileName(path), bytes),
            modelFiles: [TestCatalog.Served("model.bin", ModelBytes), TestCatalog.Served("tokens.txt", TokenBytes)]);
        var archive = PluginFiles.ArchivePath(Paths, Plugin, Plugin.Archive(RuntimeIds.Current)!);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        File.Copy(path, archive);
        await new OfficialPlugins(Paths, Trust, _log).InstallAsync(Plugin, archive, _ct);
    }

    private void PlaceModel(bool complete = true)
    {
        var targets = ModelFiles.Targets(Paths, Model);
        Directory.CreateDirectory(ModelFiles.Location(Paths, Model));
        File.WriteAllBytes(targets[0].Path, ModelBytes);
        File.WriteAllBytes(complete ? targets[1].Path : FileDownloader.PartialPath(targets[1].Path), complete ? TokenBytes : TokenBytes[..1]);
    }

    private PluginUnavailableException Refused(PluginSttConfig? config = null) =>
        Assert.Throws<PluginUnavailableException>(() => Resolver().Resolve(config ?? Config()));

    [Fact]
    public async Task AnOfficialPluginResolvesToItsPinnedVersion()
    {
        await InstallAsync();
        PlaceModel();

        var launch = Resolver().Resolve(Config());

        Assert.Equal(Path.Combine(Paths.PluginsDirectory, "test", "1.0.0"), launch.Folder);
        Assert.True(launch.Official);
        Assert.Equal(Path.Combine(Paths.ModelsDirectory, "test", "test-model"), launch.Model);
    }

    [Fact]
    public void AnOfficialPluginThatIsNotInstalledSaysHowToGetIt()
    {
        var error = Refused();

        Assert.Equal("Plugin Test is not installed.", error.Message);
        Assert.Equal("Run 'dictum models pull test-model'.", error.Hint);
    }

    [Fact]
    public void AnOutdatedOfficialPluginNamesBothVersions()
    {
        var old = Path.Combine(Paths.PluginsDirectory, "test", "0.9.0");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, PluginFiles.MarkerFile), "");

        var error = Refused();

        Assert.Equal("Plugin Test 0.9.0 is outdated; this Dictum needs 1.0.0.", error.Message);
        Assert.Equal("Run 'dictum models pull test-model'.", error.Hint);
    }

    [Fact]
    public async Task AChangedOfficialPluginIsNotStarted()
    {
        await InstallAsync();
        PlaceModel();
        File.AppendAllText(Path.Combine(PluginFiles.Folder(Paths, Plugin), "plugin.json"), " ");

        var error = Refused();

        Assert.Equal("Plugin Test changed since Dictum installed it (plugin.json).", error.Message);
        Assert.Equal("Run 'dictum models pull test-model' to download it again.", error.Hint);
    }

    [Fact]
    public async Task ACatalogModelThatIsNotDownloadedSaysHowToGetIt()
    {
        await InstallAsync();

        var error = Refused();

        Assert.Equal("Model test-model is not downloaded.", error.Message);
        Assert.Equal("Run 'dictum models pull test-model'.", error.Hint);
    }

    [Fact]
    public async Task AHalfDownloadedModelIsNotDownloaded()
    {
        await InstallAsync();
        PlaceModel(complete: false);

        Assert.Equal("Model test-model is not downloaded.", Refused().Message);
    }

    [Fact]
    public async Task ARegistrationWinsOverAnOfficialPluginOfTheSameId()
    {
        await InstallAsync();
        var own = TestPlugins.Folder(_dir, folderName: "mine");
        var model = TestPlugins.Model(_dir, new TestPluginBehaviour());

        var launch = Resolver(new Dictionary<string, PluginRegistration> { ["test"] = new() { Path = own } }).Resolve(Config(model));

        Assert.Equal(own, launch.Folder);
        Assert.False(launch.Official);
    }

    [Fact(Timeout = TestTimeout.Generous)]
    public async Task AnInstalledOfficialPluginTranscribes()
    {
        await InstallAsync(new TestPluginBehaviour { Text = "from the official plugin" });
        PlaceModel();
        await using var host = new PluginHost(Trust, PlatformFactory.CreateProcessGroups(), _log);
        using var provider = new PluginStt("p", Config(), Resolver(), host, new ConfigValueResolver(new FakeSecrets()), _log);

        var transcript = await provider.TranscribeAsync(new AudioClip(new float[AudioClip.WhisperSampleRate / 10]), new SttRequest("en", null), TestContext.Current.CancellationToken);

        Assert.Equal("from the official plugin", transcript.Text);
    }

    /// <summary>
    /// Checked again when the program starts, not only when the provider is made: a restart can come long after a
    /// file changed. The hint names no model, since the instance does not know which one led to it.
    /// </summary>
    [Fact(Timeout = TestTimeout.Generous)]
    public async Task AnOfficialPluginChangedAfterItsLaunchWasResolvedNeverStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        await InstallAsync();
        PlaceModel();
        var launch = Resolver().Resolve(Config());
        File.AppendAllText(launch.Executable, "x");
        await using var host = new PluginHost(Trust, PlatformFactory.CreateProcessGroups(), _log);
        using var lease = host.Acquire(launch);

        var error = await Assert.ThrowsAsync<PluginUnavailableException>(() => lease.Instance.ReadyAsync(ct));

        Assert.Equal($"Plugin Test changed since Dictum installed it ({Path.GetFileName(launch.Executable)}).", error.Message);
        Assert.Equal("Download it again with 'dictum models pull'.", error.Hint);
        Assert.False(TestPlugins.RunsIn(_dir), "the changed plugin runs");
    }
}
