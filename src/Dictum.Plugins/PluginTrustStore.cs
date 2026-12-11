using System.Security.Cryptography;
using System.Text.Json;
using Dictum.Core;
using Dictum.Core.Diagnostics;
using Dictum.Setup;

namespace Dictum.Plugins;

public enum PluginTrust
{
    /// <summary>The user confirmed this plugin, from this folder, and its program files are the ones they confirmed.</summary>
    Confirmed,

    /// <summary>No usable record, or the record is for another folder or program path.</summary>
    NotConfirmed,

    /// <summary>Confirmed before, but a program file changed, was added or is gone, or cannot be read.</summary>
    Changed,
}

/// <summary>What the trust check found, and for a plugin that changed, the first of its files that differs.</summary>
/// <param name="ChangedFile">Set when <see cref="PluginTrust.Changed"/>: its path relative to the plugin's folder, with <c>/</c>.</param>
public sealed record PluginTrustResult(PluginTrust Trust, string? ChangedFile = null);

/// <summary>
/// <c>plugin-trust.json</c>: which user-added plugins ran with the user's say-so, and the hash of each of their
/// program files as the user confirmed them (<see cref="PluginProgramFiles"/>). The file is read on every check, so a
/// daemon sees a confirmation made by the CLI without a reload.
/// </summary>
public sealed class PluginTrustStore(string path, ILog log)
{
    /// <summary>Version 2 added the records of Dictum's own plugins; a version 1 file reads as custom records only.</summary>
    private const int FileVersion = 2;

    /// <summary>
    /// Confirmed while the record is for this folder and executable and every program file is as it was; a file
    /// added, gone, changed or unreadable is a change, and the first such path in ordinal order is named.
    /// </summary>
    public PluginTrustResult Check(string id, string folder, string executable)
    {
        if (!Read().File.Custom.TryGetValue(id, out var record)
            || !SamePath(record.Folder, folder)
            || !SamePath(record.Executable, executable))
        {
            return new PluginTrustResult(PluginTrust.NotConfirmed);
        }

        return PluginProgramFiles.List(folder, executable).FirstDifference(record.Files) is { } changed
            ? new PluginTrustResult(PluginTrust.Changed, changed)
            : new PluginTrustResult(PluginTrust.Confirmed);
    }

    /// <summary>Records the plugin as confirmed with its program files as they are now. Replaces a damaged file.</summary>
    /// <exception cref="PluginTrustException">A newer Dictum wrote the file, which this one leaves as it is.</exception>
    /// <exception cref="IOException">A program file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A program file may not be read.</exception>
    public void Confirm(string id, string folder, string executable) => Confirm(Prepare(id, folder, executable));

    /// <summary>
    /// The first half of a confirmation, taken before the plugin runs: refuses a file that a newer Dictum wrote, so that
    /// nothing runs for a confirmation that cannot be kept, and hashes the program files as they are now.
    /// </summary>
    /// <exception cref="PluginTrustException">A newer Dictum wrote the file, which this one leaves as it is.</exception>
    /// <exception cref="IOException">A program file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A program file may not be read.</exception>
    public PluginConfirmation Prepare(string id, string folder, string executable)
    {
        ThrowIfNewer(Read());
        var files = PluginProgramFiles.List(folder, executable).Hashes();
        return new PluginConfirmation(id, new PluginTrustRecord(Path.GetFullPath(folder), Path.GetFullPath(executable), files));
    }

    /// <summary>Records a confirmation that <see cref="Prepare"/> took, with the files as they were then. Replaces a damaged file.</summary>
    /// <exception cref="PluginTrustException">A newer Dictum wrote the file meanwhile, which this one leaves as it is.</exception>
    public void Confirm(PluginConfirmation confirmation)
    {
        var contents = Read();
        ThrowIfNewer(contents);
        contents.File.Custom[confirmation.Id] = confirmation.Record;
        Write(contents.File);
    }

    /// <summary>Drops the plugin's record; a file that a newer Dictum wrote holds none for this one, so it is left as it is.</summary>
    public void Forget(string id)
    {
        var file = Read().File;
        if (file.Custom.Remove(id))
        {
            Write(file);
        }
    }

