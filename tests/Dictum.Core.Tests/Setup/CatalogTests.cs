using System.Text.RegularExpressions;
using Dictum.Core.Configuration;
using Dictum.Setup;

namespace Dictum.Core.Tests.Setup;

public partial class CatalogTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly Catalog BuiltIn = Catalog.BuiltIn;

    [Fact]
    public void EverySpeechModelHasARelativeCostThatGrowsWithTheModel()
    {
        var speech = BuiltIn.Entries.Where(e => e.Kind == CatalogKind.Whisper).ToList();

        Assert.All(speech, e => Assert.True(e.RelativeCost > 0, $"{e.Id} has no relativeCost"));
        Assert.True(BuiltIn.Get("whisper-small-q8").RelativeCost < BuiltIn.Get("whisper-medium-q8").RelativeCost);
        Assert.True(BuiltIn.Get("whisper-medium-q8").RelativeCost < BuiltIn.Get("whisper-large-v3-turbo-q8").RelativeCost);
        Assert.Null(BuiltIn.Get("vad-silero-6.2").RelativeCost);
    }

    [Fact]
    public void BuiltInCatalogHasSpeechModelsForEveryTierAndOneVadModel()
    {
        Assert.Contains(BuiltIn.Entries, e => e is { Kind: CatalogKind.Whisper, Tier: CatalogTier.Gpu, Hidden: false });
        Assert.Contains(BuiltIn.Entries, e => e is { Kind: CatalogKind.Whisper, Tier: CatalogTier.Cpu, Hidden: false });
        Assert.Single(BuiltIn.Entries, e => e.Kind == CatalogKind.Vad);
    }

    [Fact]
    public void TheConfigsDefaultVadModelIsTheCatalogsVadFile() =>
        Assert.Equal(SetupPlanner.VadId, BuiltIn.ForFile(WhisperLocalSttConfig.DefaultVadModel)?.Id);

    // 'dictum config init' writes DefaultConfig and tells you to pull the CPU model, so the two must name the same file.
    [Fact]
    public void TheStarterConfigsModelIsTheCatalogsCpuModel() =>
        Assert.Equal(SetupPlanner.CpuModel, BuiltIn.ForFile(DefaultConfig.DefaultModel)?.Id);

    [Fact]
    public void IdsAndFilesAreUnique()
    {
        Assert.Equal(BuiltIn.Entries.Count, BuiltIn.Entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var singleFiles = BuiltIn.Entries.Where(e => e.Kind is CatalogKind.Whisper or CatalogKind.Vad).ToList();
        Assert.Equal(singleFiles.Count, singleFiles.Select(e => e.File).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void EveryEntryIsPinnedAndVerifiable()
    {
        Assert.All(BuiltIn.Entries, e =>
        {
            Assert.NotEmpty(e.Files);
            Assert.All(e.Files, f =>
            {
                var uri = new Uri(f.Url);
                Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
                Assert.Equal("huggingface.co", uri.Host);
                Assert.Matches(PinnedHuggingFacePath(), uri.AbsolutePath);
                Assert.EndsWith("/" + f.File, uri.AbsolutePath, StringComparison.Ordinal);
                Assert.Matches(Sha256(), f.Sha256);
                Assert.True(f.Size > 0);
            });
            Assert.NotEmpty(e.Languages);
            Assert.False(string.IsNullOrWhiteSpace(e.Licence.Name));
        });
    }

    [Fact]
    public void EveryPluginArchiveIsPinnedToItsRelease() => Assert.Empty(PluginPinProblems(BuiltIn));

    [Fact]
    public void ThePinRulesCatchAnArchiveOffItsRelease()
    {
        Assert.Empty(PluginPinProblems(Sample(PinnedArchives("good", "1.2.0"), version: "1.2.0")));

        var problems = PluginPinProblems(Sample($$"""
            { "win-x64": { "file": "x.zip", "url": "https://example.com/x.zip", "sha256": "{{Hash}}", "size": 10 },
              "linux-x64": {{PinnedArchive("bad", "1.2.0", "linux-x64", "tar.gz")}} }
            """, id: "bad", version: "1.2.0"));

        Assert.Contains(problems, p => p.Contains("bad", StringComparison.Ordinal));
        Assert.Single(problems);
    }

    [Fact]
    public void ParseRefusesAnotherVersion()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Catalog.Parse("""{"version":1,"entries":[]}"""));

        Assert.Contains("version 1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("version 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRefusesAPluginModelWithoutItsPlugin()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Catalog.Parse($$"""
            { "version": 2, "entries": [ {{PluginModel("m", "ghost")}} ] }
            """));

        Assert.Contains("ghost", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRefusesAWhisperEntryWithTwoFiles() =>
        Assert.Throws<InvalidDataException>(() => Catalog.Parse($$"""
            { "version": 2, "entries": [
              { "id": "w", "kind": "whisper", "title": "W", "languages": ["*"], "licence": { "name": "MIT", "url": "https://example.com" },
                "files": [ {{FileJson("a.bin")}}, {{FileJson("b.bin")}} ] } ] }
            """));

    [Fact]
    public void ForFileSkipsPluginModels()
    {
        var catalog = Sample(PinnedArchives("p", "1.0.0"), id: "p", modelFile: "model.bin");

        Assert.Null(catalog.ForFile("model.bin"));
        Assert.Equal("m", catalog.Find("m")?.Id);
    }

    [Fact]
    public void FindsPluginsAndTheirModels()
    {
        var catalog = Sample(PinnedArchives("p", "1.0.0"), id: "p");

        Assert.Equal("1.0.0", catalog.FindPlugin("p")?.Version);
        Assert.Null(catalog.FindPlugin("P"));
        Assert.Equal(["m"], catalog.ModelsOf("p").Select(e => e.Id));
        Assert.Equal(["p"], catalog.PluginsFor([catalog.Get("m"), catalog.Get("m")]).Select(p => p.Id));
        Assert.Equal(CatalogKind.PluginModel, catalog.Get("m").Kind);
        Assert.False(catalog.Get("m").SetLanguage);
    }

    /// <summary>
    /// A model a plugin the user added lists may name a plugin id the catalog also has; it brings no catalog plugin,
    /// since the user's own plugin runs it.
    /// </summary>
    [Fact]
    public void PluginsForCountsOnlyTheCatalogsOwnModels()
    {
        var catalog = Sample(PinnedArchives("p", "1.0.0"), id: "p");
        var own = catalog.Get("m") with { Id = "own", Title = "Own" };

        Assert.Empty(catalog.PluginsFor([own]));
    }

    [Fact]
    public void UnderstandsAListOnlyWhenItKnowsEveryCode()
    {
        var model = Sample(PinnedArchives("p", "1.0.0"), id: "p").Get("m");

        Assert.True(model.Understands("en, de"));
        Assert.True(model.Understands("de"));
        Assert.False(model.Understands("en, uk"));
        Assert.False(model.Understands("uk"));
    }

    [Fact]
    public void OnAutoAModelOfSeveralLanguagesIsUnderstoodAndAnEnglishOnlyOneIsNot()
    {
        var model = Sample(PinnedArchives("p", "1.0.0"), id: "p").Get("m");

        Assert.True(model.Understands(LanguageList.Auto));
        Assert.True(model.Understands(null));
        Assert.False(BuiltIn.Get(Catalog.TinyEnglishModel).Understands(LanguageList.Auto));
        Assert.True(BuiltIn.Get(Catalog.TinyEnglishModel).Understands("en"));
        Assert.True(BuiltIn.Get(SetupPlanner.CpuModel).Understands("uk, en"));
    }

    [Fact]
    public void TheEntriesCodeNamesAreInTheCatalog()
    {
        Assert.All([SetupPlanner.GpuModel, Catalog.MediumModel, SetupPlanner.CpuModel, Catalog.TinyEnglishModel], id =>
            Assert.Equal(CatalogKind.Whisper, BuiltIn.Find(id)?.Kind));
        Assert.Equal(CatalogKind.Vad, BuiltIn.Find(SetupPlanner.VadId)?.Kind);
    }

    [Fact]
    public void FindsEntriesByIdAndByFileName()
    {
        Assert.Equal("ggml-small-q8_0.bin", BuiltIn.Get("WHISPER-SMALL-Q8").File);
        Assert.Equal("whisper-small-q8", BuiltIn.ForFile("ggml-small-q8_0.bin")!.Id);
        Assert.Null(BuiltIn.Find("nope"));
        Assert.Null(BuiltIn.ForFile("other.bin"));
    }

    [Fact]
    public void UnknownIdIsAConfigErrorListingVisibleModels()
    {
        var ex = Assert.Throws<ConfigException>(() => BuiltIn.Get("nope"));

        Assert.Contains("whisper-small-q8", ex.Message);
        Assert.DoesNotContain("whisper-tiny-en", ex.Message);
    }

    /// <summary>What keeps an official plugin's archives on its own release: exactly win-x64 and linux-x64, each at its release URL, hashed and sized.</summary>
    private static List<string> PluginPinProblems(Catalog catalog)
    {
        var problems = new List<string>();
        foreach (var plugin in catalog.Plugins)
        {
            if (!plugin.Archives.Keys.Order(StringComparer.Ordinal).SequenceEqual(["linux-x64", "win-x64"]))
            {
                problems.Add($"{plugin.Id}: archives for {string.Join(", ", plugin.Archives.Keys)}");
            }

            foreach (var (rid, archive) in plugin.Archives)
            {
                var ext = rid == "win-x64" ? "zip" : "tar.gz";
                var name = $"dictum-plugin-{plugin.Id}-{plugin.Version}-{rid}.{ext}";
                var url = $"https://github.com/Sigil-build/dictum/releases/download/plugin-{plugin.Id}-v{plugin.Version}/{name}";
                if (archive.Url != url || !Sha256().IsMatch(archive.Sha256) || archive.Size <= 0)
                {
                    problems.Add($"{plugin.Id} {rid}: {archive.Url}");
                }
            }
        }

        return problems;
    }

    private static string PinnedArchive(string id, string version, string rid, string ext)
    {
        var name = $"dictum-plugin-{id}-{version}-{rid}.{ext}";
        return $$"""{ "file": "{{name}}", "url": "https://github.com/Sigil-build/dictum/releases/download/plugin-{{id}}-v{{version}}/{{name}}", "sha256": "{{Hash}}", "size": 10 }""";
    }

    private static string PinnedArchives(string id, string version) =>
        $$"""{ "win-x64": {{PinnedArchive(id, version, "win-x64", "zip")}}, "linux-x64": {{PinnedArchive(id, version, "linux-x64", "tar.gz")}} }""";

    private static string FileJson(string name) =>
        $$"""{ "file": "{{name}}", "url": "https://example.com/{{name}}", "sha256": "{{Hash}}", "size": 10 }""";

    private static string PluginModel(string id, string plugin, string file = "model.onnx") => $$"""
        { "id": "{{id}}", "kind": "plugin-model", "plugin": "{{plugin}}", "title": "M", "languages": ["en", "de"],
          "setLanguage": false, "prompt": false, "licence": { "name": "MIT", "url": "https://example.com" },
          "files": [ {{FileJson(file)}}, {{FileJson("tokens.txt")}} ] }
        """;

    private static Catalog Sample(string archives, string id = "good", string version = "1.0.0", string modelFile = "model.onnx") => Catalog.Parse($$"""
        { "version": 2,
          "entries": [ {{PluginModel("m", id, modelFile)}} ],
          "plugins": [ { "id": "{{id}}", "title": "Good", "version": "{{version}}",
                         "licence": { "name": "MIT", "url": "https://example.com" }, "archives": {{archives}} } ] }
        """);

    [GeneratedRegex("^/[^/]+/[^/]+/resolve/[0-9a-f]{40}/[^/]+$")]
    private static partial Regex PinnedHuggingFacePath();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256();
}
