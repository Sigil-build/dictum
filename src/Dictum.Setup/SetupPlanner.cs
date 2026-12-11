using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Vocabulary;

namespace Dictum.Setup;

public enum CleanupChoice
{
    None,
    ExistingServer,
}

/// <param name="ApiKey">
/// The processor's apiKey value: <c>secret:name</c>, <c>env:VAR</c>, null for none, or, carried over from a hand-edited
/// config, the key itself.
/// </param>
public sealed record ExistingLlmServer(string BaseUrl, string Model, string? ApiKey)
{
    public override string ToString() => KeyRedaction.Print(nameof(ExistingLlmServer), (this with { ApiKey = KeyRedaction.Redact(ApiKey) }).PrintMembers);
}

/// <param name="Language">ISO 639-1 code or "auto".</param>
/// <param name="SpeechModel">Catalog id of the Whisper model, or null to keep the current one.</param>
/// <param name="Vocabulary">Words to add to the first profile's list.</param>
/// <param name="ForceCpu">Use the CPU runtime even when a GPU is present.</param>
/// <param name="ReplaceVocabulary">The words replace the first profile's list (the wizard shows the list); otherwise they are added (init).</param>
/// <param name="DownloadsDirectory">The downloads folder the config is to name, an absolute path; null means the data folder.</param>
public sealed record SetupAnswers(
    string Language,
    string? SpeechModel,
    CleanupChoice Cleanup,
    ExistingLlmServer? Server,
    IReadOnlyList<string> Vocabulary,
    bool ForceCpu = false,
    bool ReplaceVocabulary = false,
    string? DownloadsDirectory = null);

/// <summary>What <c>dictum init</c> offers first: the current config's choices, or recommendations on a fresh machine.</summary>
/// <param name="SpeechModel">Catalog id to offer first, or null to keep <paramref name="KeptModelFile"/>.</param>
/// <param name="KeptModelFile">A model file outside the catalog that the config already uses and that exists.</param>
/// <param name="DownloadsDirectory">The downloads folder the current config names, or null for the data folder.</param>
public sealed record SetupDefaults(string Language, string? SpeechModel, string? KeptModelFile, ExistingLlmServer? Server, string? DownloadsDirectory = null);

/// <param name="Downloads">Catalog models that are not installed yet.</param>
/// <param name="Plugins">Dictum's own plugins that those models need and that are not installed yet; null for none.</param>
public sealed record SetupPlan(DictumConfig Config, IReadOnlyList<CatalogEntry> Downloads, IReadOnlyList<CatalogPlugin>? Plugins = null)
{
    /// <summary>The models and the plugins' archives for this system, together.</summary>
    public long DownloadBytes => Downloads.Sum(d => d.Size) + (Plugins ?? []).Sum(p => p.Archive(RuntimeIds.Current)?.Size ?? 0);
}

/// <summary>Turns the answers to <c>dictum init</c> and the current config into the config to write and the files to fetch.</summary>
public static class SetupPlanner
{
    public const string SttId = DefaultConfig.LocalSttId;
    public const string CleanupId = "cleanup";
    public const string VadId = "vad-silero-6.2";
    public const string GpuModel = "whisper-large-v3-turbo-q8";
    public const string CpuModel = "whisper-small-q8";
    public const int ExistingServerTimeoutMs = 15_000;

    /// <summary>Used when <see cref="CleanupId"/> already names a processor that is not an LLM.</summary>
    public const string LlmCleanupFallbackId = "llm-cleanup";

    /// <summary>Turbo-q8 with its buffers needs about 1.5 GB of GPU memory; below this the CPU model is the safer pick.</summary>
    public const long MinGpuMemoryBytes = 2 * ByteUnits.Gibibyte;

    /// <summary>Used when <see cref="SttId"/> already names a provider that is not a local Whisper.</summary>
    private const string FallbackSttId = "whisper-local";

    /// <summary>Put before a plugin's id when the id already names a provider of another kind or plugin.</summary>
    private const string PluginProviderPrefix = "plugin-";

    /// <summary>Offered when there is no profile to take the language from.</summary>
    private const string DefaultLanguage = "uk";

    public static string RecommendSpeechModel(HardwareInfo hardware) => HasUsableGpu(hardware) ? GpuModel : CpuModel;

    /// <summary>A GPU with too little memory counts as none; one of unknown memory counts.</summary>
    internal static bool HasUsableGpu(HardwareInfo hardware) =>
        hardware.GpuName is not null && !(hardware.GpuMemoryBytes < MinGpuMemoryBytes);

    /// <summary>
    /// The provider init manages: the local Whisper provider the first profile uses, otherwise <see cref="SttId"/>
    /// (or <see cref="FallbackSttId"/> when that id already names something else).
    /// </summary>
    public static string SpeechProviderId(DictumConfig config) =>
        config.Profiles.FirstOrDefault() is { } first && config.Stt.TryGetValue(first.Stt, out var used) && used is WhisperLocalSttConfig
            ? first.Stt
            : config.Stt.TryGetValue(SttId, out var named) && named is not WhisperLocalSttConfig ? FallbackSttId : SttId;

