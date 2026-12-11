namespace Dictum.Setup;

/// <summary>Installs one of Dictum's own plugins from the archive the catalog pins; Setup downloads, Plugins installs.</summary>
public interface IPluginInstaller
{
    /// <summary>The pinned version is in place, marked installed, and its files are the ones installed.</summary>
    bool IsInstalled(CatalogPlugin plugin);

    /// <summary>Installs the plugin from <paramref name="archive"/>, a file whose hash the download already checked.</summary>
    /// <exception cref="DownloadException">The archive is not the plugin the catalog names, or cannot be unpacked.</exception>
    Task InstallAsync(CatalogPlugin plugin, string archive, CancellationToken ct);
}
