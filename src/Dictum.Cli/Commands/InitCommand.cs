using System.CommandLine;
using System.Text.Json;
using Dictum.Cli.Output;
using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Core.Text;
using Dictum.Core.Vocabulary;
using Dictum.Host;
using Dictum.Host.Ipc;
using Dictum.Platform;
using Dictum.Setup;

namespace Dictum.Cli.Commands;

/// <summary>
/// Sets Dictum up: asks a few questions, downloads the chosen models (resumable, SHA-256 checked) and writes the
/// config last. Re-running it changes only what the answers change.
/// </summary>
internal static class InitCommand
{
    private const string NoCleanup = "none";
    private const string GpuAuto = "auto";
    private const string GpuCpu = "cpu";

    public static Command Create()
    {
        var yes = new Option<bool>("--yes", "-y") { Description = "Do not ask: use the options given and keep or recommend everything else" };
        var language = new Option<string?>("--language") { Description = "Language you dictate in: one code such as uk, several such as \"uk, en\" to pick from, or auto" };
        var stt = new Option<string?>("--stt") { Description = "Speech model id (see 'dictum models list')" };
        var llm = new Option<string?>("--llm") { Description = "Text cleanup: none, or the base URL of an OpenAI-compatible server, e.g. http://192.168.1.10:8080/v1" };
        var llmModel = new Option<string?>("--llm-model") { Description = "Model name on that server" };
        var llmApiKey = new Option<string?>("--llm-api-key") { Description = "API key for that server: env:VAR, secret:name, or the key itself (then kept in the OS secret store)" };
        var vocabFile = new Option<string?>("--vocab-file") { Description = "Words to add to the profile, one per line" };
        var autostart = new Option<bool>("--autostart") { Description = "Start Dictum at login: the desktop app when dictum-gui sits next to dictum, otherwise the daemon" };
        var gpu = new Option<string?>("--gpu") { Description = "auto (default) or cpu" };
        var downloadsDir = new Option<string?>("--downloads-dir") { Description = "Folder for models and other downloads (default: the data folder)" };
        gpu.AcceptOnlyFromAmong(GpuAuto, GpuCpu);
        var json = new Option<bool>("--json") { Description = "Print a JSON summary" };

        var command = new Command("init", "Set Dictum up: choose and download a speech model, cleanup and your words")
        {
            yes, language, stt, llm, llmModel, llmApiKey, vocabFile, autostart, gpu, downloadsDir, json,
        };

        command.SetAction((parse, ct) => CliApp.RunAsync(parse, async (context, token) =>
        {
            var interactive = !parse.GetValue(yes);
            if (interactive && Console.IsInputRedirected)
            {
                throw new ConfigException("Input is not a terminal. Run 'dictum init --yes' with options; see 'dictum init --help'.");
            }

            var prompt = new ConsolePrompt(context.Error);
            var current = context.TryLoadConfig();
            var chosenDownloads = parse.GetValue(downloadsDir) is { } given ? ModelsCommand.ChosenFolder(given) : null;
            var paths = chosenDownloads is null ? context.Paths : context.Paths.WithDownloads(chosenDownloads);
            var hardware = HardwareProbe.Detect(paths);
            var catalog = CliContext.Catalog;
            var defaults = SetupPlanner.Defaults(current, hardware, catalog, m => File.Exists(paths.ResolveModel(m)));
            context.Error.WriteLine(hardware.GpuName is null
                ? "No GPU that Whisper can use was found; recommending a model that is fast on a CPU."
                : $"GPU: {HardwareText.Gpu(hardware)}.");

            var languageAnswer = parse.GetValue(language)
                ?? (interactive ? AskLanguage(context, prompt, defaults.Language) : defaults.Language);
            CheckLanguage(context, languageAnswer);

            var recommended = SetupPlanner.RecommendSpeechModel(hardware);
            var plugins = context.OfficialPlugins(paths);
            var sttAnswer = parse.GetValue(stt)
                ?? (interactive ? ChooseModel(prompt, catalog, plugins.IsInstalled, languageAnswer, defaults, recommended) : defaults.SpeechModel);

            var (server, pendingSecret) = AskCleanup(context, prompt, interactive, parse.GetValue(llm), parse.GetValue(llmModel), parse.GetValue(llmApiKey), current, defaults.Server);
            var words = await AskWordsAsync(prompt, interactive, parse.GetValue(vocabFile), token).ConfigureAwait(false);
            var autostartAnswer = AskAutostart(context, prompt, interactive, parse.GetValue(autostart));

            var answers = new SetupAnswers(
                languageAnswer,
                sttAnswer,
                server is null ? CleanupChoice.None : CleanupChoice.ExistingServer,
                server,
                words,
                ForceCpu: parse.GetValue(gpu) == GpuCpu,
                DownloadsDirectory: chosenDownloads ?? defaults.DownloadsDirectory);
            var plan = SetupPlanner.Plan(current, answers, catalog, e => ModelFiles.IsInstalled(paths, e), plugins.IsInstalled);
            WarnIfTheLanguageCannotBeTold(context, catalog, sttAnswer, languageAnswer, plan.Config);
            if (!ConfirmDownloads(context, prompt, interactive, plan))
            {
                return ExitCodes.Success;
            }

            if (server is not null)
            {
                await WarnIfUnreachableAsync(context, plan.Config, pendingSecret, token).ConfigureAwait(false);
            }

            await RunSetupAsync(context, current, plan, hardware, pendingSecret, context.Platform.Secrets, token).ConfigureAwait(false);
            await ApplyAutostartAsync(context, autostartAnswer, token).ConfigureAwait(false);
            await ReportReadinessAsync(context, autostartAnswer, token).ConfigureAwait(false);
            context.Error.WriteLine($"Add words any time: dictum vocab add --profile {plan.Config.Profiles[0].Id} \"Notepad++\" \"VS Code\"");

            context.Out.WriteLine(parse.GetValue(json)
                ? JsonSerializer.Serialize(
                    new InitJson(context.ConfigPath, sttAnswer ?? defaults.KeptModelFile ?? "", [.. plan.Downloads.Select(d => d.Id)], server?.BaseUrl ?? NoCleanup, autostartAnswer),
                    CliJsonContext.Readable.InitJson)
                : context.ConfigPath);
            return ExitCodes.Success;
        }, ct));

        return command;
    }