    /// <summary>
    /// Records one of Dictum's own plugins as installed: the hash of every file under <paramref name="folder"/> but the
    /// marker, by its path relative to the folder. Keyed by id and version, not by folder, so moving the downloads folder
    /// keeps it valid.
    /// </summary>
    /// <exception cref="PluginTrustException">A newer Dictum wrote the file, which this one leaves as it is.</exception>
    /// <exception cref="IOException">A file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A file may not be read.</exception>
    public void RecordOfficial(string id, string version, string folder)
    {
        var contents = Read();
        ThrowIfNewer(contents);
        var files = PluginProgramFiles.All(folder, PluginFiles.MarkerFile).Hashes();
        contents.File.Official![id] = new PluginOfficialRecord(version, files);
        Write(contents.File);
    }

    /// <summary>
    /// Confirmed while the record is for this version and every file under <paramref name="folder"/> but the marker is as
    /// it was installed; a file added, gone, changed or unreadable is a change, and the first such path in ordinal order
    /// is named. No record, or one for another version, is not confirmed.
    /// </summary>
    public PluginTrustResult CheckOfficial(string id, string version, string folder)
    {
        if (Read().File.Official?.GetValueOrDefault(id) is not { } record || record.Version != version)
        {
            return new PluginTrustResult(PluginTrust.NotConfirmed);
        }

        return PluginProgramFiles.All(folder, PluginFiles.MarkerFile).FirstDifference(record.Files) is { } changed
            ? new PluginTrustResult(PluginTrust.Changed, changed)
            : new PluginTrustResult(PluginTrust.Confirmed);
    }

    /// <summary>Drops the record of one of Dictum's own plugins; the records of the user's plugins stay.</summary>
    public void ForgetOfficial(string id)
    {
        var contents = Read();
        if (contents.NewerVersion is null && contents.File.Official!.Remove(id))
        {
            Write(contents.File);
        }
    }

    /// <summary>The lowercase hex SHA-256 of the file.</summary>
    /// <exception cref="IOException">The file cannot be read, or is no plain file, such as a named pipe.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be read.</exception>
    public static string HashFile(string path)
    {
        PluginProgramFiles.ThrowUnlessPlainFile(path);
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private void ThrowIfNewer(TrustContents contents)
    {
        if (contents.NewerVersion is { } version)
        {
            throw new PluginTrustException($"{Newer(version)}, so this Dictum does not change it.", "Update Dictum, then confirm the plugin again.");
        }
    }

    private string Newer(string version) => $"{path} was written by a newer Dictum (file version {version}; this one reads {FileVersion})";

    /// <summary>
    /// The version as the file spells it, unless it is one this Dictum reads, or there is none. What is no whole number
    /// is no version that this Dictum ever wrote, so a later one did.
    /// </summary>
    private static string? VersionIfNewer(JsonElement? version) =>
        version is not { ValueKind: not JsonValueKind.Undefined } element
        || (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number) && number <= FileVersion)
            ? null
            : element.GetRawText();

