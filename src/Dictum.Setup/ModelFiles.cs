using Dictum.Core;

namespace Dictum.Setup;

/// <summary>Where a catalog model's files go, and whether they are all there.</summary>
public static class ModelFiles
{
    /// <summary>
    /// The model's file for a Whisper model or the VAD, in the models directory; the model's folder,
    /// <c>models/&lt;plugin id&gt;/&lt;model id&gt;</c>, for a plugin model.
    /// </summary>
    public static string Location(AppPaths paths, CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Plugin is { } plugin ? Path.Combine(paths.ModelsDirectory, plugin, entry.Id) : paths.ResolveModel(entry.File);
    }

    /// <summary>Each of the model's files with the path it is downloaded to.</summary>
    public static IReadOnlyList<(CatalogFile File, string Path)> Targets(AppPaths paths, CatalogEntry entry)
    {
        var location = Location(paths, entry);
        return entry.Plugin is null
            ? [(entry.Files[0], location)]
            : [.. entry.Files.Select(f => (f, Path.Combine(location, f.File)))];
    }

    /// <summary>Every file is in place with the catalog's size; each hash was checked when it was downloaded.</summary>
    public static bool IsInstalled(AppPaths paths, CatalogEntry entry) =>
        Targets(paths, entry).All(t => File.Exists(t.Path) && new FileInfo(t.Path).Length == t.File.Size);
}
