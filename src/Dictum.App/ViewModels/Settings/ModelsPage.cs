using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dictum.App.Daemon;
using Dictum.App.Resources;
using Dictum.App.Settings;
using Dictum.Core;
using Dictum.Core.Configuration;
using Dictum.Core.Diagnostics;
using Dictum.Core.Docs;
using Dictum.Core.History;
using Dictum.Host;
using Dictum.Host.Ipc;
using Dictum.Setup;

namespace Dictum.App.ViewModels.Settings;

/// <summary>What the Models page uses besides the config; fakes in tests.</summary>
/// <param name="Hardware">The GPU probe; the shell runs it once, off the UI thread.</param>
/// <param name="FreeDiskBytes">Free space where the models are; <see cref="long.MaxValue"/> when unknown.</param>
/// <param name="MemoryBytes">The computer's memory, for the GPU and memory line.</param>
/// <param name="CpuCores">For the CPU speed anchors.</param>
/// <param name="Timers">A one-second tick while a file downloads, so a stall shows.</param>
/// <param name="Delay">Waits for the daemon's reload before a measurement, as the provider test does.</param>
/// <param name="Location">The downloads folder <paramref name="Paths"/> follows; null where the page cannot change it (tests).</param>
/// <param name="FreeBytesAt">Free space on the drive of another folder, before a move; <see cref="HardwareProbe.FreeDiskBytesAt"/> when null.</param>
public sealed record ModelsServices(
    AppPaths Paths,
    Catalog Catalog,
    IModelDownloads Downloads,
    Func<Task<HardwareInfo>> Hardware,
    Func<long> FreeDiskBytes,
    long MemoryBytes,
    int CpuCores,
    SpeedMeasurements Measurements,
    IDaemonChannel Channel,
    ITimers Timers,
    Func<TimeSpan, Task> Delay,
    TimeProvider Time,
    ILog Log,
    DownloadsLocation? Location = null,
    Func<string, long>? FreeBytesAt = null);

/// <summary>
/// Settings → Models: the downloads folder line with Change…, the GPU and memory line, and a card per speech model of the
/// catalog. The cards act on the shared download queue. The card list is fixed, so a card keeps its controls while it changes. Queue changes
/// arrive only while the page is shown.
/// </summary>
public sealed partial class ModelsPage : SettingsPage
{
    /// <summary>Two runs of the 6.9 s sample on a slow CPU, a model load included.</summary>
    private static readonly TimeSpan MeasureTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan DownloadTick = TimeSpan.FromSeconds(1);

    private const int MeasureRuns = 2;

    private readonly SettingsSession _session;
    private readonly ModelsServices _services;
    private readonly DownloadRate _rate;
    private IReadOnlyDictionary<string, double> _dictated = new Dictionary<string, double>();
    private HardwareInfo? _hardware;
    private Task? _probe;
    private IDisposable? _tick;
    private bool _listening;
    private DateTimeOffset? _lastSave;

    /// <summary>The folder chosen and what moving there takes, while the page asks or moves.</summary>
    private (string Folder, DownloadsMove Plan)? _move;

    /// <summary>Cancels the running move; null when none runs.</summary>
    private Action? _cancelMove;

    public ModelsPage(SettingsSession session, ModelsServices services)
    {
        _session = session;
        _services = services;
        _rate = new DownloadRate(services.Time);
        Cards =
        [
            .. services.Catalog.Entries
                .Where(e => e.Kind == CatalogKind.Whisper && (!e.Hidden || ModelFiles.IsInstalled(services.Paths, e)))
                .Select(e => new ModelCard(e, this)),
        ];
        session.Saved += () =>
        {
            _lastSave = services.Time.GetUtcNow();

            // A good save raises no Changed; the file on disk is what "Used by" and Delete also follow.
            Refresh();
        };
        session.Changed += () => Refresh();
        Refresh();
    }

    public override string Title => Strings.SettingsModels;

    public override string DocsAnchor => DocsAnchors.Settings.Models;

    public IReadOnlyList<ModelCard> Cards { get; }

    /// <summary>"Folder: D:\Dictum · 412 GB free · models use 1.6 GB".</summary>
    [ObservableProperty]
    public partial string FolderText { get; private set; } = "";

    /// <summary>The models' share of their used and free space, 0–100, for the header's bar.</summary>
    [ObservableProperty]
    public partial double DiskShare { get; private set; }

