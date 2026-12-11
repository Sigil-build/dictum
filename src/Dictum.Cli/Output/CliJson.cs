using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dictum.Core.Diagnostics;
using Dictum.Core.History;
using Dictum.Core.Pipeline;
using Dictum.Host.Ipc;

namespace Dictum.Cli.Output;

/// <summary>Stable <c>--json</c> schema of a transcription.</summary>
internal sealed record TranscriptionJson(
    string Text,
    string RawText,
    string? Language,
    string Profile,
    string Provider,
    string? Backend,
    long AudioMs,
    long TotalMs,
    IReadOnlyList<StageJson> Stages,
    bool Skipped)
{
    public static TranscriptionJson From(DictationResult result) => new(
        result.Text,
        result.RawText,
        result.Language,
        result.ProfileId,
        result.Provider,
        result.Backend,
        (long)result.AudioDuration.TotalMilliseconds,
        (long)result.Stages.Where(s => s.Stage != StageTiming.Record).Sum(s => s.Elapsed.TotalMilliseconds),
        [.. result.Stages.Select(StageJson.From)],
        result.Skipped);
}

internal sealed record StageJson(string Stage, long Ms)
{
    public static StageJson From(StageTiming timing) => new(timing.Stage, (long)timing.Elapsed.TotalMilliseconds);
}

internal sealed record ProcessJson(string Text, string Input, IReadOnlyList<StageJson> Stages);

internal sealed record DeviceJson(string Id, string Name, string HostApi, int Channels, double SampleRate, bool IsDefault);

/// <param name="Plugin">The plugin that runs the model, for a model of a plugin; none for a Whisper or VAD model or a loose file.</param>
/// <param name="SetLanguage">Whether the model takes the language Dictum asks for; false for one that always detects it.</param>
internal sealed record ModelJson(string Id, string Kind, string Title, string File, long Size, bool Installed, bool InCatalog, string? Plugin = null, bool SetLanguage = true);

/// <param name="Kind"><c>built-in</c> or <c>custom</c> (a plugin the user added).</param>
internal sealed record PluginJson(string Id, string Name, string? Version, string Kind, string? Path, string State);

internal sealed record InitJson(string Config, string SpeechModel, IReadOnlyList<string> Downloaded, string Cleanup, bool? Autostart);

/// <param name="Docs">The URL of the troubleshooting section that explains the row; null for a row that is OK.</param>
internal sealed record CheckJson(string Name, HealthLevel Level, string Detail, string? Hint, string? Docs);

internal sealed record DoctorJson(string Version, string Os, string Rid, IReadOnlyList<CheckJson> Checks);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranscriptionJson))]
[JsonSerializable(typeof(ProcessJson))]
[JsonSerializable(typeof(List<DeviceJson>))]
[JsonSerializable(typeof(DoctorJson))]
[JsonSerializable(typeof(List<ModelJson>))]
[JsonSerializable(typeof(List<PluginJson>))]
[JsonSerializable(typeof(InitJson))]
[JsonSerializable(typeof(List<HistoryEntry>))]
[JsonSerializable(typeof(DaemonStatus))]
[JsonSerializable(typeof(IpcEvent))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
    /// <summary>Keeps non-ASCII text (e.g. Cyrillic) readable instead of \u-escaped.</summary>
    public static CliJsonContext Readable { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<HealthLevel>(JsonNamingPolicy.CamelCase) },
    });
}
