using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dictum.Setup;

namespace Dictum.Testing;

/// <summary>
/// A catalog for tests: the built-in Whisper tiny model and the VAD, a plugin <see cref="PluginId"/> with an archive for
/// this system, and a model <see cref="ModelId"/> that the plugin runs, which cannot be told the language.
/// </summary>
public static class TestCatalog
{
    public const string PluginId = "test";
    public const string PluginVersion = "1.0.0";
    public const string PluginTitle = "Test";
    public const string ModelId = "test-model";
    public const string ModelTitle = "Test model";

    /// <summary>A file served at <c>https://example.test/&lt;name&gt;</c> with the hash and size of <paramref name="content"/>.</summary>
    public static CatalogFile Served(string name, byte[] content) =>
        new(name, $"https://example.test/{name}", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);

    public static Catalog Create(
        CatalogFile? archive = null,
        IReadOnlyList<CatalogFile>? modelFiles = null,
        bool setLanguage = false,
        string version = PluginVersion)
    {
        archive ??= Served("test-plugin.zip", [1, 2, 3]);
        modelFiles ??= [Served("model.bin", [4, 5, 6]), Served("tokens.txt", [7, 8])];
        var builtIn = Catalog.BuiltIn;
        var document = new JsonObject
        {
            ["version"] = Catalog.SchemaVersion,
            ["entries"] = new JsonArray(
                Entry(builtIn.Get(Catalog.TinyEnglishModel)),
                Entry(builtIn.Get(SetupPlanner.VadId)),
                new JsonObject
                {
                    ["id"] = ModelId,
                    ["kind"] = "plugin-model",
                    ["plugin"] = PluginId,
                    ["title"] = ModelTitle,
                    ["languages"] = new JsonArray("en", "de"),
                    ["setLanguage"] = setLanguage,
                    ["prompt"] = false,
                    ["relativeCost"] = 2,
                    ["licence"] = Licence(),
                    ["files"] = new JsonArray([.. modelFiles.Select(File)]),
                }),
            ["plugins"] = new JsonArray(new JsonObject
            {
                ["id"] = PluginId,
                ["title"] = PluginTitle,
                ["version"] = version,
                ["licence"] = Licence(),
                ["archives"] = new JsonObject { [RuntimeIds.Current] = File(archive) },
            }),
        };
        return Catalog.Parse(document.ToJsonString());
    }

    private static JsonObject Licence() => new() { ["name"] = "MIT", ["url"] = "https://example.test/licence" };

    private static JsonObject File(CatalogFile file) => new()
    {
        ["file"] = file.File,
        ["url"] = file.Url,
        ["sha256"] = file.Sha256,
        ["size"] = file.Size,
    };

    private static JsonObject Entry(CatalogEntry entry)
    {
        var json = new JsonObject
        {
            ["id"] = entry.Id,
            ["kind"] = entry.Kind == CatalogKind.Vad ? "vad" : "whisper",
            ["title"] = entry.Title,
            ["languages"] = new JsonArray([.. entry.Languages.Select(l => (JsonNode?)JsonValue.Create(l))]),
            ["hidden"] = entry.Hidden,
            ["licence"] = new JsonObject { ["name"] = entry.Licence.Name, ["url"] = entry.Licence.Url },
            ["files"] = new JsonArray([.. entry.Files.Select(File)]),
        };
        if (entry.RelativeCost is { } cost)
        {
            json["relativeCost"] = cost;
        }

        return json;
    }
}