    /// <summary>Why nothing is installed when the configured folder is on a drive that is not connected.</summary>
    [ObservableProperty]
    public partial string? FolderMissingText { get; private set; }

    /// <summary>Off while the queue has work, a move asks or runs, or the config cannot be saved.</summary>
    [ObservableProperty]
    public partial bool CanChangeFolder { get; private set; }

    [ObservableProperty]
    public partial string ChangeFolderHint { get; private set; } = "";

    /// <summary>What to do first while downloads keep Change… off; null otherwise.</summary>
    [ObservableProperty]
    public partial string? FolderBusyText { get; private set; }

    /// <summary>The chosen folder is another one and the current one has models: Move, Don't move or Cancel.</summary>
    [ObservableProperty]
    public partial bool MoveAsk { get; private set; }

    [ObservableProperty]
    public partial string? MoveText { get; private set; }

    [ObservableProperty]
    public partial string? DontMoveNote { get; private set; }

    [ObservableProperty]
    public partial bool Moving { get; private set; }

    /// <summary>0–100 while the models are copied.</summary>
    [ObservableProperty]
    public partial double MoveShare { get; private set; }

    [ObservableProperty]
    public partial string? MovingText { get; private set; }

    [ObservableProperty]
    public partial string? MoveError { get; private set; }

    [ObservableProperty]
    public partial string HardwareText { get; private set; } = "";

    public override void OnShown()
    {
        if (!_listening)
        {
            _listening = true;
            _services.Downloads.Changed += OnDownloads;
            if (_services.Location is { } location)
            {
                location.Changed += OnFolder;
            }
        }

        _dictated = ReadDictations();
        Refresh();
        _ = ProbeAsync();
    }

    public override void OnHidden()
    {
        if (_listening)
        {
            _listening = false;
            _services.Downloads.Changed -= OnDownloads;
            if (_services.Location is { } location)
            {
                location.Changed -= OnFolder;
            }
        }

        _tick?.Dispose();
        _tick = null;
    }

    /// <summary>Finds the GPU once; the line, the recommendation and the estimates follow. A failed probe counts as no GPU.</summary>
    public Task ProbeAsync() => _probe ??= ProbeOnceAsync();

    /// <summary>
    /// The folder picker chose <paramref name="folder"/>: with no models in the current folder it is used at once,
    /// otherwise the page asks whether to move them. The current folder, or one inside the other, is refused.
    /// </summary>
    public void ChooseFolder(string folder)
    {
        if (!CanChangeFolder)
        {
            return;
        }

        MoveError = null;
        DownloadsMove plan;
        try
        {
            plan = DownloadsMover.Plan(_services.Paths, folder);
        }
        catch (ArgumentException ex)
        {
            MoveError = ex.Message;
            return;
        }

        if (plan.Files.Count == 0)
        {
            Apply(folder);
            Refresh();
            return;
        }

        _move = (folder, plan);
        MoveText = UiText.Format(Strings.SettingsModelsMoveAsk, Units.Size(plan.Bytes), folder);
        DontMoveNote = UiText.Format(Strings.SettingsModelsDontMoveNote, plan.From);
        MoveAsk = true;
        Refresh();
    }

