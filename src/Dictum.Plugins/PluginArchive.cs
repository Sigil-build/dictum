using System.Formats.Tar;
using System.IO.Compression;

namespace Dictum.Plugins;

/// <summary>Unpacks a plugin's release archive, a <c>.zip</c> or a <c>.tar.gz</c>, refusing anything but files and folders inside its folder.</summary>
internal static class PluginArchive
{
    /// <summary>The Unix file type bits in the high half of a zip entry's external attributes, and the value of a link.</summary>
    private const int UnixTypeMask = 0xF000;
    private const int UnixLink = 0xA000;
    private const int UnixModeShift = 16;

    /// <summary>The permission bits; set-id and sticky bits are dropped.</summary>
    private const UnixFileMode Permissions = (UnixFileMode)0x1FF;

    /// <summary>Extracts <paramref name="archive"/> into <paramref name="folder"/>, which exists and is empty.</summary>
    /// <exception cref="InvalidDataException">The archive is of another kind, damaged, or holds a link or an entry outside the folder.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    public static void Extract(string archive, string folder, CancellationToken ct)
    {
        try
        {
            ExtractAny(archive, folder, ct);
        }
        catch (Exception ex) when (ex is FormatException or EndOfStreamException)
        {
            throw new InvalidDataException($"the archive cannot be read: {ex.Message}", ex);
        }
    }

    private static void ExtractAny(string archive, string folder, CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var name = Path.GetFileName(archive);
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZip(archive, root, ct);
        }
        else if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            ExtractTar(archive, root, ct);
        }
        else
        {
            throw new InvalidDataException($"{name} is no .zip or .tar.gz archive");
        }
    }

    private static void ExtractZip(string archive, string root, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (((entry.ExternalAttributes >> UnixModeShift) & UnixTypeMask) == UnixLink)
            {
                throw new InvalidDataException($"the archive holds a link ({entry.FullName})");
            }

            var target = Target(root, entry.FullName);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }
    }

    private static void ExtractTar(string archive, string root, CancellationToken ct)
    {
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            switch (entry.EntryType)
            {
                case TarEntryType.GlobalExtendedAttributes:
                    break;
                case TarEntryType.Directory:
                    Directory.CreateDirectory(Target(root, entry.Name));
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    var target = Target(root, entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: false);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(target, entry.Mode & Permissions);
                    }

                    break;
                case TarEntryType.SymbolicLink or TarEntryType.HardLink:
                    throw new InvalidDataException($"the archive holds a link ({entry.Name})");
                default:
                    throw new InvalidDataException($"the archive holds a {entry.EntryType} entry ({entry.Name}), which is no file or folder");
            }
        }
    }

    /// <summary>
    /// Where the entry goes: the folder itself for <c>.</c>, as an archive made inside the folder names it; refused when
    /// that is not inside the folder, as <c>../x</c> or an absolute path is not.
    /// </summary>
    /// <remarks>
    /// One plain <c>StartsWith</c> guards every path but the folder's own, so CodeQL's zip-slip query sees the check.
    /// </remarks>
    private static string Target(string root, string entry)
    {
        var target = Path.GetFullPath(Path.Combine(root, entry));
        if (string.Equals(target + Path.DirectorySeparatorChar, root, StringComparison.Ordinal))
        {
            return root;
        }

        if (!target.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"the archive has an entry outside its folder ({entry})");
        }

        return target;
    }
}
