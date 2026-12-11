using System.CommandLine;
using System.Text.Json;
using Dictum.Cli.Output;
using Dictum.Core.Configuration;
using Dictum.Core.Text;
using Dictum.Host;
using Dictum.Plugins;
using Dictum.Setup;

namespace Dictum.Cli.Commands;

internal static class ModelsCommand
{
    public static Command Create()
    {
        var command = new Command("models", "List and download the speech models Dictum knows about");

        var json = new Option<bool>("--json") { Description = "Print JSON" };
        var all = new Option<bool>("--all") { Description = "Include models meant for tests" };
        var list = new Command("list", "Show catalog models, the models of plugins you added, whether they are installed, and other model files in the models directory") { json, all };
        list.SetAction((parse, ct) => CliApp.RunAsync(parse, (context, _) =>
        {
            var rows = Rows(context, parse.GetValue(all));
            if (parse.GetValue(json))
            {
                context.Out.WriteLine(JsonSerializer.Serialize(rows, CliJsonContext.Readable.ListModelJson));
                return Task.FromResult(ExitCodes.Success);
            }

            foreach (var row in rows)
            {
                var listed = row.InCatalog || row.Plugin is not null;
                var state = listed ? (row.Installed ? "installed" : "-") : "present";
                var id = listed ? row.Id : "(not in catalog)";
                var note = row.SetLanguage ? "" : " · the language can't be set";
                context.Out.WriteLine($"{state,-9}  {TerminalText.Show(id),-28} {SetupRunner.Format(row.Size),8}  {TerminalText.Show(row.Title)}{note}");
            }

            context.Error.WriteLine($"Models directory: {TerminalText.Show(context.Paths.ModelsDirectory)}");
            return Task.FromResult(ExitCodes.Success);
        }, ct));

        var ids = new Argument<string[]>("ids")
        {
            Description = "Catalog ids, e.g. whisper-small-q8, or <plugin>/<model> for a model of a plugin you added",
            Arity = ArgumentArity.OneOrMore,
        };
        var pull = new Command("pull", "Download models, and the plugin a model runs on, into the downloads folder (resumes after interruptions, checks SHA-256)") { ids };
        pull.SetAction((parse, ct) => CliApp.RunAsync(parse, async (context, token) =>
        {
            var config = context.TryLoadConfig();
            var entries = (parse.GetValue(ids) ?? []).Select(id => Entry(context, config, id, toDownload: true)).ToList();
            var plugins = context.OfficialPlugins(context.Paths);
            PrintDownloads(context, entries, plugins);
            using var http = CliContext.DownloadClient();
            using var view = new SetupProgressView(context.Error, redraw: !Console.IsErrorRedirected);
            var runner = new SetupRunner(new FileDownloader(http), context.Paths, CliContext.Catalog, plugins);
            await runner.DownloadAsync(entries, HardwareProbe.Detect(context.Paths).FreeDiskBytes, view, token).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                context.WriteValue(ModelFiles.Location(context.Paths, entry));
            }

            return ExitCodes.Success;
        }, ct));

        var deleteIds = new Argument<string[]>("ids") { Description = "Catalog ids, or <plugin>/<model>, of downloaded models", Arity = ArgumentArity.OneOrMore };
        var delete = new Command("delete", "Delete downloaded models that no profile uses, and a plugin of Dictum's that no model needs any more") { deleteIds };
        delete.SetAction((parse, ct) => CliApp.RunAsync(parse, (context, _) =>
        {
            var config = context.TryLoadConfig();
            var entries = (parse.GetValue(deleteIds) ?? []).Select(id => Entry(context, config, id, toDownload: false)).ToList();
            foreach (var entry in entries)
            {
                if (ModelUse.ProfilesUsing(config, context.Paths, entry) is { Count: > 0 } profiles)
                {
                    throw new ConfigException($"{entry.Id} is used by profile(s) {string.Join(", ", profiles)}; choose another model there first.");
                }
            }

            foreach (var entry in entries)
            {
                var location = ModelFiles.Location(context.Paths, entry);
                if (Delete(context.Paths, entry))
                {
                    context.WriteValue(location);
                }
                else
                {
                    context.Error.WriteLine($"{TerminalText.Show(entry.Id)} is not installed");
                }
            }

            RemoveUnusedPlugins(context, config, entries);
            return Task.FromResult(ExitCodes.Success);
        }, ct));

