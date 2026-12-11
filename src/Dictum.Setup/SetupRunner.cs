using System.Globalization;
using Dictum.Core;
using Dictum.Core.Configuration;

namespace Dictum.Setup;

public abstract record SetupEvent;

public sealed record DownloadStarted(CatalogEntry Entry) : SetupEvent;

/// <summary>The archive of one of Dictum's own plugins starts downloading; it is installed before the models it runs.</summary>
/// <param name="Name">How the download is named, such as <c>Parakeet plugin 1.0.0</c>.</param>
public sealed record PluginDownloadStarted(CatalogPlugin Plugin, string Name) : SetupEvent;

public sealed record DownloadProgressed(DownloadProgress Progress) : SetupEvent;

public sealed record DownloadFinished(CatalogEntry Entry, string Path) : SetupEvent;

public sealed record ConfigSaved(string Path) : SetupEvent;

/// <summary>Downloads what a plan needs, a model's plugin first, then validates and saves its config.</summary>
/// <param name="catalog">Where the plugins that run plugin models are found.</param>
/// <param name="plugins">Installs those plugins from their archives.</param>
public sealed class SetupRunner(FileDownloader downloader, AppPaths paths, Catalog catalog, IPluginInstaller plugins)
{
    /// <summary>Kept free beyond the downloads themselves, so the system never runs out of disk because of Dictum.</summary>
    public const long SpareBytes = 200_000_000;

    private const double SizeMargin = 1.1;
    private const long WholeMegabytesFrom = 10 * ByteUnits.Megabyte;

    /// <summary>Space the missing files need: their size and a tenth more, with <see cref="SpareBytes"/> left over; 0 when none is missing.</summary>
    public static long NeededBytes(AppPaths paths, IEnumerable<CatalogEntry> entries)
    {
        var missing = entries.Where(e => !ModelFiles.IsInstalled(paths, e)).ToList();
        return missing.Count == 0 ? 0 : NeededFor(missing.Sum(e => e.Size));
    }

    /// <summary>Space a download of <paramref name="bytes"/> needs: a tenth more, with <see cref="SpareBytes"/> left over.</summary>
    internal static long NeededFor(long bytes) => (long)(bytes * SizeMargin) + SpareBytes;

    /// <summary>
    /// The name a plugin archive's download goes by in messages and progress: <c>{Title} plugin {Version}</c>.
    /// </summary>
    public static string ArchiveName(CatalogPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return $"{plugin.Title} plugin {plugin.Version}";
    }

    /// <summary>
    /// The archives to fetch for the plugins that run the plugin models among <paramref name="entries"/> and are not
    /// installed, and for <paramref name="also"/>, the plugins a plan names whose models are already in place; each for this system.
    /// </summary>
    /// <exception cref="DownloadException">A plugin has no archive for this system.</exception>
    public static IReadOnlyList<(CatalogPlugin Plugin, CatalogFile Archive)> MissingArchives(
        Catalog catalog, IPluginInstaller plugins, IEnumerable<CatalogEntry> entries, IEnumerable<CatalogPlugin>? also = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(plugins);
        return [.. catalog.PluginsFor(entries).Concat(also ?? []).DistinctBy(p => p.Id, StringComparer.Ordinal).Where(p => !plugins.IsInstalled(p)).Select(p =>
            (p, p.Archive(RuntimeIds.Current) ?? throw new DownloadException($"{p.Title} has no build for {RuntimeIds.Current}.")))];
    }

    /// <exception cref="DownloadException">
    /// The configured downloads folder is missing, a plugin has no build for this system, there is not enough space, a
    /// download failed, or a plugin could not be installed.
    /// </exception>
    public Task DownloadAsync(IReadOnlyList<CatalogEntry> entries, long freeDiskBytes, IProgress<SetupEvent>? progress, CancellationToken ct) =>
        DownloadAsync(entries, [], freeDiskBytes, progress, ct);

    /// <param name="pluginsToInstall">Plugins to install even when none of <paramref name="entries"/> needs them, such as a plan's.</param>
    /// <exception cref="DownloadException">
    /// The configured downloads folder is missing, a plugin has no build for this system, there is not enough space, a
    /// download failed, or a plugin could not be installed.
    /// </exception>
    public async Task DownloadAsync(
        IReadOnlyList<CatalogEntry> entries, IReadOnlyList<CatalogPlugin> pluginsToInstall, long freeDiskBytes, IProgress<SetupEvent>? progress, CancellationToken ct)
    {
        DownloadsFolder.EnsureAvailable(paths);
        var archives = MissingArchives(catalog, plugins, entries, pluginsToInstall);
        var missing = entries.Where(e => !ModelFiles.IsInstalled(paths, e)).ToList();
        var bytes = missing.Sum(e => e.Size) + archives.Sum(a => a.Archive.Size);
        var needed = bytes == 0 ? 0 : NeededFor(bytes);
        if (bytes > 0 && freeDiskBytes < needed)
        {
            throw new DownloadException(
                $"Not enough disk space in {paths.ModelsDirectory}: {Format(needed)} needed, {Format(freeDiskBytes)} free.");
        }

        var forward = progress is null ? null : new SyncProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(p)));
        foreach (var (plugin, archive) in archives)
        {
            var name = ArchiveName(plugin);
            var target = PluginFiles.ArchivePath(paths, plugin, archive);
            progress?.Report(new PluginDownloadStarted(plugin, name));
            await downloader.DownloadAsync(new DownloadSource(name, archive.Url, archive.Sha256, archive.Size), target, forward, ct).ConfigureAwait(false);
            await plugins.InstallAsync(plugin, target, ct).ConfigureAwait(false);
        }

        foreach (var entry in missing)
        {
            progress?.Report(new DownloadStarted(entry));
            foreach (var (file, path) in ModelFiles.Targets(paths, entry))
            {
                if (File.Exists(path) && new FileInfo(path).Length == file.Size)
                {
                    continue;
                }

                await downloader.DownloadAsync(file, path, forward, ct).ConfigureAwait(false);
            }

            progress?.Report(new DownloadFinished(entry, ModelFiles.Location(paths, entry)));
        }
    }

    /// <summary>The config is saved last, so a running daemon only ever reloads a setup whose files are all in place.</summary>
    /// <param name="beforeSave">
    /// Runs after the downloads and validation succeeded, right before the save, e.g. to store an API key the new
    /// config refers to; nothing outside the models directory changes unless the whole setup goes through.
    /// </param>
    public async Task RunAsync(
        SetupPlan plan,
        ConfigStore store,
        long freeDiskBytes,
        IProgress<SetupEvent>? progress,
        CancellationToken ct,
        Func<CancellationToken, Task>? beforeSave = null)
    {
        await DownloadAsync(plan.Downloads, plan.Plugins ?? [], freeDiskBytes, progress, ct).ConfigureAwait(false);
        SetupPlanner.ThrowIfInvalid(plan.Config);
        if (beforeSave is not null)
        {
            await beforeSave(ct).ConfigureAwait(false);
        }

        store.Save(plan.Config);
        progress?.Report(new ConfigSaved(store.Path));
    }

    /// <summary>Decimal units, as model sites show them: "874 MB", "0.9 MB", "2.5 GB".</summary>
    public static string Format(long bytes) => bytes switch
    {
        >= ByteUnits.Gigabyte => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)ByteUnits.Gigabyte:F1} GB"),
        >= WholeMegabytesFrom => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)ByteUnits.Megabyte:F0} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)ByteUnits.Megabyte:F1} MB"),
    };
}
