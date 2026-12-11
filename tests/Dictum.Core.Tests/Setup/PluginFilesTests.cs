using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Core.Tests.Setup;

public sealed class PluginFilesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private AppPaths Paths => new AppPaths(_dir.File("config"), _dir.File("data")).WithDownloads(_dir.File("downloads"));

    private static CatalogPlugin Plugin(string version = TestCatalog.PluginVersion) =>
        TestCatalog.Create(version: version).FindPlugin(TestCatalog.PluginId)!;

    [Fact]
    public void APluginHasAFolderPerVersionAndItsArchiveBesideThem()
    {
        var plugin = Plugin();
        var archive = plugin.Archive(RuntimeIds.Current)!;

        Assert.Equal(Path.Combine(Paths.PluginsDirectory, "test", "1.0.0"), PluginFiles.Folder(Paths, plugin));
        Assert.Equal(Path.Combine(Paths.PluginsDirectory, "test", archive.File), PluginFiles.ArchivePath(Paths, plugin, archive));
    }

    [Fact]
    public void OnlyAVersionWithItsMarkerIsInstalled()
    {
        var plugin = Plugin();
        Directory.CreateDirectory(PluginFiles.Folder(Paths, plugin));
        Assert.False(PluginFiles.HasMarker(Paths, plugin));

        File.WriteAllText(Path.Combine(PluginFiles.Folder(Paths, plugin), PluginFiles.MarkerFile), "");

        Assert.True(PluginFiles.HasMarker(Paths, plugin));
        Assert.False(PluginFiles.HasMarker(Paths, Plugin("1.1.0")));
    }

    [Fact]
    public void InstalledVersionsListsMarkedFoldersOnly()
    {
        foreach (var version in new[] { "1.1.0", "0.9.0" })
        {
            var folder = PluginFiles.Folder(Paths, Plugin(version));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, PluginFiles.MarkerFile), "");
        }

        Directory.CreateDirectory(PluginFiles.Folder(Paths, Plugin("2.0.0")));
        Directory.CreateDirectory(Path.Combine(Paths.PluginsDirectory, "test", ".1.2.0.partial"));

        Assert.Equal(["0.9.0", "1.1.0"], PluginFiles.InstalledVersions(Paths, "test"));
        Assert.Empty(PluginFiles.InstalledVersions(Paths, "other"));
    }
}