    private static string AskLanguage(CliContext context, ConsolePrompt prompt, string defaultValue)
    {
        while (true)
        {
            var answer = prompt.Ask("Language you dictate in: one code such as uk, several such as uk, en to pick from on each dictation, or auto", defaultValue);
            if (ConfigValidator.IsValidLanguage(answer))
            {
                return answer;
            }

            context.Error.WriteLine($"'{answer}' is not a language setting. Enter one code such as uk, codes separated by commas such as uk, en, or auto.");
        }
    }

    internal static void CheckLanguage(CliContext context, string language)
    {
        if (!ConfigValidator.IsValidLanguage(language))
        {
            throw ProfileResolver.InvalidLanguage(language);
        }

        if (LanguageList.Parse(language) is { } codes && LanguageList.SimilarWarning(codes) is { } similar)
        {
            context.Error.WriteLine($"warning: {similar}");
        }
    }

    /// <summary>Returns a catalog id, or null to keep the current model file.</summary>
    /// <remarks>
    /// A plugin model is offered only when its plugin has a build for this system, and its size counts the plugin
    /// when that still has to be downloaded.
    /// </remarks>
    private static string? ChooseModel(
        ConsolePrompt prompt, Catalog catalog, Func<CatalogPlugin, bool> isPluginInstalled, string language, SetupDefaults defaults, string recommended)
    {
        string? PluginPart(CatalogEntry model)
        {
            if (model.Plugin is null)
            {
                return "";
            }

            var plugin = catalog.FindPlugin(model.Plugin)!;
            return isPluginInstalled(plugin) ? ""
                : plugin.Archive(RuntimeIds.Current) is { } archive ? $" + {plugin.Title} plugin {SetupRunner.Format(archive.Size)}"
                : null;
        }

        var models = catalog.Entries
            .Where(e => e is { Kind: CatalogKind.Whisper or CatalogKind.PluginModel, Hidden: false } && e.Understands(language) && PluginPart(e) is not null)
            .ToList();
        var options = models.Select(m => $"{m.Title}, {SetupRunner.Format(m.Size)}{PluginPart(m)}{(m.Id == recommended ? " (recommended)" : "")}").ToList();
        if (defaults.KeptModelFile is { } kept)
        {
            options.Insert(0, $"Keep {kept} (current)");
            var choice = prompt.Choose("Speech model:", options, 0);
            return choice == 0 ? null : models[choice - 1].Id;
        }

        var index = Math.Max(0, models.FindIndex(m => m.Id == (defaults.SpeechModel ?? recommended)));
        return models[prompt.Choose("Speech model:", options, index)].Id;
    }

