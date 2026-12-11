using System.CommandLine;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dictum.Cli.Output;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Core.Docs;
using Dictum.Core.Text;
using Dictum.Host.Diagnostics;
using Dictum.Platform;

namespace Dictum.Cli.Commands;

internal static class DoctorCommand
{
    /// <summary>Width of the check name column; hints line up under the details.</summary>
    private const int NameWidth = 22;

    public static Command Create()
    {
        var json = new Option<bool>("--json") { Description = "Print JSON" };
        var command = new Command("doctor", "Check config, microphone and every provider, with hints for anything broken") { json };
        command.SetAction((parse, ct) => CliApp.RunAsync(parse, async (context, token) =>
        {
            DictumConfig? config = null;
            ConfigException? error = null;
            IReadOnlyList<ConfigIssue> warnings = [];
            try
            {
                config = context.TryLoadConfig();
                warnings = config is null ? [] : context.Store.LoadWithIssues().Warnings;
            }
            catch (ConfigException ex)
            {
                error = ex;
            }

            var results = await DoctorChecks.RunAsync(
                DoctorInputs.ForCli(context.ConfigPath, config, error, warnings, context.Paths, context.Platform, context.Host, context.SocketPath, CliContext.Catalog),
                token).ConfigureAwait(false);
            // The pages in the UI language: the config's, or the system's when there is none or it failed to load.
            var language = DocsLinks.Language(config?.General.UiLanguage, CultureInfo.CurrentUICulture);
            var checks = results.Select(c => new CheckJson(c.Name, c.Status.Level, c.Status.Detail, c.Status.Hint, Docs(c, language))).ToList();

            if (parse.GetValue(json))
            {
                var report = new DoctorJson(CliApp.Version, RuntimeInformation.OSDescription, RuntimeInformation.RuntimeIdentifier, checks);
                context.Out.WriteLine(JsonSerializer.Serialize(report, CliJsonContext.Readable.DoctorJson));
            }
            else
            {
                context.Out.WriteLine($"dictum {CliApp.Version} on {RuntimeInformation.OSDescription} ({RuntimeInformation.RuntimeIdentifier})");
                foreach (var check in checks)
                {
                    context.Out.WriteLine($"{Label(check.Level)} {TerminalText.Show(check.Name),-NameWidth} {TerminalText.Show(check.Detail)}");
                    if (check.Hint is not null && check.Level != HealthLevel.Ok)
                    {
                        context.Out.WriteLine($"     {"",-NameWidth} → {TerminalText.Show(check.Hint)}");
                    }

                    if (check.Docs is not null)
                    {
                        context.Out.WriteLine($"     {"",-NameWidth} see: {check.Docs}");
                    }
                }
            }

            return checks.Any(c => c.Level == HealthLevel.Error) ? ExitCodes.Error : ExitCodes.Success;
        }, ct));

        return command;
    }

    /// <summary>The troubleshooting section that explains <paramref name="check"/>, in <paramref name="language"/>; null when the row is OK.</summary>
    private static string? Docs(PlatformCheck check, string language) =>
        check.Status.Level == HealthLevel.Ok
            ? null
            : DocsLinks.For(DocsPage.Troubleshooting, language, DoctorDocs.AnchorFor(check.Name)).AbsoluteUri;

    private static string Label(HealthLevel level) => level switch
    {
        HealthLevel.Ok => "  OK",
        HealthLevel.Warning => "WARN",
        _ => " ERR",
    };
}
