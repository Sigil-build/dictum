using System.Text.Json;
using System.Text.Json.Serialization;
using Dictum.Core.Configuration;

namespace Dictum.Setup;

public enum CatalogKind
{
    [JsonStringEnumMemberName("whisper")]
    Whisper,

    [JsonStringEnumMemberName("vad")]
    Vad,

    /// <summary>A model that one of Dictum's own plugins runs; its <see cref="CatalogEntry.Plugin"/> names the plugin.</summary>
    [JsonStringEnumMemberName("plugin-model")]
    PluginModel,
}

/// <summary>The hardware a speech model is meant for; <c>ci</c> entries exist for tests only.</summary>
public enum CatalogTier
{
    [JsonStringEnumMemberName("gpu")]
    Gpu,

    [JsonStringEnumMemberName("cpu")]
    Cpu,

    [JsonStringEnumMemberName("ci")]
    Ci,
}

/// <param name="Notice">Terms that must be shown before the download, or null.</param>
public sealed record CatalogLicence(string Name, string Url, string? Notice = null);

/// <summary>One file Dictum downloads: its name on disk, and the pinned URL, SHA-256 and size it must have.</summary>
/// <param name="File">File name: in the models directory for a Whisper model or the VAD, in the model's folder for a plugin model.</param>
/// <param name="Url">Download URL pinned to a commit or a release, so the file behind it never changes.</param>
public sealed record CatalogFile(string File, string Url, string Sha256, long Size);

/// <param name="Files">What the model is made of: exactly one file for a Whisper model or the VAD, any number for a plugin model.</param>
/// <param name="Languages">ISO 639-1 codes the model understands, or <see cref="AnyLanguage"/> for a multilingual model.</param>
/// <param name="RelativeCost">Encoder work relative to Whisper tiny (1), for speed estimates; null for non-speech files.</param>
/// <param name="Hidden">Not offered by <c>dictum init</c> or listed by default; still downloadable by id.</param>
/// <param name="Plugin">The id of the catalog plugin that runs a <see cref="CatalogKind.PluginModel"/>; null otherwise.</param>
/// <param name="SetLanguage">Whether the model can be told which language to expect; Whisper models can.</param>
/// <param name="Prompt">Whether the model takes a prompt, which carries a profile's words; Whisper models do.</param>
public sealed record CatalogEntry(
    string Id,
    CatalogKind Kind,
    string Title,
    IReadOnlyList<CatalogFile> Files,
    CatalogLicence Licence,
    IReadOnlyList<string> Languages,
    CatalogTier? Tier = null,
    bool Hidden = false,
    double? RelativeCost = null,
    string? Plugin = null,
    bool SetLanguage = true,
    bool Prompt = true)
{
    /// <summary>The <see cref="Languages"/> entry of a multilingual model.</summary>
    public const string AnyLanguage = "*";

    /// <summary>The size of all the model's files together.</summary>
    public long Size => Files.Sum(f => f.Size);

    /// <summary>
    /// The one file of a Whisper model or the VAD, which the config names; a plugin model's files are in
    /// <see cref="ModelFiles.Targets"/>.
    /// </summary>
    public string File => Files[0].File;

    /// <summary>
    /// Whether the model can handle a profile's <c>language</c> setting: a multilingual model always; a list, or a single
    /// code, when the model knows every code in it; <c>auto</c> (or no setting) when the model knows more than one language.
    /// </summary>
    public bool Understands(string? language)
    {
        if (Languages.Contains(AnyLanguage))
        {
            return true;
        }

        if (language is null or LanguageList.Auto)
        {
            return Languages.Count > 1;
        }

        return LanguageList.Parse(language) is { Count: > 0 } codes && codes.All(Languages.Contains);
    }
}

/// <summary>One of Dictum's own plugins: a program released under its own tag, with one archive per system.</summary>
/// <param name="Archives">The archive for each runtime identifier (see <see cref="RuntimeIds"/>).</param>
public sealed record CatalogPlugin(string Id, string Title, string Version, IReadOnlyDictionary<string, CatalogFile> Archives, CatalogLicence Licence)
{
    /// <summary>The archive built for <paramref name="rid"/>, or null when there is none.</summary>
    public CatalogFile? Archive(string rid) => Archives.GetValueOrDefault(rid);
}

/// <summary>Models and plugins Dictum can download, with pinned URLs, sizes and SHA-256 hashes. Built in, so it works offline.</summary>
public sealed class Catalog
{
    /// <summary>The <c>version</c> of catalog.json that this Dictum reads.</summary>
    public const int SchemaVersion = 2;

    /// <summary>Entries the app names besides <see cref="SetupPlanner"/>'s; a test keeps them in catalog.json.</summary>
    public const string MediumModel = "whisper-medium-q8";