    /// <summary>Returns the server to use (null for no cleanup) and a key value still to be written to the secret store.</summary>
    internal static (ExistingLlmServer? Server, PendingSecret? Pending) AskCleanup(
        CliContext context,
        ConsolePrompt prompt,
        bool interactive,
        string? llm,
        string? llmModel,
        string? llmApiKey,
        DictumConfig? config,
        ExistingLlmServer? current)
    {
        if (llm is not null)
        {
            if (llm == NoCleanup)
            {
                return (null, null);
            }

            var model = llmModel ?? current?.Model ?? throw new ConfigException("Pass --llm-model with --llm <url>.");
            var (key, pending) = llmApiKey is null ? (SetupPlanner.CarriedApiKey(current, llm), null) : KeepKeyOutOfConfig(context, llmApiKey, config);
            return (new ExistingLlmServer(llm, model, key), pending);
        }

        if (!interactive)
        {
            return (current, null);
        }

        var choice = prompt.Choose(
            "Clean up punctuation and typos with a language model?",
            ["No", "Yes, with a server I already run (llama-server, llama-swap, Ollama or any OpenAI-compatible API)"],
            current is null ? 0 : 1);
        if (choice == 0)
        {
            return (null, null);
        }

        var baseUrl = AskServerUrl();
        while (!ConfigValidator.IsHttpUrl(baseUrl))
        {
            context.Error.WriteLine($"'{baseUrl}' is not a server URL; it starts with http:// or https://, e.g. {DefaultConfig.LocalServerUrl}.");
            baseUrl = AskServerUrl();
        }

        var modelName = prompt.Ask("Model name on that server", current?.Model);
        var apiKey = SetupPlanner.CarriedApiKey(current, baseUrl);
        PendingSecret? pendingSecret = null;
        var typed = prompt.ReadHidden(apiKey is null
            ? "API key (Enter if the server needs none): "
            : "API key (Enter keeps the current one, - for none): ");
        if (typed == "-")
        {
            apiKey = null;
        }
        else if (typed.Length > 0)
        {
            try
            {
                (apiKey, pendingSecret) = KeepKeyOutOfConfig(context, typed, config);
            }
            catch (ConfigException ex)
            {
                context.Error.WriteLine($"warning: {TerminalText.Show(ex.Message)}");
            }
        }

        return (new ExistingLlmServer(baseUrl, modelName, apiKey), pendingSecret);

        string AskServerUrl() => prompt.Ask("Server URL, including /v1", current?.BaseUrl ?? DefaultConfig.LocalServerUrl);
    }

