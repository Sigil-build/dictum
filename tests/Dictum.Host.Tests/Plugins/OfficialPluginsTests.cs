using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Dictum.Core;
using Dictum.Plugins;
using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Host.Tests.Plugins;

public sealed class OfficialPluginsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ListLog _log = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private AppPaths Paths => new AppPaths(_dir.File("config"), _dir.File("data")).WithDownloads(_dir.File("downloads"));

    private OfficialPlugins Plugins() => new(Paths, new PluginTrustStore(Paths.PluginTrustFile, _log), _log);

    private string Staging(string version = "1.0.0") => Path.Combine(Paths.PluginsDirectory, "test", $".{version}.partial");

    /// <summary>The catalog's plugin for an archive built from a test plugin folder, the archive put where setup downloads it.</summary>
    private (CatalogPlugin Plugin, string Archive) Built(string id = "test", string manifestVersion = "1.0.0", string catalogVersion = "1.0.0")
    {
        var folder = TestPlugins.Folder(_dir, id: id, folderName: $"src-{id}-{manifestVersion}", version: manifestVersion);
        var (path, bytes) = TestPlugins.Archive(_dir, folder, $"test-{manifestVersion}");
        return Placed(Path.GetFileName(path), bytes, catalogVersion);
    }

    private (CatalogPlugin Plugin, string Archive) Placed(string name, byte[] bytes, string version = "1.0.0")
    {
        var plugin = TestCatalog.Create(archive: TestCatalog.Served(name, bytes), version: version).FindPlugin(TestCatalog.PluginId)!;
        var archive = PluginFiles.ArchivePath(Paths, plugin, plugin.Archive(RuntimeIds.Current)!);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        File.WriteAllBytes(archive, bytes);
        return (plugin, archive);
    }

    private void AssertLeftNothing(CatalogPlugin plugin)
    {
        Assert.False(Directory.Exists(PluginFiles.Folder(Paths, plugin)));
        Assert.False(Directory.Exists(Staging(plugin.Version)));
        Assert.False(PluginFiles.HasMarker(Paths, plugin));
    }

    [Fact]
    public async Task AnArchiveInstallsIntoItsVersionFolderWithTheMarkerLast()
    {
        var (plugin, archive) = Built();
        var plugins = Plugins();

        await plugins.InstallAsync(plugin, archive, _ct);

        var folder = Path.Combine(Paths.PluginsDirectory, "test", "1.0.0");
        Assert.True(File.Exists(Path.Combine(folder, "plugin.json")));
        Assert.True(File.Exists(Path.Combine(folder, PluginFiles.MarkerFile)));
        Assert.True(plugins.IsInstalled(plugin));
        Assert.False(File.Exists(archive));
        Assert.False(Directory.Exists(Staging()));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task OnLinuxTheExecutableCanRun()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux keeps an execute bit");
        var folder = TestPlugins.Folder(_dir, folderName: "src");
        var program = PluginManifest.Load(folder).ExecutablePath(folder);
        File.SetUnixFileMode(program, File.GetUnixFileMode(program) & ~(UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
        var (path, bytes) = TestPlugins.Archive(_dir, folder, "test");
        var (plugin, archive) = Placed(Path.GetFileName(path), bytes);

        await Plugins().InstallAsync(plugin, archive, _ct);

        var installed = PluginManifest.Load(PluginFiles.Folder(Paths, plugin)).ExecutablePath(PluginFiles.Folder(Paths, plugin));
        Assert.True(File.GetUnixFileMode(installed).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task AnArchiveOfAnotherPluginIsRefusedAndLeavesNothing()
    {
        var (plugin, archive) = Built(id: "other");

        var error = await Assert.ThrowsAsync<DownloadException>(() => Plugins().InstallAsync(plugin, archive, _ct));

        Assert.Equal("Could not install Test 1.0.0: the archive holds other 1.0.0.", error.Message);
        AssertLeftNothing(plugin);
    }

    [Fact]
    public async Task AnArchiveOfAnotherVersionIsRefused()
    {
        var (plugin, archive) = Built(manifestVersion: "0.9.0");

        var error = await Assert.ThrowsAsync<DownloadException>(() => Plugins().InstallAsync(plugin, archive, _ct));

        Assert.Equal("Could not install Test 1.0.0: the archive holds test 0.9.0.", error.Message);
        AssertLeftNothing(plugin);
    }

    [Fact]
    public async Task AnEntryOutsideTheFolderIsRefused()
    {
        var (name, bytes) = OperatingSystem.IsWindows()
            ? ("evil.zip", Zip(("plugin.json", "{}"), ("../evil.txt", "evil")))
            : ("evil.tar.gz", Tar(new PaxTarEntry(TarEntryType.RegularFile, "../evil.txt") { DataStream = Text("evil") }));
        var (plugin, archive) = Placed(name, bytes);

        var error = await Assert.ThrowsAsync<DownloadException>(() => Plugins().InstallAsync(plugin, archive, _ct));

        Assert.Equal("Could not install Test 1.0.0: the archive has an entry outside its folder (../evil.txt).", error.Message);
        Assert.False(File.Exists(Path.Combine(Paths.PluginsDirectory, "test", "evil.txt")));
        AssertLeftNothing(plugin);
    }

    [Fact]
    public async Task ATarMadeFromInsideItsFolderInstalls()
    {
        // tar -C <folder> -czf plugin.tar.gz . names the folder itself "." and every file "./<name>".
        var folder = TestPlugins.Folder(_dir, folderName: "src");
        var entries = new List<TarEntry> { new PaxTarEntry(TarEntryType.Directory, ".") };
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var name = "./" + Path.GetRelativePath(folder, file).Replace('\\', '/');
            entries.Add(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(File.ReadAllBytes(file)) });
        }

        var (plugin, archive) = Placed("dotted.tar.gz", Tar([.. entries]));
        var plugins = Plugins();

        await plugins.InstallAsync(plugin, archive, _ct);

        Assert.True(plugins.IsInstalled(plugin));
    }

    [Fact]
    public async Task ALinkInATarArchiveIsRefused()
    {
        var bytes = Tar(
            new PaxTarEntry(TarEntryType.RegularFile, "plugin.json") { DataStream = Text("{}") },
            new PaxTarEntry(TarEntryType.SymbolicLink, "lib") { LinkName = "/etc" });
        var (plugin, archive) = Placed("linked.tar.gz", bytes);

        var error = await Assert.ThrowsAsync<DownloadException>(() => Plugins().InstallAsync(plugin, archive, _ct));

        Assert.EndsWith("holds a link (lib).", error.Message, StringComparison.Ordinal);
        AssertLeftNothing(plugin);
    }

    [Fact]
    public async Task AChangedFileMakesThePluginNotInstalled()
    {
        var (plugin, archive) = Built();
        var plugins = Plugins();
        await plugins.InstallAsync(plugin, archive, _ct);

        File.AppendAllText(Path.Combine(PluginFiles.Folder(Paths, plugin), "plugin.json"), " ");

        Assert.False(plugins.IsInstalled(plugin));
        Assert.Equal(new PluginTrustResult(PluginTrust.Changed, "plugin.json"), plugins.Check(plugin));
    }

    [Fact]
    public async Task InstallingANewVersionRemovesTheOldOne()
    {
        var (old, oldArchive) = Built();
        var plugins = Plugins();
        await plugins.InstallAsync(old, oldArchive, _ct);
        var (next, nextArchive) = Built(manifestVersion: "1.1.0", catalogVersion: "1.1.0");

        await plugins.InstallAsync(next, nextArchive, _ct);

        Assert.Equal(["1.1.0"], Directory.GetDirectories(Path.Combine(Paths.PluginsDirectory, "test")).Select(Path.GetFileName));
        Assert.True(plugins.IsInstalled(next));
        Assert.Equal(PluginTrust.NotConfirmed, plugins.Check(old).Trust);
    }

    [Fact]
    public async Task RemoveDeletesTheFolderAndTheRecord()
    {
        var (plugin, archive) = Built();
        var plugins = Plugins();
        await plugins.InstallAsync(plugin, archive, _ct);

        plugins.Remove("test");

        Assert.False(Directory.Exists(Path.Combine(Paths.PluginsDirectory, "test")));
        Assert.Equal(PluginTrust.NotConfirmed, plugins.Check(plugin).Trust);
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return memory.ToArray();
    }

    private static byte[] Tar(params TarEntry[] entries)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            foreach (var entry in entries)
            {
                tar.WriteEntry(entry);
            }
        }

        return memory.ToArray();
    }
}
