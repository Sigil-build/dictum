using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Core.Tests.Setup;

public sealed class ModelFilesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private AppPaths Paths => new(_dir.File("config"), _dir.File("data"));

    private static CatalogEntry PluginModel() => TestCatalog.Create().Get(TestCatalog.ModelId);

    [Fact]
    public void APluginModelLivesInItsPluginsFolder() =>
        Assert.Equal(Path.Combine(Paths.ModelsDirectory, "test", "test-model"), ModelFiles.Location(Paths, PluginModel()));

    [Fact]
    public void APluginModelIsInstalledOnlyWithEveryFileAtItsSize()
    {
        var entry = PluginModel();
        var targets = ModelFiles.Targets(Paths, entry);
        Assert.Equal(
            [Path.Combine(ModelFiles.Location(Paths, entry), "model.bin"), Path.Combine(ModelFiles.Location(Paths, entry), "tokens.txt")],
            targets.Select(t => t.Path));
        Directory.CreateDirectory(ModelFiles.Location(Paths, entry));

        File.WriteAllBytes(targets[0].Path, new byte[targets[0].File.Size]);
        Assert.False(ModelFiles.IsInstalled(Paths, entry));

        File.WriteAllBytes(targets[1].Path, new byte[targets[1].File.Size]);
        Assert.True(ModelFiles.IsInstalled(Paths, entry));

        File.WriteAllBytes(targets[1].Path, new byte[targets[1].File.Size + 1]);
        Assert.False(ModelFiles.IsInstalled(Paths, entry));
    }

    [Fact]
    public void AWhisperModelIsStillOneFileInTheModelsFolder()
    {
        var entry = Catalog.BuiltIn.Get(SetupPlanner.CpuModel);

        Assert.Equal(Paths.ResolveModel(entry.File), ModelFiles.Location(Paths, entry));
        Assert.Equal([Paths.ResolveModel(entry.File)], ModelFiles.Targets(Paths, entry).Select(t => t.Path));
    }
}
