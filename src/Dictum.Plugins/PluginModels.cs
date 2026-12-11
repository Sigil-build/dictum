using Dictum.Setup;

namespace Dictum.Plugins;

/// <summary>The models a plugin's manifest lists, as catalog entries, so they download and count as installed as catalog models do.</summary>
public static class PluginModels
{
    /// <summary>The manifest's model as a <see cref="CatalogKind.PluginModel"/> entry of plugin <paramref name="pluginId"/>.</summary>
    public static CatalogEntry Entry(string pluginId, PluginManifestModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return new CatalogEntry(
            model.Id,
            CatalogKind.PluginModel,
            model.Title,
            [.. model.Files.Select(f => new CatalogFile(f.File, f.Url, f.Sha256, f.Size))],
            model.Licence is { } licence ? new CatalogLicence(licence.Name, licence.Url ?? "") : new CatalogLicence("not stated", ""),
            model.Languages,
            Plugin: pluginId,
            SetLanguage: model.SetLanguage,
            Prompt: model.Prompt);
    }

    /// <summary>Splits <c>&lt;plugin&gt;/&lt;model&gt;</c>, the name a model of the user's own plugin goes by on the command line.</summary>
    public static bool TrySplit(string name, out string plugin, out string model)
    {
        ArgumentNullException.ThrowIfNull(name);
        var slash = name.IndexOf('/', StringComparison.Ordinal);
        (plugin, model) = slash > 0 && slash < name.Length - 1 && name.IndexOf('/', slash + 1) < 0
            ? (name[..slash], name[(slash + 1)..])
            : ("", "");
        return plugin.Length > 0;
    }
}
