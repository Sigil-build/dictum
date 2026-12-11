using Dictum.Core.Configuration;
using Dictum.Setup;

namespace Dictum.Plugins;

/// <summary>Whether a speech provider's model can be told the language a profile asks for.</summary>
public static class ModelLanguages
{
    /// <summary>
    /// The model's entry when the provider runs a plugin model that cannot be told the language: one from the catalog,
    /// or one that a plugin the user added lists in its <c>plugin.json</c>. Null for any other provider, a model that
    /// takes the language, a model given as a path, or a manifest that cannot be read; those say nothing either way.
    /// </summary>
    public static CatalogEntry? CannotBeTold(SttConfig? provider, Catalog catalog, IReadOnlyDictionary<string, PluginRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(registrations);
        if (provider is not PluginSttConfig plugin || !PluginIds.IsValidModelId(plugin.Model))
        {
            return null;
        }

        // The user's plugin of that id is the one that runs, as the resolver decides.
        var entry = registrations.TryGetValue(plugin.Plugin, out var registration)
            ? Listed(registration.Path, plugin)
            : catalog.Find(plugin.Model) is { Kind: CatalogKind.PluginModel } found && found.Plugin == plugin.Plugin ? found : null;
        return entry is { SetLanguage: false } ? entry : null;
    }

    private static CatalogEntry? Listed(string folder, PluginSttConfig plugin)
    {
        try
        {
            return PluginManifest.Load(Path.GetFullPath(folder)).Models?.FirstOrDefault(m => m.Id == plugin.Model) is { } model
                ? PluginModels.Entry(plugin.Plugin, model)
                : null;
        }
        catch (Exception ex) when (ex is PluginManifestException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