    /// <summary>Copies the models, switches the config, then deletes the old files; any failure keeps the old folder.</summary>
    [RelayCommand]
    private async Task MoveAsync()
    {
        if (_move is not { } move || Moving || RefusedWhileBusy())
        {
            return;
        }

        MoveAsk = false;
        Moving = true;
        using var cancel = new CancellationTokenSource();
        _cancelMove = cancel.Cancel;
        var progress = new Progress<long>(copied =>
        {
            if (Moving)
            {
                MoveShare = 100.0 * copied / Math.Max(1, move.Plan.Bytes);
                MovingText = UiText.Format(Strings.SettingsModelsMoving, Units.Size(copied), Units.Size(move.Plan.Bytes));
            }
        });
        try
        {
            var free = (_services.FreeBytesAt ?? HardwareProbe.FreeDiskBytesAt)(move.Folder);
            await DownloadsMover.CopyAsync(move.Plan, free, progress, cancel.Token);
            if (!Apply(move.Folder))
            {
                MoveError = UiText.Format(Strings.SettingsModelsMoveFailed, _session.SaveError ?? "", move.Plan.From);
                return;
            }

            if (DownloadsMover.DeleteSources(move.Plan) is { Count: > 0 } left)
            {
                _services.Log.Warn($"Moved the models, but could not delete from {move.Plan.From}: {string.Join(", ", left)}");
                MoveError = UiText.Format(Strings.SettingsModelsMoveLeftover, move.Plan.From, string.Join(", ", left));
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Cancel: what was copied is gone again, and the old folder is still the one in use.
        }
        catch (Exception ex) when (ex is DownloadException or IOException or UnauthorizedAccessException)
        {
            _services.Log.Warn($"Moving the models to {move.Plan.To} failed: {ex.Message}");
            MoveError = UiText.Format(Strings.SettingsModelsMoveFailed, ex.Message, move.Plan.From);
        }
        finally
        {
            _cancelMove = null;
            _move = null;
            Moving = false;
            MoveShare = 0;
            MovingText = null;
            Refresh();
        }
    }

    /// <summary>Uses the new folder and leaves the models where they are, where Dictum no longer sees them.</summary>
    [RelayCommand]
    private void DontMove()
    {
        if (_move is not { } move || Moving || RefusedWhileBusy())
        {
            return;
        }

        _move = null;
        MoveAsk = false;
        Apply(move.Folder);
        Refresh();
    }

    /// <summary>Stops a running move, or drops the choice while the page asks.</summary>
    [RelayCommand]
    private void CancelMove()
    {
        if (_cancelMove is { } cancel)
        {
            cancel();
            return;
        }

        _move = null;
        MoveAsk = false;
        Refresh();
    }

    /// <summary>Queues the file; refused while a move is asked or runs, since the file would go to the folder being left.</summary>
    internal void Download(ModelCard card)
    {
        if (_move is null)
        {
            Queue(card, () => _services.Downloads.Download(card.Entry));
        }
    }

    internal void Pause(ModelCard card) => Queue(card, _services.Downloads.Pause);

    internal void Resume(ModelCard card) => Queue(card, _services.Downloads.Unpause);

    internal void Cancel(ModelCard card) => Queue(card, () => _services.Downloads.Cancel(card.Entry.Id));

    /// <summary>Deletes the file; refused while a profile uses it, even when the command comes without the button.</summary>
    internal void Delete(ModelCard card)
    {
        if (!card.CanDelete)
        {
            return;
        }

        card.Error = null;
        card.CheckText = null;
        try
        {
            var location = ModelFiles.Location(_services.Paths, card.Entry);
            if (card.Entry.Plugin is null)
            {
                File.Delete(location);
            }
            else if (Directory.Exists(location))
            {
                Directory.Delete(location, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            card.Error = UiText.Format(Strings.SettingsModelsDeleteFailed, ex.Message);
        }

        Refresh();
    }

    /// <summary>Hashes the file off the UI thread and compares it with the catalog's SHA-256.</summary>
    internal async Task VerifyAsync(ModelCard card)
    {
        card.Error = null;
        card.CheckText = Strings.SettingsModelsVerifying;
        card.Busy = true;
        try
        {
            var targets = ModelFiles.Targets(_services.Paths, card.Entry);
            var matches = await Task.Run(async () =>
            {
                foreach (var (file, path) in targets)
                {
                    if (!await FileDownloader.MatchesAsync(file, path, CancellationToken.None).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                return true;
            });
            card.CheckText = matches ? Strings.SettingsModelsVerified : Strings.SettingsModelsVerifyMismatch;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            card.CheckText = null;
            card.Error = UiText.Format(Strings.SettingsModelsVerifyFailed, ex.Message);
        }
        finally
        {
            card.Busy = false;
        }
    }

    /// <summary>Points the profile's local Whisper provider at this file; profiles that share the provider follow it.</summary>
    internal void UseIn(ModelCard card, string profileId)
    {
        if (LocalProfiles(_session.Config).FirstOrDefault(p => p.Id == profileId) is not { } profile)
        {
            return;
        }

        _session.Edit(c =>
        {
            if (c.Stt.GetValueOrDefault(profile.Provider) is WhisperLocalSttConfig local)
            {
                c.Stt[profile.Provider] = local with { Model = card.Entry.File };
            }

            return c;
        });
    }

    /// <summary>
    /// Times the built-in sample on the provider a profile uses with this file, twice: the first run may include
    /// loading the model, so the faster one counts.
    /// </summary>
    internal async Task MeasureAsync(ModelCard card)
    {
        var file = _services.Paths.ResolveModel(card.Entry.File);
        if (LocalProfiles(_session.Config).FirstOrDefault(p => SamePath(_services.Paths.ResolveModel(p.Model), file)) is not { } profile)
        {
            return;
        }

        card.Error = null;
        card.CheckText = Strings.SettingsModelsMeasuring;
        card.Busy = true;
        try
        {
            // The daemon reloads after a save; a test sent before that would run the previous model.
            _session.Flush();
            await ProviderCard.WaitForReloadAsync(_lastSave, _services.Time, _services.Delay);

            double? best = null;
            for (var run = 0; run < MeasureRuns; run++)
            {
                var answer = await _services.Channel.TrySendAsync(new IpcRequest(IpcCommand.TestStt, Stt: profile.Provider, Sample: true), CancellationToken.None, MeasureTimeout);
                if (answer is not { Ok: true, Test: { AudioSeconds: > 0 } test })
                {
                    card.CheckText = null;
                    card.Error = answer is null
                        ? Strings.SettingsProvidersNoDaemon
                        : UiText.Format(Strings.SettingsModelsMeasureFailed, answer.Error ?? Strings.SettingsProvidersTestFailed);
                    return;
                }

                // The daemon may still run the previous model, e.g. right after a reload; its speed is not this one's.
                if (!string.Equals(Path.GetFileName(test.Model), card.Entry.File, StringComparison.OrdinalIgnoreCase))
                {
                    card.CheckText = null;
                    card.Error = UiText.Format(Strings.SettingsModelsMeasureOtherModel, test.Model ?? "?");
                    return;
                }

                var ratio = test.LatencyMs / (double)TimeSpan.MillisecondsPerSecond / test.AudioSeconds.GetValueOrDefault();
                best = Math.Min(best ?? ratio, ratio);
            }

            _services.Measurements.Set(card.Entry.File, best.GetValueOrDefault());
            card.CheckText = null;
        }
        finally
        {
            card.Busy = false;
            Refresh();
        }
    }

    internal static List<LocalProfile> LocalProfiles(DictumConfig config)
    {
        var profiles = new List<LocalProfile>();
        foreach (var profile in config.Profiles)
        {
            if (config.Stt.GetValueOrDefault(profile.Stt) is WhisperLocalSttConfig local)
            {
                profiles.Add(new LocalProfile(profile.Id, profile.Name ?? profile.Id, profile.Stt, local.Model));
            }
        }

        return profiles;
    }

    /// <summary>Queue commands write downloads.json; a full or read-only disk shows on the card, never as a crash.</summary>
    private static void Queue(ModelCard card, Action command)
    {
        card.Error = null;
        try
        {
            command();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            card.Error = UiText.Format(Strings.SettingsModelsQueueFailed, ex.Message);
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison.Current);

    private async Task ProbeOnceAsync()
    {
        try
        {
            _hardware = await _services.Hardware();
        }
        catch (Exception ex)
        {
            // A broken Vulkan driver must not take Settings down.
            _services.Log.Warn($"GPU probe failed: {ex.Message}", ex);
            _hardware = new HardwareInfo(null, _services.FreeDiskBytes());
        }

        Refresh();
    }

    private void OnDownloads() => Refresh(sample: true);

    /// <summary>The folder changed, here, in the wizard or in config.json from outside; the cards look in the new place.</summary>
    private void OnFolder() => Refresh();

    /// <param name="sample">The queue reported progress: a sample for the download rate.</param>
    private void Refresh(bool sample = false)
    {
        var paths = _services.Paths;
        var items = _services.Downloads.Items;
        var profiles = LocalProfiles(_session.Config);
        var saved = LocalProfiles(_session.OnDisk);
        var estimates = SpeedEstimator.Estimate(_services.Catalog.Entries, _dictated, _services.Measurements.Ratios, _hardware, _services.CpuCores);
        var recommended = _hardware is { } hardware ? SetupPlanner.RecommendSpeechModel(hardware) : null;
        foreach (var card in Cards)
        {
            var file = paths.ResolveModel(card.Entry.File);
            var download = items.LastOrDefault(i => i.Entry.Id == card.Entry.Id);
            card.Update(new ModelCardState(
                ModelFiles.IsInstalled(paths, card.Entry),
                download,
                ProgressFor(download, sample),
                estimates.GetValueOrDefault(card.Entry.Id),
                card.Entry.Id == recommended,
                recommended == SetupPlanner.GpuModel,
                [.. profiles.Where(p => SamePath(paths.ResolveModel(p.Model), file))],
                [.. saved.Where(p => SamePath(paths.ResolveModel(p.Model), file))],
                profiles,
                _session.CanEdit,
                FolderChanging: _move is not null));
        }

        Tick(items);
        ShowFolder(items);
        HardwareText = _hardware is { } probed ? ModelText.Hardware(probed, _services.MemoryBytes) : Strings.SettingsModelsProbing;
    }

    /// <summary>"949 MB of 1.53 GB", with the rate and time left once the download has a second of progress.</summary>
    private string? ProgressFor(QueuedDownload? item, bool sample)
    {
        if (item is not { State: DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused })
        {
            return null;
        }

        var done = Units.Size(Math.Min(item.Bytes, item.Entry.Size));
        var total = Units.Size(item.Entry.Size);
        if (item.State == DownloadState.Downloading)
        {
            if (sample)
            {
                _rate.Add(item.Entry.Id, item.Bytes);
            }

            if (_rate.Id == item.Entry.Id && _rate.BytesPerSecond is { } rate && _rate.TimeLeft(item.Entry.Size) is { } left)
            {
                return UiText.Format(Strings.SettingsModelsProgressRate, done, total, Units.Rate(rate), Units.TimeLeft(left));
            }
        }

        return UiText.Format(Strings.SettingsModelsProgress, done, total);
    }

    /// <summary>
    /// A one-second tick while a file downloads and the page is shown: the queue reports nothing during a stall, so the
    /// tick adds a sample with the same bytes and the rate falls to nothing.
    /// </summary>
    private void Tick(IReadOnlyList<QueuedDownload> items)
    {
        var downloading = _listening && items.Any(i => i.State == DownloadState.Downloading);
        if (downloading && _tick is null)
        {
            _tick = _services.Timers.Every(DownloadTick, () => Refresh(sample: true));
        }
        else if (!downloading && _tick is not null)
        {
            _tick.Dispose();
            _tick = null;
        }
    }

    private void ShowFolder(IReadOnlyList<QueuedDownload> items)
    {
        long used = 0;
        try
        {
            var folder = new DirectoryInfo(_services.Paths.ModelsDirectory);
            if (folder.Exists)
            {
                used = folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The line is a hint; a folder that cannot be listed counts as empty.
        }

        var free = _services.FreeDiskBytes();
        var downloads = _services.Paths.DownloadsDirectory;
        FolderText = ModelText.Folder(downloads, used, free);
        DiskShare = free == long.MaxValue || used + free <= 0 ? 0 : 100.0 * used / (used + free);
        FolderMissingText = _services.Paths.IsDownloadsDirectoryMissing ? UiText.Format(Strings.SettingsModelsFolderMissing, downloads) : null;

        // A download in flight would finish into the old folder, or start over in the new one.
        var busy = QueueBusy(items);
        CanChangeFolder = !busy && _move is null && _session.CanEdit && !_session.HasErrors;
        ChangeFolderHint = busy ? Strings.SettingsModelsFolderBusy : Strings.SettingsModelsFolderChangeHint;
        FolderBusyText = busy ? Strings.SettingsModelsFolderBusy : null;
    }

    private static bool QueueBusy(IReadOnlyList<QueuedDownload> items) =>
        items.Any(i => i.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused);

    /// <summary>A download started while the page asked, e.g. from the wizard: the answer waits until it is done or cancelled.</summary>
    private bool RefusedWhileBusy()
    {
        if (!QueueBusy(_services.Downloads.Items))
        {
            return false;
        }

        MoveError = Strings.SettingsModelsFolderBusy;
        return true;
    }

    /// <summary>
    /// Switches to <paramref name="folder"/> and saves the config; true once the file names it. The location changes first,
    /// so the daemon's reload and the cards see the new folder together; a save that fails puts it back.
    /// </summary>
    private bool Apply(string folder)
    {
        var before = _services.Location?.Configured;
        _services.Location?.Use(folder);
        _session.Edit(c =>
        {
            c.General = c.General with { DownloadsDirectory = folder };
            return c;
        });
        _session.Flush();
        if (string.Equals(_session.OnDisk.General.DownloadsDirectory, folder, StringComparison.Ordinal))
        {
            return true;
        }

        _services.Location?.Use(before);
        return false;
    }

    private IReadOnlyDictionary<string, double> ReadDictations()
    {
        try
        {
            return SpeedEstimator.FromHistory(new HistoryStore(_services.Paths.HistoryFile, int.MaxValue).ReadLast(int.MaxValue));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Warn($"Could not read the history for speed estimates: {ex.Message}");
            return new Dictionary<string, double>();
        }
    }
}