    private static bool SamePath(string recorded, string actual)
    {
        try
        {
            return string.Equals(Normalize(recorded), Normalize(actual), PathComparison.Current);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// A record that parsed but cannot be used: a null record, a missing field, a file without its hash or a path with
    /// an invalid character. A record without <c>files</c> is one that only development builds wrote.
    /// </summary>
    private static bool IsUsable(PluginTrustRecord? record)
    {
        if (record is not { Folder: not null, Executable: not null, Files: not null } || record.Files.Values.Any(hash => hash is null))
        {
            return false;
        }

        try
        {
            _ = Normalize(record.Folder);
            _ = Normalize(record.Executable);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// An absent file is an empty record; a damaged one trusts nothing, and says so. So does one that a newer Dictum
    /// wrote, which may record more than this one checks; its version is kept, so that a confirmation is refused.
    /// </summary>
    private TrustContents Read()
    {
        if (!File.Exists(path))
        {
            return new TrustContents(Empty(), null);
        }

        try
        {
            // The version first, alone: a newer Dictum may change the rest of the shape, and its file is not damaged.
            var text = File.ReadAllText(path);
            if (VersionIfNewer(JsonSerializer.Deserialize(text, PluginJsonContext.Default.PluginTrustVersion)?.Version) is { } newer)
            {
                log.Warn($"{Newer(newer)}, so no plugin counts as confirmed.");
                return new TrustContents(Empty(), newer);
            }

            var read = JsonSerializer.Deserialize(text, PluginJsonContext.Default.PluginTrustFile);
            if (read is not { Custom: not null })
            {
                return new TrustContents(Empty(), null);
            }

            // A version 1 file has no official records; an unusable one counts as not installed, and the next install replaces it.
            var file = read with { Version = FileVersion, Official = read.Official ?? new Dictionary<string, PluginOfficialRecord>(StringComparer.Ordinal) };
            foreach (var id in file.Official.Where(r => r.Value is not { Version: not null, Files: not null } || r.Value.Files.Values.Any(h => h is null)).Select(r => r.Key).ToList())
            {
                file.Official.Remove(id);
            }

            var unusable = file.Custom.Where(r => !IsUsable(r.Value)).Select(r => r.Key).ToList();
            if (unusable.Count > 0)
            {
                // The other records stay; the unusable ones count as not confirmed and a Confirm drops them.
                log.Warn($"{path} holds unusable records ({string.Join(", ", unusable)}), so those plugins do not count as confirmed.");
                foreach (var id in unusable)
                {
                    file.Custom.Remove(id);
                }
            }

            return new TrustContents(file, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log.Warn($"{path} cannot be read, so no plugin counts as confirmed: {ex.Message}");
            return new TrustContents(Empty(), null);
        }
    }

    private void Write(PluginTrustFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(file, PluginJsonContext.Default.PluginTrustFile));
    }

    private static PluginTrustFile Empty() =>
        new(FileVersion, new Dictionary<string, PluginTrustRecord>(StringComparer.Ordinal), new Dictionary<string, PluginOfficialRecord>(StringComparer.Ordinal));

    /// <param name="File">What this Dictum may use and write back; empty for a file that a newer Dictum wrote.</param>
    /// <param name="NewerVersion">Set for such a file: its version, as it spells it.</param>
    private readonly record struct TrustContents(PluginTrustFile File, string? NewerVersion);
}

/// <summary><c>plugin-trust.json</c> cannot take a confirmation, such as one that a newer Dictum wrote.</summary>
public sealed class PluginTrustException(string message, string? hint = null) : Exception(message), IHasHint
{
    public string? Hint { get; } = hint;
}

/// <summary>A plugin's program files as they were when its confirmation was prepared, before it ran, waiting to be recorded.</summary>
public sealed class PluginConfirmation
{
    internal PluginConfirmation(string id, PluginTrustRecord record)
    {
        Id = id;
        Record = record;
    }

    public string Id { get; }

    internal PluginTrustRecord Record { get; }
}

/// <param name="Official">Dictum's own installed plugins by id; absent in a version 1 file.</param>
internal sealed record PluginTrustFile(int Version, Dictionary<string, PluginTrustRecord> Custom, Dictionary<string, PluginOfficialRecord>? Official = null);

/// <param name="Files">The hash of every file of the installed version, by its path relative to the version folder, written with <c>/</c>.</param>
internal sealed record PluginOfficialRecord(string Version, Dictionary<string, string> Files);

/// <summary>
/// Only the version of <c>plugin-trust.json</c>, which every version of the file keeps; the other fields are skipped. Whatever
/// JSON it is, as the file is not damaged if a later Dictum spells it another way.
/// </summary>
internal sealed record PluginTrustVersion(JsonElement Version);

/// <param name="Files">The hash of each program file, by its path relative to <paramref name="Folder"/>, written with <c>/</c>.</param>
internal sealed record PluginTrustRecord(string Folder, string Executable, Dictionary<string, string> Files);
