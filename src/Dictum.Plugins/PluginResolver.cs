using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Text;
using Dictum.Setup;

namespace Dictum.Plugins;

/// <summary>
/// Turns a <c>"type": "plugin"</c> provider into the launch of its plugin: the user's plugin from the folder it was added
/// from, or else one of Dictum's own at the version the catalog pins, with the program its <c>plugin.json</c> names and
/// the model as a path. Paths are spelt one way, since the plugin host tells processes apart by them.
/// </summary>
/// <param name="registrations">The user's plugins by id, as <c>plugins</c> in config.json lists them; one wins over a catalog plugin of the same id.</param>
/// <param name="catalog">Where Dictum's own plugins and the models they run are found.</param>
/// <param name="trust">Checks that one of Dictum's own plugins is as it was installed.</param>
public sealed class PluginResolver(
    AppPaths paths,
    IReadOnlyDictionary<string, PluginRegistration> registrations,
    Catalog catalog,
    PluginTrustStore trust)
{
    /// <exception cref="PluginUnavailableException">
    /// The plugin is not added nor one of Dictum's own; one of Dictum's own is not installed, outdated or changed; its
    /// manifest cannot be used or names another plugin; or the model is not there.
    /// </exception>
    public PluginLaunch Resolve(PluginSttConfig config)
    {
        var id = config.Plugin;
        if (registrations.TryGetValue(id, out var registration))
        {
            return ResolveOwn(config, Normalize(registration.Path));
        }

        return catalog.FindPlugin(id) is { } official
            ? ResolveOfficial(config, official)
            : throw new PluginUnavailableException($"Plugin '{id}' is not added.", "Add it with 'dictum plugins add <folder>'.");
    }

    private PluginLaunch ResolveOwn(PluginSttConfig config, string folder)
    {
        var manifest = Load(folder, $"Fix its plugin.json, then confirm it with 'dictum plugins add \"{TerminalText.Show(folder)}\"'.");
        if (manifest.Id != config.Plugin)
        {
            throw new PluginUnavailableException(
                $"The plugin in {TerminalText.Show(folder)} calls itself '{manifest.Id}', not '{config.Plugin}'.",
                $"Add it again with 'dictum plugins add \"{TerminalText.Show(folder)}\"'.");
        }

        return Launch(config, manifest, folder, OwnModel(config, manifest), official: false);
    }

    /// <summary>The pinned version only: never a missing, outdated or changed one.</summary>
    private PluginLaunch ResolveOfficial(PluginSttConfig config, CatalogPlugin plugin)
    {
        var pull = PullModel(config, plugin);
        var pullHint = $"Run 'dictum models pull {pull}'.";
        if (!PluginFiles.HasMarker(paths, plugin))
        {
            throw PluginFiles.InstalledVersions(paths, plugin.Id) is [.., var installed]
                ? new PluginUnavailableException($"Plugin {plugin.Title} {installed} is outdated; this Dictum needs {plugin.Version}.", pullHint)
                : new PluginUnavailableException($"Plugin {plugin.Title} is not installed.", pullHint);
        }

        var folder = Normalize(PluginFiles.Folder(paths, plugin));
        var check = trust.CheckOfficial(plugin.Id, plugin.Version, folder);
        if (check.Trust != PluginTrust.Confirmed)
        {
            var what = check.Trust == PluginTrust.Changed ? $" ({TerminalText.Show(check.ChangedFile)})" : "";
            throw new PluginUnavailableException(
                $"Plugin {plugin.Title} changed since Dictum installed it{what}.", $"Run 'dictum models pull {pull}' to download it again.");
        }

        var manifest = Load(folder, $"Run 'dictum models pull {pull}' to download it again.");
        return Launch(config, manifest, folder, OfficialModel(config, plugin, manifest), official: true);
    }

    /// <summary>The model to name in a hint: the provider's, when it is a catalog model of this plugin, else the plugin's first.</summary>
    private string PullModel(PluginSttConfig config, CatalogPlugin plugin) =>
        catalog.Find(config.Model) is { Kind: CatalogKind.PluginModel } entry && entry.Plugin == plugin.Id
            ? entry.Id
            : catalog.ModelsOf(plugin.Id) is [var first, ..] ? first.Id : config.Model;

    private string OfficialModel(PluginSttConfig config, CatalogPlugin plugin, PluginManifest manifest)
    {
        if (PluginIds.IsValidModelId(config.Model) && catalog.Find(config.Model) is { Kind: CatalogKind.PluginModel } entry)
        {
            if (entry.Plugin != plugin.Id)
            {
                var other = catalog.FindPlugin(entry.Plugin!)?.Title ?? entry.Plugin;
                throw new PluginUnavailableException($"Model {entry.Id} runs on the {other} plugin, not {plugin.Title}.", "Check stt.<id>.model in config.json.");
            }

            return ModelFiles.IsInstalled(paths, entry)
                ? Normalize(ModelFiles.Location(paths, entry))
                : throw new PluginUnavailableException($"Model {entry.Id} is not downloaded.", $"Run 'dictum models pull {entry.Id}'.");
        }

        return OwnModel(config, manifest);
    }

    /// <summary>
    /// An id from the manifest is a folder under the models folder, where Dictum downloads its files, and every file must be
    /// there at its size; anything else is an absolute path to a file or a folder, as the config validator requires.
    /// </summary>
    private string OwnModel(PluginSttConfig config, PluginManifest manifest)
    {
        var (id, model) = (config.Plugin, config.Model);
        if (!PluginIds.IsValidModelId(model))
        {
            var path = Normalize(model);
            return File.Exists(path) || Directory.Exists(path)
                ? path
                : throw new PluginUnavailableException($"Model not found: {TerminalText.Show(path)}", "Check stt.<id>.model in config.json.");
        }

        var models = manifest.Models ?? [];
        if (models.FirstOrDefault(m => m.Id == model) is not { } listed)
        {
            var hint = models.Count == 0
                ? "It lists no models; set the model to an absolute path."
                : $"Its models: {string.Join(", ", models.Select(m => m.Id))}; or set the model to an absolute path.";
            throw new PluginUnavailableException($"Plugin '{id}' has no model '{model}'.", hint);
        }

        var entry = PluginModels.Entry(id, listed);
        return ModelFiles.IsInstalled(paths, entry)
            ? Normalize(ModelFiles.Location(paths, entry))
            : throw new PluginUnavailableException(
                $"Model '{model}' of plugin '{id}' is not downloaded.",
                $"Run 'dictum models pull {id}/{model}', or set the model to an absolute path.");
    }

    private PluginLaunch Launch(PluginSttConfig config, PluginManifest manifest, string folder, string model, bool official) =>
        new(config.Plugin, manifest.Name, manifest.Version, folder, manifest.ExecutablePath(folder), model, config.Threads,
            paths.PluginCacheDirectory(config.Plugin), official);

    private static PluginManifest Load(string folder, string hint)
    {
        try
        {
            return PluginManifest.Load(folder);
        }
        catch (PluginManifestException ex)
        {
            // Quoted in the hint, so that the command works when pasted, whatever spaces the folder holds.
            throw new PluginUnavailableException(ex.Message, hint);
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
