using Dictum.Core;
using Dictum.Core.Configuration;

namespace Dictum.Setup;

/// <summary>Which profiles a downloaded model serves, so a model in use is never deleted from under them.</summary>
public static class ModelUse
{
    /// <summary>
    /// The ids of the profiles that run <paramref name="entry"/>: a local Whisper provider with its file as the speech
    /// model or, with voice detection on, as the VAD model; or a provider on the entry's plugin that names the model by
    /// its id or by the full path of its folder. None without a config.
    /// </summary>
    public static IReadOnlyList<string> ProfilesUsing(DictumConfig? config, AppPaths paths, CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (config is null)
        {
            return [];
        }

        return [.. config.Profiles.Where(p => config.Stt.GetValueOrDefault(p.Stt) is { } stt && Runs(stt, paths, entry)).Select(p => p.Id)];
    }

    private static bool Runs(SttConfig stt, AppPaths paths, CatalogEntry entry)
    {
        if (entry.Plugin is { } plugin)
        {
            return stt is PluginSttConfig provider
                && provider.Plugin == plugin
                && (provider.Model == entry.Id || SamePath(provider.Model, ModelFiles.Location(paths, entry)));
        }

        var file = Path.GetFullPath(paths.ResolveModel(entry.File));
        bool IsFile(string model) => string.Equals(Path.GetFullPath(paths.ResolveModel(model)), file, PathComparison.Current);
        return stt is WhisperLocalSttConfig local && (IsFile(local.Model) || (local.Vad && IsFile(local.VadModel)));
    }

    private static bool SamePath(string model, string folder) =>
        Path.IsPathFullyQualified(model)
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(model)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), PathComparison.Current);
}