        command.Add(list);
        command.Add(pull);
        command.Add(Folder());
        command.Add(delete);
        return command;
    }

    /// <summary>A folder the user names for downloads: an absolute path, created when only the folder itself is missing.</summary>
    /// <exception cref="ConfigException">The path is relative, or its parent folder does not exist either.</exception>
    internal static string ChosenFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder))
        {
            throw new ConfigException($"The downloads folder must be an absolute path: {folder}");
        }

        if (!Directory.Exists(folder))
        {
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) is not { } parent || !Directory.Exists(parent))
            {
                throw new ConfigException($"{folder} does not exist, and neither does the folder it would go in; choose a folder on a connected drive.");
            }

            Directory.CreateDirectory(folder);
        }

        return folder;
    }

    private static Command Folder()
    {
        var path = new Argument<string?>("path") { Description = "The new downloads folder, an absolute path; created when its parent exists", Arity = ArgumentArity.ZeroOrOne };
        var move = new Option<bool>("--move") { Description = "Move the models already downloaded into the new folder" };
        var reset = new Option<bool>("--reset") { Description = "Use the data folder again" };
        var folder = new Command("folder", "Print the folder that downloads go to, or choose another") { path, move, reset };
        folder.SetAction((parse, ct) => CliApp.RunAsync(parse, async (context, token) =>
        {
            var requested = parse.GetValue(path);
            var resetting = parse.GetValue(reset);
            if (requested is null && !resetting)
            {
                context.WriteValue(context.Paths.DownloadsDirectory);
                return ExitCodes.Success;
            }

            if (requested is not null && resetting)
            {
                throw new ConfigException("Give a folder or --reset, not both.");
            }

            var config = context.TryLoadConfig() ?? throw new ConfigException("No config yet; run 'dictum init --downloads-dir <path>' instead.");
            var target = resetting ? null : ChosenFolder(requested!);
            var next = context.Paths.WithDownloads(target);
            DownloadsMove plan;
            try
            {
                plan = DownloadsMover.Plan(context.Paths, next.DownloadsDirectory);
            }
            catch (ArgumentException ex)
            {
                throw new ConfigException(ex.Message);
            }

            var moving = parse.GetValue(move) && plan.Files.Count > 0;
            if (moving)
            {
                context.Error.WriteLine($"Moving {plan.Files.Count} file(s), {SetupRunner.Format(plan.Bytes)}, to {TerminalText.Show(plan.To)}");
                using var view = new SetupProgressView(context.Error, redraw: !Console.IsErrorRedirected);
                var progress = new SyncProgress<long>(copied => view.Bar(copied, plan.Bytes));
                await DownloadsMover.CopyAsync(plan, HardwareProbe.FreeDiskBytesAt(next.DownloadsDirectory), progress, token).ConfigureAwait(false);
            }

            // The copy is complete before the config names the new folder, and the old files go only after the save.
            context.SaveValidated(config with { General = config.General with { DownloadsDirectory = target } });
            context.Error.WriteLine($"Downloads folder: {TerminalText.Show(next.DownloadsDirectory)}");
            if (moving)
            {
                if (DownloadsMover.DeleteSources(plan) is { Count: > 0 } left)
                {
                    context.Error.WriteLine($"warning: these could not be deleted from {TerminalText.Show(plan.From)}: {TerminalText.Show(string.Join(", ", left))}");
                }
            }
            else if (plan.Files.Count > 0)
            {
                context.Error.WriteLine(
                    $"{plan.Files.Count} file(s), {SetupRunner.Format(plan.Bytes)}, stay in {TerminalText.Show(plan.From)}, where Dictum no longer looks; move them to {TerminalText.Show(plan.To)} to use them.");
            }

            return ExitCodes.Success;
        }, ct));

        return folder;
    }

    /// <summary>
    /// The catalog entry for <paramref name="id"/>, or for <c>&lt;plugin&gt;/&lt;model&gt;</c> the model of a plugin the user
    /// added, as its <c>plugin.json</c> lists it. Before a download that plugin must be confirmed as it is now: its
    /// manifest names the files, so a changed one could point the download anywhere.
    /// </summary>
    /// <exception cref="ConfigException">The plugin is not added, cannot be read, is not confirmed, or lists no such model.</exception>
    private static CatalogEntry Entry(CliContext context, DictumConfig? config, string id, bool toDownload)
    {
        if (!PluginModels.TrySplit(id, out var pluginId, out var modelId))
        {
            return CliContext.Catalog.Get(id);
        }

        if (config?.Plugins.GetValueOrDefault(pluginId) is not { } registration)
        {
            throw new ConfigException($"Plugin '{TerminalText.Show(pluginId)}' is not added.");
        }

        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(registration.Path));
        var shown = TerminalText.Show(folder);
        PluginManifest manifest;
        try
        {
            manifest = PluginManifest.Load(folder);
        }
        catch (PluginManifestException ex)
        {
            throw new ConfigException(ex.Message);
        }

        if (toDownload)
        {
            var trust = new PluginTrustStore(context.Paths.PluginTrustFile, context.Log).Check(pluginId, folder, manifest.ExecutablePath(folder));
            switch (trust.Trust)
            {
                case PluginTrust.Changed:
                    throw new ConfigException(
                        $"Plugin {pluginId} changed since you added it ({TerminalText.Show(trust.ChangedFile)}); confirm it again with 'dictum plugins add \"{shown}\"' before downloading its models.");
                case PluginTrust.NotConfirmed:
                    throw new ConfigException($"Plugin {pluginId} has not been confirmed on this computer; confirm it with 'dictum plugins add \"{shown}\"' first.");
            }
        }

        return manifest.Models?.FirstOrDefault(m => m.Id == modelId) is { } model
            ? PluginModels.Entry(pluginId, model)
            : throw new ConfigException($"Plugin '{pluginId}' has no model '{TerminalText.Show(modelId)}'.");
    }

    /// <summary>What a pull downloads, before it starts: each plugin and model still missing, its size, and the hosts it comes from.</summary>
    private static void PrintDownloads(CliContext context, IReadOnlyList<CatalogEntry> entries, OfficialPlugins plugins)
    {
        var lines = new List<(string Name, long Size, IEnumerable<string> Urls)>();
        lines.AddRange(SetupRunner.MissingArchives(CliContext.Catalog, plugins, entries)
            .Select(a => (SetupRunner.ArchiveName(a.Plugin), a.Archive.Size, (IEnumerable<string>)[a.Archive.Url])));
        lines.AddRange(entries.Where(e => !ModelFiles.IsInstalled(context.Paths, e)).Distinct()
            .Select(e => (e.Title, e.Size, e.Files.Select(f => f.Url))));
        if (lines.Count == 0)
        {
            return;
        }

        context.Error.WriteLine($"Dictum will download {SetupRunner.Format(lines.Sum(l => l.Size))}:");
        foreach (var (name, size, urls) in lines)
        {
            var hosts = string.Join(", ", urls.Select(u => new Uri(u).Host).Distinct(StringComparer.OrdinalIgnoreCase));
            context.Error.WriteLine($"  {TerminalText.Show(name)}, {SetupRunner.Format(size)}, from {TerminalText.Show(hosts)}");
        }
    }

    /// <summary>Deletes the model's file, or the folder of a plugin's model, with what a download left half done.</summary>
    private static bool Delete(Core.AppPaths paths, CatalogEntry entry)
    {
        if (entry.Plugin is not null)
        {
            var folder = ModelFiles.Location(paths, entry);
            if (!Directory.Exists(folder))
            {
                return false;
            }

            Directory.Delete(folder, recursive: true);
            return true;
        }

        var file = paths.ResolveModel(entry.File);
        var found = false;
        foreach (var path in new[] { file, FileDownloader.PartialPath(file) }.Where(File.Exists))
        {
            File.Delete(path);
            found = true;
        }

        return found;
    }

    /// <summary>
    /// Removes each of Dictum's plugins that ran a deleted model and that nothing needs now: no other model of it is
    /// downloaded, and no speech provider in the config runs it.
    /// </summary>
    private static void RemoveUnusedPlugins(CliContext context, DictumConfig? config, IReadOnlyList<CatalogEntry> deleted)
    {
        var plugins = context.OfficialPlugins(context.Paths);
        foreach (var plugin in CliContext.Catalog.PluginsFor(deleted))
        {
            var needed = CliContext.Catalog.ModelsOf(plugin.Id).Any(m => ModelFiles.IsInstalled(context.Paths, m))
                || (config is not null && !config.Plugins.ContainsKey(plugin.Id)
                    && config.Stt.Values.OfType<PluginSttConfig>().Any(s => s.Plugin == plugin.Id));
            if (needed || !Directory.Exists(Path.Combine(context.Paths.PluginsDirectory, plugin.Id)))
            {
                continue;
            }

            plugins.Remove(plugin.Id);
            context.Error.WriteLine($"Removed plugin {plugin.Title} {plugin.Version}, which no other model uses.");
        }
    }

    private static List<ModelJson> Rows(CliContext context, bool includeHidden)
    {
        var paths = context.Paths;
        var rows = CliContext.Catalog.Entries
            .Where(e => includeHidden || !e.Hidden)
            .Select(e => Row(paths, e, e.Id, inCatalog: true))
            .ToList();
        foreach (var (pluginId, registration) in context.TryLoadConfig()?.Plugins ?? [])
        {
            // A plugin whose manifest cannot be read lists nothing here; 'dictum plugins list' says what is wrong with it.
            if (TryLoad(registration.Path) is { Models: { } models })
            {
                rows.AddRange(models.Select(m => Row(paths, PluginModels.Entry(pluginId, m), $"{pluginId}/{m.Id}", inCatalog: false)));
            }
        }

        if (Directory.Exists(paths.ModelsDirectory))
        {
            rows.AddRange(Directory.EnumerateFiles(paths.ModelsDirectory)
                .Where(f => Path.GetExtension(f) is ".bin" or ".gguf" && CliContext.Catalog.ForFile(f) is null)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(f => new ModelJson(Path.GetFileName(f), "file", Path.GetFileName(f), Path.GetFileName(f), new FileInfo(f).Length, Installed: true, InCatalog: false)));
        }

        return rows;
    }

    private static ModelJson Row(Core.AppPaths paths, CatalogEntry entry, string id, bool inCatalog) =>
        new(id, KindName(entry.Kind), entry.Title, entry.File, entry.Size, ModelFiles.IsInstalled(paths, entry), inCatalog, entry.Plugin, entry.SetLanguage);

    /// <summary>The kind as catalog.json spells it.</summary>
    private static string KindName(CatalogKind kind) => kind switch
    {
        CatalogKind.Whisper => "whisper",
        CatalogKind.Vad => "vad",
        CatalogKind.PluginModel => "plugin-model",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static PluginManifest? TryLoad(string folder)
    {
        try
        {
            return PluginManifest.Load(Path.GetFullPath(folder));
        }
        catch (PluginManifestException)
        {
            return null;
        }
    }
}