    /// <param name="modelFileExists">Whether a model file name (as written in the config) exists on disk.</param>
    public static SetupDefaults Defaults(DictumConfig? current, HardwareInfo hardware, Catalog catalog, Func<string, bool> modelFileExists)
    {
        var first = current?.Profiles.FirstOrDefault();
        var language = first is null ? DefaultLanguage : first.Language ?? LanguageList.Auto;
        var recommended = RecommendSpeechModel(hardware);
        if (current is null)
        {
            return new SetupDefaults(language, recommended, null, null);
        }

        var downloads = current.General.DownloadsDirectory;
        if (first is not null && current.Stt.GetValueOrDefault(first.Stt) is PluginSttConfig plugin
            && catalog.Find(plugin.Model) is { Kind: CatalogKind.PluginModel } pluginModel && pluginModel.Plugin == plugin.Plugin)
        {
            return new SetupDefaults(language, pluginModel.Id, null, CurrentServer(current), downloads);
        }

        var whisper = current.Stt.TryGetValue(SpeechProviderId(current), out var stt) ? stt as WhisperLocalSttConfig : null;
        if (whisper is not null && catalog.ForFile(whisper.Model) is { Kind: CatalogKind.Whisper } entry)
        {
            return new SetupDefaults(language, entry.Id, null, CurrentServer(current), downloads);
        }

        return whisper is not null && modelFileExists(whisper.Model)
            ? new SetupDefaults(language, null, whisper.Model, CurrentServer(current), downloads)
            : new SetupDefaults(language, recommended, null, CurrentServer(current), downloads);
    }

    /// <summary>
    /// The current API key, only when the new URL points at the same scheme, host and port; a key never follows the
    /// processor to another server.
    /// </summary>
    public static string? CarriedApiKey(ExistingLlmServer? current, string newBaseUrl) =>
        current is not null
        && Uri.TryCreate(current.BaseUrl, UriKind.Absolute, out var before)
        && Uri.TryCreate(newBaseUrl, UriKind.Absolute, out var after)
        && before.Scheme == after.Scheme
        && string.Equals(before.Host, after.Host, StringComparison.OrdinalIgnoreCase)
        && before.Port == after.Port
            ? current.ApiKey
            : null;

    /// <summary>The LLM cleanup processor init manages; an existing non-LLM processor named "cleanup" is left alone.</summary>
    public static string CleanupProcessorId(DictumConfig config) =>
        config.Processors.TryGetValue(CleanupId, out var named) && named is not LlmProcessorConfig ? LlmCleanupFallbackId : CleanupId;

    /// <summary>
    /// The secret a typed clean-up key goes to, for init and the wizard alike: the clean-up processor's, as Settings names
    /// it, so Settings can replace or remove the key.
    /// </summary>
    public static string CleanupSecretName(DictumConfig? current) => SecretNames.Processor(CleanupProcessorId(current ?? DefaultConfig.Create()));

    private static ExistingLlmServer? CurrentServer(DictumConfig config) =>
        config.Profiles.FirstOrDefault() is { } first
        && first.Pipeline.Contains(CleanupProcessorId(config))
        && config.Processors.TryGetValue(CleanupProcessorId(config), out var processor)
        && processor is LlmProcessorConfig llm
            ? new ExistingLlmServer(llm.BaseUrl, llm.Model, llm.ApiKey)
            : null;

    /// <param name="isInstalled">Whether a catalog model is already in place (see <see cref="ModelFiles.IsInstalled"/>).</param>
    /// <param name="isPluginInstalled">Whether one of Dictum's own plugins is installed; null counts none as installed.</param>
    public static SetupPlan Plan(
        DictumConfig? current,
        SetupAnswers answers,
        Catalog catalog,
        Func<CatalogEntry, bool> isInstalled,
        Func<CatalogPlugin, bool>? isPluginInstalled = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var config = current is null ? DefaultConfig.Create() : ConfigStore.Parse(ConfigStore.Serialize(current));
        var sttId = SpeechProviderId(config);
        var whisper = config.Stt.TryGetValue(sttId, out var existing) ? existing as WhisperLocalSttConfig : null;
        var speech = ChooseSpeechModel(answers, catalog, canKeep: current is not null && whisper is not null);
        if (speech is { Kind: CatalogKind.PluginModel })
        {
            sttId = UsePluginModel(config, speech);
        }
        else
        {
            UseWhisperModel(config, sttId, whisper, speech?.File ?? whisper!.Model, catalog.Get(VadId), answers.ForceCpu);
        }

        config.General = config.General with { DownloadsDirectory = answers.DownloadsDirectory };
        if (config.Profiles.Count == 0)
        {
            config.Profiles.Add(DefaultConfig.Create().Profiles[0]);
        }

        var first = config.Profiles[0];
        var pipeline = ApplyCleanup(config, answers, first.Pipeline);
        config.Profiles[0] = first with
        {
            Stt = sttId,
            Language = LanguageList.Parse(answers.Language) is { } codes ? LanguageList.Format(codes) : answers.Language,
            Vocabulary = answers.ReplaceVocabulary
                ? VocabularyList.Normalize(answers.Vocabulary)
                : VocabularyList.Merge(first.Vocabulary, answers.Vocabulary),
            Pipeline = pipeline,
        };

        if (current is null && speech is { Kind: CatalogKind.PluginModel })
        {
            DropUnusedWhisperProviders(config);
        }

        // Checked here, before the summary, consent and any download, so a bad answer fails with the field that is wrong.
        ThrowIfInvalid(config);

        if (speech is { Kind: CatalogKind.PluginModel })
        {
            var plugins = catalog.PluginsFor([speech]).Where(p => isPluginInstalled?.Invoke(p) != true).ToList();
            return new SetupPlan(config, isInstalled(speech) ? [] : [speech], plugins);
        }

        CatalogEntry[] wanted = speech is null ? [catalog.Get(VadId)] : [speech, catalog.Get(VadId)];
        return new SetupPlan(config, [.. wanted.Where(e => !isInstalled(e))]);
    }

