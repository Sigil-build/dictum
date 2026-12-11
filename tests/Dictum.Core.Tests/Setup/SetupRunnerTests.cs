using System.Net;
using System.Security.Cryptography;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Core.Tests.Setup;

public sealed class SetupRunnerTests : IDisposable
{
    private static readonly byte[] Data = [.. Enumerable.Range(0, 3000).Select(i => (byte)(i * 3))];
    private readonly TempDirectory _dir = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private AppPaths Paths => new(_dir.File("config"), _dir.File("data"));

    private ConfigStore Store => new(Paths.ConfigFile, NullLog.Instance);

    [Fact]
    public async Task DownloadsMissingFilesThenSavesTheConfig()
    {
        var http = new FakeHttpHandler().Respond(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        var events = new List<SetupEvent>();

        await Runner(http).RunAsync(new SetupPlan(DefaultConfig.Create(), [Entry()]), Store, long.MaxValue, new SyncProgress<SetupEvent>(events.Add), _ct);

        Assert.Equal(Data, File.ReadAllBytes(Paths.ResolveModel("test.bin")));
        Assert.True(Store.Exists);
        Assert.IsType<DownloadStarted>(events[0]);
        Assert.IsType<DownloadFinished>(events[^2]);
        Assert.Equal(new ConfigSaved(Paths.ConfigFile), events[^1]);
    }

    [Fact]
    public async Task NotEnoughSpaceFailsBeforeAnyRequest()
    {
        var http = new FakeHttpHandler();

        var ex = await Assert.ThrowsAsync<DownloadException>(() =>
            Runner(http).RunAsync(new SetupPlan(DefaultConfig.Create(), [Entry()]), Store, freeDiskBytes: 1000, null, _ct));

        Assert.Contains("disk space", ex.Message);
        Assert.Empty(http.Requests);
        Assert.False(Store.Exists);
    }

    // An unplugged drive: the download must neither create the folder nor fall back to the data folder.
    [Fact]
    public async Task DownloadAsyncRefusesAMissingFolder()
    {
        var gone = _dir.File("gone");
        var http = new FakeHttpHandler().Respond(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        var runner = new SetupRunner(new FileDownloader(http.Client(), [TimeSpan.Zero]), Paths.WithDownloads(gone), Catalog.BuiltIn, new RecordingInstaller());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => runner.DownloadAsync([Entry()], long.MaxValue, null, _ct));

        Assert.Equal(DownloadsFolder.MissingMessage(gone), ex.Message);
        Assert.Equal(
            $"The downloads folder {gone} is not available. Connect the drive, or choose another folder: Settings → Models → Change…, or 'dictum models folder <path>'.",
            ex.Message);
        Assert.False(Directory.Exists(gone));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task FailedDownloadLeavesTheConfigUntouched()
    {
        Store.Save(DefaultConfig.Create() with { Profiles = [] });
        var before = File.ReadAllText(Paths.ConfigFile);
        var http = new FakeHttpHandler().Respond(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<DownloadException>(() =>
            Runner(http).RunAsync(new SetupPlan(DefaultConfig.Create(), [Entry()]), Store, long.MaxValue, null, _ct));

        Assert.Equal(before, File.ReadAllText(Paths.ConfigFile));
    }

    [Fact]
    public async Task InstalledFilesAreSkipped()
    {
        Directory.CreateDirectory(Paths.ModelsDirectory);
        File.WriteAllBytes(Paths.ResolveModel("test.bin"), Data);
        var http = new FakeHttpHandler();

        await Runner(http).DownloadAsync([Entry()], long.MaxValue, null, _ct);

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task InvalidConfigIsNotSaved()
    {
        var broken = DefaultConfig.Create();
        broken.Profiles[0] = broken.Profiles[0] with { Stt = "missing" };

        await Assert.ThrowsAsync<ConfigException>(() =>
            Runner(new FakeHttpHandler()).RunAsync(new SetupPlan(broken, []), Store, long.MaxValue, null, _ct));

        Assert.False(Store.Exists);
    }

    [Fact]
    public async Task BeforeSaveRunsAfterTheDownloadsAndBeforeTheConfigIsWritten()
    {
        var http = new FakeHttpHandler().Respond(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        (bool Downloaded, bool Saved)? seen = null;

        await Runner(http).RunAsync(new SetupPlan(DefaultConfig.Create(), [Entry()]), Store, long.MaxValue, null, _ct, beforeSave: _ =>
        {
            seen = (File.Exists(Paths.ResolveModel("test.bin")), Store.Exists);
            return Task.CompletedTask;
        });

        Assert.Equal((true, false), seen);
        Assert.True(Store.Exists);
    }

    [Fact]
    public async Task BeforeSaveIsSkippedWhenADownloadFails()
    {
        var http = new FakeHttpHandler().Respond(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var called = false;

        await Assert.ThrowsAsync<DownloadException>(() =>
            Runner(http).RunAsync(new SetupPlan(DefaultConfig.Create(), [Entry()]), Store, long.MaxValue, null, _ct, beforeSave: _ =>
            {
                called = true;
                return Task.CompletedTask;
            }));

        Assert.False(called);
    }

    [Fact]
    public async Task BeforeSaveIsSkippedWhenTheConfigIsInvalid()
    {
        var broken = DefaultConfig.Create();
        broken.Profiles[0] = broken.Profiles[0] with { Stt = "missing" };
        var called = false;

        await Assert.ThrowsAsync<ConfigException>(() =>
            Runner(new FakeHttpHandler()).RunAsync(new SetupPlan(broken, []), Store, long.MaxValue, null, _ct, beforeSave: _ =>
            {
                called = true;
                return Task.CompletedTask;
            }));

        Assert.False(called);
    }

    [Theory]
    [InlineData(874188075L, "874 MB")]
    [InlineData(885098L, "0.9 MB")]
    [InlineData(2489893728L, "2.5 GB")]
    public void FormatsSizesInDecimalUnits(long bytes, string expected) =>
        Assert.Equal(expected, SetupRunner.Format(bytes));

    private SetupRunner Runner(FakeHttpHandler http, Catalog? catalog = null, RecordingInstaller? installer = null) =>
        new(new FileDownloader(http.Client(), [TimeSpan.Zero]), Paths, catalog ?? Catalog.BuiltIn, installer ?? new RecordingInstaller());

    private static readonly byte[] ArchiveBytes = [9, 8, 7, 6];
    private static readonly byte[] ModelBytes = [1, 2, 3, 4, 5];
    private static readonly byte[] TokenBytes = [6, 7];

    private static Catalog PluginCatalog(string? rid = null)
    {
        var catalog = TestCatalog.Create(
            archive: TestCatalog.Served("test.zip", ArchiveBytes),
            modelFiles: [TestCatalog.Served("model.bin", ModelBytes), TestCatalog.Served("tokens.txt", TokenBytes)]);
        return rid is null ? catalog : Catalog.Parse(CatalogWithRid(rid));
    }

    /// <summary>The plugin catalog with its one archive keyed by another system.</summary>
    private static string CatalogWithRid(string rid)
    {
        var plugin = TestCatalog.Create().FindPlugin(TestCatalog.PluginId)!;
        var archive = plugin.Archive(RuntimeIds.Current)!;
        return $$"""
            { "version": 2,
              "entries": [ { "id": "test-model", "kind": "plugin-model", "plugin": "test", "title": "Test model", "languages": ["en"],
                             "licence": { "name": "MIT", "url": "https://example.test" },
                             "files": [ { "file": "model.bin", "url": "https://example.test/model.bin", "sha256": "{{archive.Sha256}}", "size": 3 } ] } ],
              "plugins": [ { "id": "test", "title": "Test", "version": "1.0.0", "licence": { "name": "MIT", "url": "https://example.test" },
                             "archives": { "{{rid}}": { "file": "a.zip", "url": "https://example.test/a.zip", "sha256": "{{archive.Sha256}}", "size": 3 } } } ] }
            """;
    }

    /// <summary>Serves each URL its bytes, in whatever order they are asked for.</summary>
    private static FakeHttpHandler Serving(int requests)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["https://example.test/test.zip"] = ArchiveBytes,
            ["https://example.test/model.bin"] = ModelBytes,
            ["https://example.test/tokens.txt"] = TokenBytes,
        };
        var http = new FakeHttpHandler();
        for (var i = 0; i < requests; i++)
        {
            http.Respond(r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[r.RequestUri!.ToString()]) });
        }

        return http;
    }

    [Fact]
    public async Task ThePluginArchiveComesBeforeTheModelFiles()
    {
        var catalog = PluginCatalog();
        var installer = new RecordingInstaller();
        var http = Serving(3);
        var entry = catalog.Get(TestCatalog.ModelId);

        await Runner(http, catalog, installer).DownloadAsync([entry], long.MaxValue, null, _ct);

        Assert.Equal(
            ["https://example.test/test.zip", "https://example.test/model.bin", "https://example.test/tokens.txt"],
            http.Requests.Select(r => r.Request.RequestUri!.ToString()));
        var plugin = catalog.FindPlugin(TestCatalog.PluginId)!;
        Assert.Equal([(plugin.Id, PluginFiles.ArchivePath(Paths, plugin, plugin.Archive(RuntimeIds.Current)!))], installer.Installed);
        Assert.True(ModelFiles.IsInstalled(Paths, entry));
    }

    [Fact]
    public async Task AnInstalledPluginIsNotFetchedAgain()
    {
        var catalog = PluginCatalog();
        var installer = new RecordingInstaller(installed: true);
        var http = Serving(2);

        await Runner(http, catalog, installer).DownloadAsync([catalog.Get(TestCatalog.ModelId)], long.MaxValue, null, _ct);

        Assert.Equal(["https://example.test/model.bin", "https://example.test/tokens.txt"], http.Requests.Select(r => r.Request.RequestUri!.ToString()));
        Assert.Empty(installer.Installed);
    }

    [Fact]
    public async Task TheSpaceCheckCountsThePluginArchive()
    {
        var catalog = PluginCatalog();
        var entry = catalog.Get(TestCatalog.ModelId);
        var http = new FakeHttpHandler();
        var free = SetupRunner.NeededBytes(Paths, [entry]);

        await Assert.ThrowsAsync<DownloadException>(() => Runner(http, catalog).DownloadAsync([entry], free, null, _ct));

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task APluginWithoutABuildForThisSystemIsRefused()
    {
        var catalog = PluginCatalog(rid: "other-rid");
        var http = new FakeHttpHandler();

        var error = await Assert.ThrowsAsync<DownloadException>(() =>
            Runner(http, catalog).DownloadAsync([catalog.Get(TestCatalog.ModelId)], long.MaxValue, null, _ct));

        Assert.Equal($"Test has no build for {RuntimeIds.Current}.", error.Message);
        Assert.Empty(http.Requests);
    }

    /// <summary>
    /// The model is in place but its plugin is not, as after an update that pins a newer plugin: the plan lists only the
    /// plugin, and the run installs it, not just the model files there are none of.
    /// </summary>
    [Fact]
    public async Task APlanWithOnlyAPluginToInstallInstallsIt()
    {
        var catalog = PluginCatalog();
        var installer = new RecordingInstaller();
        var http = Serving(1);
        var plugin = catalog.FindPlugin(TestCatalog.PluginId)!;

        await Runner(http, catalog, installer).RunAsync(new SetupPlan(DefaultConfig.Create(), [], [plugin]), Store, long.MaxValue, null, _ct);

        Assert.Equal(["https://example.test/test.zip"], http.Requests.Select(r => r.Request.RequestUri!.ToString()));
        Assert.Equal([plugin.Id], installer.Installed.Select(i => i.Id));
    }

    /// <summary>Records each install and then counts the plugin as installed.</summary>
    private sealed class RecordingInstaller(bool installed = false) : IPluginInstaller
    {
        private bool _installed = installed;

        public List<(string Id, string Archive)> Installed { get; } = [];

        public bool IsInstalled(CatalogPlugin plugin) => _installed;

        public Task InstallAsync(CatalogPlugin plugin, string archive, CancellationToken ct)
        {
            Assert.True(File.Exists(archive));
            Installed.Add((plugin.Id, archive));
            _installed = true;
            return Task.CompletedTask;
        }
    }

    private static CatalogEntry Entry() => new(
        "test",
        CatalogKind.Whisper,
        "Test model",
        [new CatalogFile(
            "test.bin",
            "https://huggingface.co/x/y/resolve/0000000000000000000000000000000000000000/test.bin",
            Convert.ToHexStringLower(SHA256.HashData(Data)),
            Data.Length)],
        new CatalogLicence("MIT", "https://example.com"),
        ["*"]);

    // The wizard checks the space for the whole set before anything starts.
    [Fact]
    public void TheNeededSpaceCountsOnlyMissingFiles()
    {
        Assert.Equal((long)(Data.Length * 1.1) + SetupRunner.SpareBytes, SetupRunner.NeededBytes(Paths, [Entry()]));

        Directory.CreateDirectory(Paths.ModelsDirectory);
        File.WriteAllBytes(Paths.ResolveModel("test.bin"), Data);

        Assert.Equal(0, SetupRunner.NeededBytes(Paths, [Entry()]));
    }
}
