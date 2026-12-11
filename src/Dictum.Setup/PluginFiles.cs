using Dictum.Core;

namespace Dictum.Setup;

/// <summary>Where Dictum's own plugins live: <c>plugins/&lt;id&gt;/&lt;version&gt;</c>, installed once its marker is written.</summary>
public static class PluginFiles
{
    /// <summary>Written last into a version folder, so a folder without it is an install that did not finish.</summary>
    public const string MarkerFile = ".dictum-installed";

    /// <summary>The folder of the plugin's pinned version.</summary>
    public static string Folder(AppPaths paths, CatalogPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(plugin);
        return Path.Combine(paths.PluginsDirectory, plugin.Id, plugin.Version);
    }

    /// <summary>Where the plugin's archive is downloaded to, beside its version folders.</summary>
    public static string ArchivePath(AppPaths paths, CatalogPlugin plugin, CatalogFile archive)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(archive);
        return Path.Combine(paths.PluginsDirectory, plugin.Id, archive.File);
    }

    /// <summary>Whether the pinned version's folder holds the marker; its files are checked separately, against the trust record.</summary>
    public static bool HasMarker(AppPaths paths, CatalogPlugin plugin) => File.Exists(Path.Combine(Folder(paths, plugin), MarkerFile));

    /// <summary>The versions of plugin <paramref name="id"/> whose folders hold the marker, in ordinal order.</summary>
    public static IReadOnlyList<string> InstalledVersions(AppPaths paths, string id)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var folder = Path.Combine(paths.PluginsDirectory, id);
        return Directory.Exists(folder)
            ? [.. Directory.EnumerateDirectories(folder)
                .Where(version => File.Exists(Path.Combine(version, MarkerFile)))
                .Select(Path.GetFileName)
                .OfType<string>()
                .Order(StringComparer.Ordinal)]
            : [];
    }
}