    private static void UseWhisperModel(DictumConfig config, string sttId, WhisperLocalSttConfig? whisper, string model, CatalogEntry vad, bool forceCpu) =>
        config.Stt[sttId] = (whisper ?? new WhisperLocalSttConfig { Model = model }) with
        {
            Model = model,
            Vad = true,
            VadModel = vad.File,
            Runtime = forceCpu ? WhisperRuntime.Cpu : whisper?.Runtime ?? WhisperRuntime.Auto,
        };

    /// <summary>
    /// Points a provider named after the model's plugin at the model, keeping its threads, and returns its id. A Whisper
    /// provider is never turned into a plugin one: when the id names a provider of another kind or plugin, the provider
    /// is <c>plugin-&lt;id&gt;</c>.
    /// </summary>
    private static string UsePluginModel(DictumConfig config, CatalogEntry model)
    {
        var plugin = model.Plugin!;
        var taken = config.Stt.GetValueOrDefault(plugin);
        var id = taken is null || (taken is PluginSttConfig same && same.Plugin == plugin) ? plugin : PluginProviderPrefix + plugin;
        var old = config.Stt.GetValueOrDefault(id) as PluginSttConfig;
        config.Stt[id] = (old ?? new PluginSttConfig { Plugin = plugin, Model = model.Id }) with { Plugin = plugin, Model = model.Id };
        return id;
    }

    /// <summary>A fresh setup on a plugin model keeps no Whisper provider that no profile uses, whose model would be missing.</summary>
    private static void DropUnusedWhisperProviders(DictumConfig config)
    {
        foreach (var id in config.Stt.Where(p => p.Value is WhisperLocalSttConfig && config.Profiles.All(profile => profile.Stt != p.Key)).Select(p => p.Key).ToList())
        {
            config.Stt.Remove(id);
        }
    }

    /// <summary>Throws with every error the validator finds; warnings pass.</summary>
    internal static void ThrowIfInvalid(DictumConfig config)
    {
        var errors = ConfigValidator.Validate(config).Where(i => i.Severity == ConfigIssueSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new ConfigException("The new config would be invalid.", errors);
        }
    }

    /// <summary>The catalog entry the answers name, or null to keep the current model when <paramref name="canKeep"/>.</summary>
    private static CatalogEntry? ChooseSpeechModel(SetupAnswers answers, Catalog catalog, bool canKeep)
    {
        if (answers.SpeechModel is not { } id)
        {
            return canKeep ? null : throw new ConfigException("There is no current speech model to keep; choose one with --stt.");
        }

        var speech = catalog.Get(id);
        if (speech.Kind is not (CatalogKind.Whisper or CatalogKind.PluginModel))
        {
            throw new ConfigException($"'{speech.Id}' is not a speech model.");
        }

        if (!speech.Understands(answers.Language))
        {
            throw new ConfigException($"'{speech.Id}' only understands {string.Join(", ", speech.Languages)}; choose another model or language.");
        }

        return speech;
    }

    /// <summary>
    /// Points the cleanup processor at the chosen server and returns the pipeline with it, or the pipeline without it
    /// when no server was chosen.
    /// </summary>
    private static List<string> ApplyCleanup(DictumConfig config, SetupAnswers answers, List<string> current)
    {
        var pipeline = current.ToList();
        var cleanupId = CleanupProcessorId(config);
        if (answers is not { Cleanup: CleanupChoice.ExistingServer, Server: { } server })
        {
            pipeline.Remove(cleanupId);
            return pipeline;
        }

        config.Processors[cleanupId] = config.Processors.TryGetValue(cleanupId, out var old) && old is LlmProcessorConfig llm
            ? llm with { BaseUrl = server.BaseUrl, Model = server.Model, ApiKey = server.ApiKey }
            : new LlmProcessorConfig
            {
                BaseUrl = server.BaseUrl,
                Model = server.Model,
                Prompt = LlmProcessorConfig.CleanupPrompt,
                ApiKey = server.ApiKey,
                TimeoutMs = ExistingServerTimeoutMs,
            };
        if (!pipeline.Contains(cleanupId))
        {
            pipeline.Add(cleanupId);
        }

        return pipeline;
    }
}
