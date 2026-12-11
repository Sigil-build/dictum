using Dictum.Core;
using Dictum.Core.Diagnostics;
using Dictum.Setup;

namespace Dictum.Plugins;

/// <summary>
/// Dictum's own plugins on this computer: each installed from the archive the catalog pins into
/// <c>plugins/&lt;id&gt;/&lt;version&gt;</c>, with every file recorded in <c>plugin-trust.json</c> and a marker written last.
/// </summary>
public sealed class OfficialPlugins(AppPaths paths, PluginTrustStore trust, ILog log) : IPluginInstaller
{
    public bool IsInstalled(CatalogPlugin plugin) => PluginFiles.HasMarker(paths, plugin) && Check(plugin).Trust == PluginTrust.Confirmed;

    /// <summary>Whether the pinned version's files are the ones installed; not confirmed when that version was never installed.</summary>
    public PluginTrustResult Check(CatalogPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return trust.CheckOfficial(plugin.Id, plugin.Version, PluginFiles.Folder(paths, plugin));
    }

    /// <summary>
    /// Unpacks the archive beside the version folder, checks that it holds this plugin at this version, moves it into
    /// place, records its files and then writes the marker; the archive and other versions go last. A failure leaves no
    /// version folder, staging folder or marker behind.
    /// </summary>
    public Task InstallAsync(CatalogPlugin plugin, string archive, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return Task.Run(() => Install(plugin, archive, ct), ct);
    }

    /// <summary>Deletes every version of the plugin and its record.</summary>
    public void Remove(string id)
    {
        var folder = Path.Combine(paths.PluginsDirectory, id);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        trust.ForgetOfficial(id);
    }

    private void Install(CatalogPlugin plugin, string archive, CancellationToken ct)
    {
        var root = Path.Combine(paths.PluginsDirectory, plugin.Id);
        var staging = Path.Combine(root, $".{plugin.Version}.partial");
        var target = PluginFiles.Folder(paths, plugin);
        var moved = false;
        try
        {
            DeleteFolder(staging);
            Directory.CreateDirectory(staging);
            PluginArchive.Extract(archive, staging, ct);

            var manifest = PluginManifest.Load(staging);
            if (manifest.Id != plugin.Id || manifest.Version != plugin.Version)
            {
                throw new InvalidDataException($"the archive holds {manifest.Id} {manifest.Version}");
            }

            if (!OperatingSystem.IsWindows())
            {
                MakeRunnable(manifest.ExecutablePath(staging));
            }

            DeleteFolder(target);
            Directory.Move(staging, target);
            moved = true;
            trust.RecordOfficial(plugin.Id, plugin.Version, target);
            File.WriteAllText(Path.Combine(target, PluginFiles.MarkerFile), "");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or PluginManifestException or PluginTrustException)
        {
            TryDeleteFolder(staging);
            if (moved)
            {
                TryDeleteFolder(target);
            }

            throw new DownloadException($"Could not install {plugin.Title} {plugin.Version}: {ex.Message}.", ex);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFolder(staging);
            throw;
        }

        File.Delete(archive);
        foreach (var other in Directory.EnumerateDirectories(root).Where(f => !string.Equals(f, target, PathComparison.Current)))
        {
            if (!TryDeleteFolder(other))
            {
                log.Warn($"Could not delete {other}, which {plugin.Title} {plugin.Version} replaces.");
            }
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void MakeRunnable(string executable)
    {
        var mode = File.GetUnixFileMode(executable);
        const UnixFileMode run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        if ((mode & UnixFileMode.UserExecute) == 0)
        {
            File.SetUnixFileMode(executable, mode | run);
        }
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool TryDeleteFolder(string folder)
    {
        try
        {
            DeleteFolder(folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