    private static async Task<List<string>> AskWordsAsync(ConsolePrompt prompt, bool interactive, string? vocabFile, CancellationToken ct)
    {
        var words = new List<string>();
        if (vocabFile is not null)
        {
            words.AddRange(VocabularyList.ParseLines(await File.ReadAllTextAsync(vocabFile, ct).ConfigureAwait(false)));
        }

        if (interactive)
        {
            var typed = prompt.Ask("Names, apps and terms the recognizer gets wrong, comma-separated (Enter to skip)", null);
            words.AddRange(typed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }

        return words;
    }

    /// <exception cref="ConfigException">A key given as a value, and no secret store to keep it in.</exception>
    private static (string Reference, PendingSecret? Pending) KeepKeyOutOfConfig(CliContext context, string key, DictumConfig? config)
    {
        if (!ConfigValueResolver.IsReference(key) && context.Platform.Secrets is UnavailableSecretStore)
        {
            throw new ConfigException(
                "This system has no secret store Dictum can use, and the key is not written to the config in plain text. Pass it as env:VAR instead.");
        }

        return CleanupKey.KeepOutOfConfig(key, config);
    }

    /// <summary>Lists what the plan downloads and asks to go on; false when the answer is no.</summary>
    /// <summary>
    /// Said before the downloads, with --yes too: a model that cannot be told the language never hears the profile's
    /// list. Naming the first profile, the one init sets up.
    /// </summary>
    private static void WarnIfTheLanguageCannotBeTold(CliContext context, Catalog catalog, string? model, string language, DictumConfig config)
    {
        if (model is null || LanguageList.Parse(language) is not { Count: > 0 } || catalog.Find(model) is not { SetLanguage: false } entry)
        {
            return;
        }

        var profile = config.Profiles[0];
        context.Error.WriteLine($"warning: {LanguageWarning.Text(entry.Title, profile.Name ?? profile.Id, language, entry.Languages)}");
    }

    private static bool ConfirmDownloads(CliContext context, ConsolePrompt prompt, bool interactive, SetupPlan plan)
    {
        var plugins = plan.Plugins ?? [];
        if (plan.Downloads.Count == 0 && plugins.Count == 0)
        {
            context.Error.WriteLine("All model files are already in place.");
            return true;
        }

        context.Error.WriteLine($"Dictum will download {SetupRunner.Format(plan.DownloadBytes)}:");

        // The plugin first, as it is installed first: its models are no use without it.
        foreach (var plugin in plugins)
        {
            if (plugin.Archive(RuntimeIds.Current) is { } archive)
            {
                context.Error.WriteLine($"  {SetupRunner.ArchiveName(plugin)}, {SetupRunner.Format(archive.Size)}, {plugin.Licence.Name} licence");
                context.Error.WriteLine($"    from {archive.Url}");
            }
        }

        foreach (var download in plan.Downloads)
        {
            context.Error.WriteLine($"  {download.Title}, {SetupRunner.Format(download.Size)}, {download.Licence.Name} licence");
            foreach (var file in download.Files)
            {
                context.Error.WriteLine($"    from {file.Url}");
            }
        }

        if (interactive && !prompt.Confirm("Continue?", defaultValue: true))
        {
            context.Error.WriteLine("Nothing was changed.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Downloads into the plan's downloads folder, stores the key, saves the config, then deletes the old clean-up entry that
    /// the saved config no longer uses.
    /// </summary>
    /// <param name="current">The config init started from.</param>
    internal static async Task RunSetupAsync(
        CliContext context,
        DictumConfig? current,
        SetupPlan plan,
        HardwareInfo hardware,
        PendingSecret? pendingSecret,
        ISecretStore secrets,
        CancellationToken ct)
    {
        using var http = CliContext.DownloadClient();
        using var view = new SetupProgressView(context.Error, redraw: !Console.IsErrorRedirected);
        var paths = context.Paths.WithDownloads(plan.Config.General.DownloadsDirectory);
        await new SetupRunner(new FileDownloader(http), paths, CliContext.Catalog, context.OfficialPlugins(paths))
            .RunAsync(plan, context.Store, hardware.FreeDiskBytes, view, ct, beforeSave: pendingSecret is null
                ? null
                : c => pendingSecret.WriteAsync(secrets, c)).ConfigureAwait(false);
        if (current is not null)
        {
            await CleanupKey.DeleteLegacyAsync(secrets, current, plan.Config, context.Log, ct).ConfigureAwait(false);
        }
    }

    private static bool? AskAutostart(CliContext context, ConsolePrompt prompt, bool interactive, bool flag)
    {
        if (context.Platform.Autostart is not { } autostart)
        {
            return null;
        }

        if (flag)
        {
            return true;
        }

        if (!interactive)
        {
            return null;
        }

        if (PathWarning() is { } warning)
        {
            context.Error.WriteLine(warning);
        }

        return prompt.Confirm("Start Dictum when you log in?", autostart.Installed is not null);
    }

    private static async Task ApplyAutostartAsync(CliContext context, bool? enable, CancellationToken ct)
    {
        if (enable is not { } on || context.Platform.Autostart is not { } autostart)
        {
            return;
        }

        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the dictum executable path.");
        var item = LoginItem.NextTo(executable, InstallLocation.AppImage);
        if (await autostart.ApplyAsync(on, item, ct).ConfigureAwait(false))
        {
            context.Error.WriteLine(on ? $"Dictum will start at login ({autostart.Location(item.App)})." : "Dictum will no longer start at login.");
        }
    }

    /// <summary>A <paramref name="pendingSecret"/> is not in the secret store yet, so the check uses a copy of the config that holds it.</summary>
    private static async Task WarnIfUnreachableAsync(CliContext context, DictumConfig config, PendingSecret? pendingSecret, CancellationToken ct)
    {
        var id = SetupPlanner.CleanupProcessorId(config);
        if (pendingSecret is not null && config.Processors[id] is LlmProcessorConfig llm)
        {
            config = ConfigStore.Parse(ConfigStore.Serialize(config));
            config.Processors[id] = llm with { ApiKey = pendingSecret.Value };
        }

        await using var host = context.CreateHost(config);
        if (host.GetProcessor(id) is IHealthCheck check)
        {
            var status = await check.CheckAsync(ct).ConfigureAwait(false);
            if (status.Level != HealthLevel.Ok)
            {
                await context.Error.WriteLineAsync($"warning: {TerminalText.Show(status.Detail)}. The setting is saved anyway; cleanup is skipped while the server is unreachable.").ConfigureAwait(false);
            }
        }
    }

    /// <summary>The config is saved by now, so a daemon that does not answer is reported, not an error.</summary>
    private static async Task ReportReadinessAsync(CliContext context, bool? autostart, CancellationToken ct)
    {
        var probe = await new IpcClient(context.SocketPath).ProbeAsync(ct).ConfigureAwait(false);
        context.Error.WriteLine(probe.Presence switch
        {
            DaemonPresence.Answering => "Done. The running daemon picks up the new config by itself; 'dictum doctor' shows the details.",
            DaemonPresence.NotAnswering => "Done. The running daemon does not answer; restart it to use the new config. 'dictum doctor' shows the details.",
            _ => autostart == true || context.Platform.Autostart?.Installed is not null
                ? "Done. Dictum starts at your next login; to start it now, run 'dictum daemon'."
                : "Done. Start dictation with 'dictum daemon'.",
        });
    }

    /// <summary>
    /// Login start records the executable path, so it breaks when Dictum runs from a folder that gets cleaned up. Inside an
    /// AppImage that is the AppImage file, not its temporary mount.
    /// </summary>
    private static string? PathWarning()
    {
        if (Environment.ProcessPath is not { } running)
        {
            return null;
        }

        var executable = InstallLocation.Lasting(running, InstallLocation.AppImage);

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return executable.StartsWith(downloads, PathComparison.Current) || executable.StartsWith(Path.GetTempPath(), PathComparison.Current)
            ? $"warning: Dictum runs from {Path.GetDirectoryName(executable)}; login start breaks if that folder is moved or cleaned. Move Dictum to a permanent folder first."
            : null;
    }
}