    /// <inheritdoc cref="MediumModel"/>
    public const string TinyEnglishModel = "whisper-tiny-en";

    /// <summary>The LogicalName that Dictum.Setup.csproj gives catalog.json.</summary>
    private const string ResourceName = "Dictum.Setup.catalog.json";

    private Catalog(IReadOnlyList<CatalogEntry> entries, IReadOnlyList<CatalogPlugin> plugins)
    {
        Entries = entries;
        Plugins = plugins;
    }

    public IReadOnlyList<CatalogEntry> Entries { get; }

    public IReadOnlyList<CatalogPlugin> Plugins { get; }

    public static Catalog BuiltIn { get; } = Parse(ReadEmbedded());

    /// <exception cref="InvalidDataException">The JSON is not a catalog this Dictum can read.</exception>
    public static Catalog Parse(string json)
    {
        var document = JsonSerializer.Deserialize(json, CatalogJsonContext.Default.CatalogDocument)
            ?? throw new InvalidDataException("The model catalog is empty.");
        if (document.Version != SchemaVersion)
        {
            throw new InvalidDataException($"Catalog version {document.Version} is not supported; this Dictum reads version {SchemaVersion}.");
        }

        var plugins = document.Plugins ?? [];
        foreach (var plugin in plugins)
        {
            if (!PluginIds.IsValid(plugin.Id))
            {
                throw new InvalidDataException($"Catalog plugin '{plugin.Id}': the id {PluginIds.Rule}.");
            }

            if (plugin.Archives is not { Count: > 0 })
            {
                throw new InvalidDataException($"Catalog plugin '{plugin.Id}' has no archives.");
            }
        }

        foreach (var entry in document.Entries)
        {
            Check(entry, plugins);
        }

        return new Catalog(document.Entries, plugins);
    }

    public CatalogEntry? Find(string id) =>
        Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    public CatalogEntry Get(string id) =>
        Find(id) ?? throw new ConfigException(
            $"Unknown model '{id}'. Known: {string.Join(", ", Entries.Where(e => !e.Hidden).Select(e => e.Id))}.");

    /// <summary>The Whisper model or VAD whose file is <paramref name="file"/>; a plugin model's files are never matched.</summary>
    public CatalogEntry? ForFile(string file) =>
        Entries.FirstOrDefault(e => e.Plugin is null && string.Equals(e.File, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));

    /// <summary>The catalog plugin <paramref name="id"/>; plugin ids are lowercase, so the match is exact.</summary>
    public CatalogPlugin? FindPlugin(string id) => Plugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>The catalog models that plugin <paramref name="pluginId"/> runs, in catalog order.</summary>
    public IReadOnlyList<CatalogEntry> ModelsOf(string pluginId) =>
        [.. Entries.Where(e => e.Kind == CatalogKind.PluginModel && string.Equals(e.Plugin, pluginId, StringComparison.Ordinal))];

    /// <summary>
    /// The distinct catalog plugins that run the plugin models among <paramref name="entries"/>, in order. Only the
    /// catalog's own entries count: a model of a plugin the user added may name a plugin id the catalog also has.
    /// </summary>
    public IReadOnlyList<CatalogPlugin> PluginsFor(IEnumerable<CatalogEntry> entries) =>
        [.. entries.Where(e => e.Plugin is not null && Equals(Find(e.Id), e)).Select(e => e.Plugin!).Distinct(StringComparer.Ordinal)
            .Select(id => FindPlugin(id)).OfType<CatalogPlugin>()];

    private static void Check(CatalogEntry entry, IReadOnlyList<CatalogPlugin> plugins)
    {
        if (entry.Files is not { Count: > 0 })
        {
            throw new InvalidDataException($"Catalog entry '{entry.Id}' lists no files.");
        }

        if (entry.Kind == CatalogKind.PluginModel)
        {
            if (entry.Plugin is null || !plugins.Any(p => string.Equals(p.Id, entry.Plugin, StringComparison.Ordinal)))
            {
                throw new InvalidDataException($"Catalog entry '{entry.Id}' runs on plugin '{entry.Plugin}', which the catalog does not list.");
            }

            return;
        }

        if (entry.Files.Count != 1 || entry.Plugin is not null)
        {
            throw new InvalidDataException($"Catalog entry '{entry.Id}' is a {entry.Kind} model, which is one file and no plugin.");
        }
    }

    private static string ReadEmbedded()
    {
        using var stream = typeof(Catalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The model catalog is missing from this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public sealed record CatalogDocument(int Version, IReadOnlyList<CatalogEntry> Entries, IReadOnlyList<CatalogPlugin>? Plugins = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(CatalogDocument))]
internal sealed partial class CatalogJsonContext : JsonSerializerContext;
