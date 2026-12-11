using System.Diagnostics;
using System.Text.Json.Nodes;
using Dictum.Core.Diagnostics;
using Dictum.Plugins;
using Dictum.Setup;
using Dictum.Testing;

namespace Dictum.Core.Tests.Plugins;

public sealed class PluginTrustStoreTests : IDisposable
{
    private const string NoNamedPipesInAFolder = "Windows keeps its named pipes out of the file system";

    /// <summary>Well past the time a file that may be a pipe has to open, so that only a real hang fails a test.</summary>
    private static readonly TimeSpan PipePatience = TimeSpan.FromSeconds(60);

    private readonly TempDirectory _temp = new();
    private readonly ListLog _log = new();
    private readonly FolderLinks _links = new();

    public void Dispose()
    {
        _links.Dispose();
        _temp.Dispose();
    }

    private string TrustFile => _temp.File("plugin-trust.json");

    private PluginTrustStore NewStore() => new(TrustFile, _log);

    /// <summary>A plugin folder with its program, <c>plugin.exe</c>, and a <c>plugin.json</c> that lists <paramref name="program"/>.</summary>
    private (string Folder, string Program) Plugin(string name, params string[] program)
    {
        var folder = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(folder);
        var executable = Path.Combine(folder, "plugin.exe");
        File.WriteAllText(executable, "program " + name);
        WriteManifest(folder, program);
        return (folder, executable);
    }

    private static void WriteManifest(string folder, string[] program, string name = "A")
    {
        var manifest = new JsonObject
        {
            ["protocol"] = PluginProtocol.Version,
            ["id"] = "a",
            ["name"] = name,
            ["version"] = "1.0.0",
            ["executable"] = new JsonObject { [PluginProtocol.CurrentRid] = "plugin.exe" },
            ["program"] = new JsonArray([.. program.Select(entry => JsonValue.Create(entry))]),
        };
        File.WriteAllText(Path.Combine(folder, PluginProtocol.ManifestFile), manifest.ToJsonString());
    }

    /// <summary>Writes <paramref name="text"/> to the file at <paramref name="relative"/> in the folder, making its folders.</summary>
    private static void Put(string folder, string relative, string text = "print()")
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static PluginTrustResult Changed(string file) => new(PluginTrust.Changed, file);

    /// <summary>Makes a named pipe with no writer, which a plain open would wait on for good.</summary>
    private static async Task MakeNamedPipeAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var mkfifo = Process.Start("mkfifo", [path]);
        await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, mkfifo.ExitCode);
    }

    /// <summary>Fails rather than hangs the run when <paramref name="read"/> waits on a named pipe.</summary>
    private static Task<T> PromptlyAsync<T>(Func<T> read)
    {
        var ct = TestContext.Current.CancellationToken;
        return Task.Run(read, ct).WaitAsync(PipePatience, ct);
    }

    [Fact]
    public void AnUnknownPluginIsNotConfirmed()
    {
        var (folder, program) = Plugin("a");

        Assert.Equal(PluginTrust.NotConfirmed, NewStore().Check("a", folder, program).Trust);
    }

    [Fact]
    public void AConfirmedPluginStaysConfirmedUntilItsProgramChanges()
    {
        var (folder, program) = Plugin("a");
        var store = NewStore();

        store.Confirm("a", folder, program);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder + Path.DirectorySeparatorChar, program).Trust);

        using (var stream = new FileStream(program, FileMode.Append))
        {
            stream.WriteByte(1);
        }

        Assert.Equal(Changed("plugin.exe"), store.Check("a", folder, program));
    }

    [Fact]
    public void AChangedListedFileIsChanged()
    {
        var (folder, program) = Plugin("a", "plugin.py", "lib");
        Put(folder, "plugin.py");
        Put(folder, "lib/util/text.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(folder, "lib/util/text.py", "print('changed')");
        Assert.Equal(Changed("lib/util/text.py"), store.Check("a", folder, program));

        // Both differ now; the first in ordinal order is named.
        Put(folder, "plugin.py", "print('changed')");
        Assert.Equal(Changed("lib/util/text.py"), store.Check("a", folder, program));
    }

    [Fact]
    public void AChangedUnlistedFileStaysConfirmed()
    {
        var (folder, program) = Plugin("a", "plugin.py");
        Put(folder, "plugin.py");
        Put(folder, "notes.txt", "before");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(folder, "notes.txt", "after");
        Put(folder, "new.txt");

        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);
    }

    [Fact]
    public void AFileAddedToAListedFolderIsChanged()
    {
        var (folder, program) = Plugin("a", "lib");
        Put(folder, "lib/a.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(folder, "lib/sub/b.py");

        Assert.Equal(Changed("lib/sub/b.py"), store.Check("a", folder, program));
    }

    [Fact]
    public void ARemovedListedFileIsChanged()
    {
        var (folder, program) = Plugin("a", "plugin.py", "lib");
        Put(folder, "plugin.py");
        Put(folder, "lib/a.py");
        Put(folder, "lib/b.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        File.Delete(Path.Combine(folder, "lib", "b.py"));
        Assert.Equal(Changed("lib/b.py"), store.Check("a", folder, program));

        Put(folder, "lib/b.py");
        File.Delete(Path.Combine(folder, "plugin.py"));
        Assert.Equal(Changed("plugin.py"), store.Check("a", folder, program));
    }

    /// <summary>Ledger line 49: the program itself, gone, is a change.</summary>
    [Fact]
    public void ADeletedProgramIsChanged()
    {
        var (folder, program) = Plugin("a");
        var store = NewStore();
        store.Confirm("a", folder, program);

        File.Delete(program);

        Assert.Equal(Changed("plugin.exe"), store.Check("a", folder, program));
    }

    /// <summary>Python writes its caches next to the modules it imports, so they change without anyone changing the plugin.</summary>
    [Fact]
    public void APycacheFolderInAListedFolderIsIgnored()
    {
        var (folder, program) = Plugin("a", "lib");
        Put(folder, "lib/a.py");
        Put(folder, "lib/__pycache__/a.cpython-312.pyc", "cache");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(folder, "lib/__pycache__/a.cpython-312.pyc", "another cache");
        Put(folder, "lib/deep/__pycache__/b.cpython-312.pyc", "cache");

        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);
        Assert.DoesNotContain("__pycache__", File.ReadAllText(TrustFile), StringComparison.Ordinal);
    }

    [Fact]
    public void AChangedManifestIsChanged()
    {
        var (folder, program) = Plugin("a");
        var store = NewStore();
        store.Confirm("a", folder, program);

        WriteManifest(folder, [], name: "Another name");

        Assert.Equal(Changed("plugin.json"), store.Check("a", folder, program));
    }

    /// <summary>The record names each file by its path in the folder, with <c>/</c> on every system, and its SHA-256.</summary>
    [Fact]
    public void TheRecordHoldsEveryProgramFileByItsRelativePath()
    {
        var (folder, program) = Plugin("a", "plugin.py", "lib");
        Put(folder, "plugin.py", "abc");
        Put(folder, "lib/sub/x.py");

        NewStore().Confirm("a", folder, program);

        var record = JsonNode.Parse(File.ReadAllText(TrustFile))!["custom"]!["a"]!;
        var files = record["files"]!.AsObject();
        Assert.Equal(["lib/sub/x.py", "plugin.exe", "plugin.json", "plugin.py"], files.Select(f => f.Key).Order(StringComparer.Ordinal));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", (string?)files["plugin.py"]);
        Assert.Equal(Path.GetFullPath(folder), (string?)record["folder"]);
        Assert.Equal(Path.GetFullPath(program), (string?)record["executable"]);
    }

    /// <summary>The only shape before program files were recorded, which development builds wrote.</summary>
    [Fact]
    public void ARecordWithoutFilesIsNotConfirmed()
    {
        var (folder, program) = Plugin("a");
        var record = new JsonObject
        {
            ["folder"] = folder,
            ["executable"] = program,
            ["sha256"] = PluginTrustStore.HashFile(program),
        };
        File.WriteAllText(TrustFile, new JsonObject { ["version"] = 1, ["custom"] = new JsonObject { ["a"] = record } }.ToJsonString());
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("unusable records (a)", StringComparison.Ordinal));

        store.Confirm("a", folder, program);

        Assert.Equal(PluginTrust.Confirmed, NewStore().Check("a", folder, program).Trust);
    }

    /// <summary>Ledger line 48: a later Dictum may record more than this one checks, so its file is neither trusted nor replaced.</summary>
    [Fact]
    public void ANewerTrustFileConfirmsNothingAndIsNotOverwritten()
    {
        var (folder, program) = Plugin("a");
        var (otherFolder, otherProgram) = Plugin("b");
        NewStore().Confirm("a", folder, program);
        var newer = JsonNode.Parse(File.ReadAllText(TrustFile))!;
        newer["version"] = 3;
        File.WriteAllText(TrustFile, newer.ToJsonString());
        var before = File.ReadAllBytes(TrustFile);
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("newer Dictum", StringComparison.Ordinal));

        var error = Assert.Throws<PluginTrustException>(() => store.Confirm("b", otherFolder, otherProgram));
        Assert.Contains("was written by a newer Dictum", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Hint);
        store.Forget("a");

        Assert.Equal(before, File.ReadAllBytes(TrustFile));
    }

    /// <summary>
    /// <c>plugins add</c> takes the hashes before the plugin first runs and records them after: what is recorded is
    /// what the user was shown, not what the program left behind.
    /// </summary>
    [Fact]
    public void AConfirmationRecordsTheFilesAsTheyWereWhenItWasPrepared()
    {
        var (folder, program) = Plugin("a", "plugin.py");
        Put(folder, "plugin.py", "before");
        var store = NewStore();

        var confirmation = store.Prepare("a", folder, program);
        Put(folder, "plugin.py", "after");
        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        store.Confirm(confirmation);

        Assert.Equal(Changed("plugin.py"), store.Check("a", folder, program));
    }

    [Fact]
    public void ANewerTrustFileRefusesAConfirmationBeforeItIsPrepared()
    {
        var (folder, program) = Plugin("a");
        File.WriteAllText(TrustFile, """{"version":3,"custom":{}}""");

        var error = Assert.Throws<PluginTrustException>(() => NewStore().Prepare("a", folder, program));

        Assert.Contains("was written by a newer Dictum", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A version bump is when the shape is likely to change: a file this Dictum cannot read as its own is still a newer
    /// one, not a damaged one, and is neither trusted nor replaced.
    /// </summary>
    [Fact]
    public void ANewerTrustFileOfAnotherShapeIsNotOverwritten()
    {
        var (folder, program) = Plugin("a");
        var newer = new JsonObject
        {
            ["version"] = 3,
            ["custom"] = new JsonObject
            {
                ["a"] = new JsonObject
                {
                    ["folder"] = folder,
                    ["executable"] = program,
                    ["files"] = new JsonObject { ["plugin.exe"] = new JsonObject { ["sha256"] = PluginTrustStore.HashFile(program), ["size"] = 9 } },
                },
            },
        };
        File.WriteAllText(TrustFile, newer.ToJsonString());
        var before = File.ReadAllBytes(TrustFile);
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        var warning = Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains("was written by a newer Dictum (file version 3; this one reads 2)", warning.Message, StringComparison.Ordinal);

        Assert.Throws<PluginTrustException>(() => store.Confirm("a", folder, program));
        store.Forget("a");

        Assert.Equal(before, File.ReadAllBytes(TrustFile));
    }

    /// <summary>
    /// This Dictum never wrote such a version, so a later one did, or someone edited the file. Either way what it holds
    /// is not this Dictum's to replace; it is not damaged, as text that is no JSON is.
    /// </summary>
    [Theory]
    [InlineData("\"2\"")]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    [InlineData("true")]
    [InlineData("{\"major\":2}")]
    [InlineData("null")]
    public void ATrustFileWhoseVersionIsNoWholeNumberIsNotOverwritten(string version)
    {
        var (folder, program) = Plugin("a");
        File.WriteAllText(TrustFile, $$$"""{"version":{{{version}}},"custom":{}}""");
        var before = File.ReadAllBytes(TrustFile);
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        var error = Assert.Throws<PluginTrustException>(() => store.Confirm("a", folder, program));
        store.Forget("a");

        Assert.Contains($"(file version {version}; this one reads 2)", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(TrustFile));
    }

    /// <summary>
    /// Opening a named pipe waits for a writer, which may never come, so the check gives up after a while. A pipe has no
    /// size, as an empty file has none, and whatever writes to it later feeds the program, so it is no match for one.
    /// </summary>
    [Fact]
    public async Task AnEmptyFileReplacedByANamedPipeIsChanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoNamedPipesInAFolder);
        var (folder, program) = Plugin("a", "env.sh");
        Put(folder, "env.sh", "");
        var store = NewStore();
        store.Confirm("a", folder, program);

        File.Delete(Path.Combine(folder, "env.sh"));
        await MakeNamedPipeAsync(Path.Combine(folder, "env.sh"));

        Assert.Equal(Changed("env.sh"), await PromptlyAsync(() => store.Check("a", folder, program)));
    }

    /// <summary>With a writer the pipe opens at once, and it is still no file: what it says is never hashed.</summary>
    [Fact]
    public async Task AnEmptyFileReplacedByANamedPipeWithAWriterIsChanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoNamedPipesInAFolder);
        var (folder, program) = Plugin("a", "env.sh");
        var pipe = Path.Combine(folder, "env.sh");
        Put(folder, "env.sh", "");
        var store = NewStore();
        store.Confirm("a", folder, program);

        File.Delete(pipe);
        await MakeNamedPipeAsync(pipe);
        var writer = new Thread(() =>
        {
            try
            {
                using var stream = new FileStream(pipe, FileMode.Open, FileAccess.Write);
                stream.WriteByte((byte)'x');
                stream.Flush();
            }
            catch (IOException)
            {
                // The reader went away first, which is what it should do.
            }
        })
        { IsBackground = true };
        writer.Start();

        Assert.Equal(Changed("env.sh"), await PromptlyAsync(() => store.Check("a", folder, program)));
    }

    [Fact]
    public async Task ALinkToANamedPipeInAListedFolderCannotBeConfirmed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoNamedPipesInAFolder);
        var (folder, program) = Plugin("a", "lib");
        var pipe = Path.Combine(folder, "lib", "pipe");
        await MakeNamedPipeAsync(pipe);
        File.CreateSymbolicLink(Path.Combine(folder, "lib", "link"), pipe);
        var store = NewStore();

        var error = await PromptlyAsync(() => Assert.Throws<IOException>(() => store.Confirm("a", folder, program)));

        Assert.Contains("link", error.Message, StringComparison.Ordinal);
    }

    /// <summary>These report no size and yet have bytes, some without end, so they are not read to any end.</summary>
    [Theory]
    [InlineData("/dev/zero")]
    [InlineData("/proc/self/status")]
    public async Task ALinkToAFileThatHidesItsSizeCannotBeConfirmed(string target)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such files");
        var (folder, program) = Plugin("a", "lib");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.CreateSymbolicLink(Path.Combine(folder, "lib", "link"), target);
        var store = NewStore();

        await PromptlyAsync(() => Assert.Throws<IOException>(() => store.Confirm("a", folder, program)));
    }

    /// <summary>
    /// The plugin's folder may be a link, so a relative link inside it leads where the system says, up through the real
    /// folder; a path worked out on paper leads somewhere else.
    /// </summary>
    [Fact]
    public void ARelativeLinkInALinkedPluginFolderIsHashedByItsTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows works out a relative link by its own rules");
        Plugin("mono/hello", "lib");
        var real = Path.Combine(_temp.Path, "mono", "hello");
        Put(Path.Combine(_temp.Path, "mono"), "shared/common.py", "before");
        Directory.CreateDirectory(Path.Combine(real, "lib"));
        File.CreateSymbolicLink(Path.Combine(real, "lib", "common.py"), "../../shared/common.py");
        Directory.CreateDirectory(Path.Combine(_temp.Path, "plugins"));
        var folder = Path.Combine(_temp.Path, "plugins", "hello");
        _links.Add(folder, real);
        var program = Path.Combine(folder, "plugin.exe");
        var store = NewStore();

        store.Confirm("a", folder, program);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);

        File.WriteAllText(Path.Combine(_temp.Path, "mono", "shared", "common.py"), "after");

        Assert.Equal(Changed("lib/common.py"), store.Check("a", folder, program));
    }

    /// <summary>The executable counts as its target, which may rightly be a link; listing it in program says it may not be one.</summary>
    [Fact]
    public void AnExecutableListedInProgramThatBecomesALinkIsChanged()
    {
        var (folder, program) = Plugin("a", "plugin.exe");
        var store = NewStore();
        store.Confirm("a", folder, program);

        var copy = Path.Combine(_temp.Path, "copy.exe");
        File.Copy(program, copy);
        File.Delete(program);
        try
        {
            File.CreateSymbolicLink(program, copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This account cannot make symbolic links: {ex.Message}");
        }

        Assert.Equal(Changed("plugin.exe"), store.Check("a", folder, program));
    }

    [Fact]
    public async Task APluginJsonReplacedByANamedPipeIsChangedAndCannotLoad()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoNamedPipesInAFolder);
        var (folder, program) = Plugin("a");
        var store = NewStore();
        store.Confirm("a", folder, program);

        var manifest = Path.Combine(folder, PluginProtocol.ManifestFile);
        File.Delete(manifest);
        await MakeNamedPipeAsync(manifest);

        Assert.Equal(Changed(PluginProtocol.ManifestFile), await PromptlyAsync(() => store.Check("a", folder, program)));
        var error = await PromptlyAsync(() => Assert.Throws<PluginManifestException>(() => PluginManifest.Load(folder)));
        Assert.Contains("cannot be read", error.Message, StringComparison.Ordinal);
    }

    /// <summary>An empty file is opened another way than a file with a size, and must hash as any empty file always has.</summary>
    [Fact]
    public void AnEmptyFileHashesAsNoBytes()
    {
        var path = _temp.File("empty");
        File.WriteAllBytes(path, []);

        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", PluginTrustStore.HashFile(path));
    }

    /// <summary>
    /// A restart checks the files without loading the manifest again, and the copy behind the link is the same, so only
    /// the link itself shows it. Whatever replaces the copy later would run unchecked.
    /// </summary>
    [Fact]
    public void AFolderOnTheWayToAnEntryThatBecomesALinkIsChanged()
    {
        var (folder, program) = Plugin("a", "lib/file.py");
        Put(folder, "lib/file.py", "same");
        var store = NewStore();
        store.Confirm("a", folder, program);

        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Put(elsewhere, "file.py", "same");
        Directory.Delete(Path.Combine(folder, "lib"), recursive: true);
        _links.Add(Path.Combine(folder, "lib"), elsewhere);

        Assert.Equal(Changed("lib/file.py"), store.Check("a", folder, program));
    }

    [Fact]
    public void AnEntryThatBecomesAFileLinkIsChanged()
    {
        var (folder, program) = Plugin("a", "file.py");
        Put(folder, "file.py", "same");
        var store = NewStore();
        store.Confirm("a", folder, program);

        var target = Path.Combine(_temp.Path, "elsewhere", "file.py");
        Put(Path.GetDirectoryName(target)!, "file.py", "same");
        File.Delete(Path.Combine(folder, "file.py"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, "file.py"), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This account cannot make symbolic links: {ex.Message}");
        }

        Assert.Equal(Changed("file.py"), store.Check("a", folder, program));
    }

    /// <summary>Ledger line 49: Windows' file system ignores case, so a folder spelt in other letters is the same plugin.</summary>
    [Fact]
    public void APathThatDiffersOnlyInCaseIsTheSamePluginOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows ignores case in paths here");
        var (folder, program) = Plugin("a", "lib");
        Put(folder, "lib/x.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder.ToUpperInvariant(), program.ToUpperInvariant()).Trust);
    }

    [Fact]
    public void AListedFileThatCannotBeReadIsChanged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to open a file that another handle holds without sharing");
        var (folder, program) = Plugin("a", "plugin.py");
        Put(folder, "plugin.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        using var held = new FileStream(Path.Combine(folder, "plugin.py"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal(Changed("plugin.py"), store.Check("a", folder, program));
    }

    /// <summary>A linked folder may lead anywhere, even back up the tree, so it is not entered, nor a listed one.</summary>
    [Fact]
    public void ALinkedFolderIsNotEntered()
    {
        var (folder, program) = Plugin("a", "lib", "linked");
        Put(folder, "lib/a.py");
        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Put(elsewhere, "inside.py");
        _links.Add(Path.Combine(folder, "lib", "up"), folder);
        _links.Add(Path.Combine(folder, "lib", "elsewhere"), elsewhere);
        _links.Add(Path.Combine(folder, "linked"), elsewhere);
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(elsewhere, "inside.py", "changed");
        Put(elsewhere, "new.py");

        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);

        // The real folder beside the links is still covered.
        Put(folder, "lib/b.py");
        Assert.Equal(Changed("lib/b.py"), store.Check("a", folder, program));
    }

    /// <summary>
    /// <c>.</c> lists the whole folder: a file planted anywhere in it, such as a <c>json.py</c> that Python would import
    /// in place of its own, or a <c>python.cmd</c> that cmd.exe would run, is a change. Python's caches still are not.
    /// </summary>
    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    public void TheWholeFolderCoversAFilePlantedAnywhereInIt(string entry)
    {
        var (folder, program) = Plugin("a", entry);
        Put(folder, "plugin.py");
        Put(folder, "lib/util.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Put(folder, "__pycache__/plugin.cpython-312.pyc", "cache");
        Put(folder, "lib/__pycache__/util.cpython-312.pyc", "cache");
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);

        Put(folder, "lib/deep/json.py");
        Assert.Equal(Changed("lib/deep/json.py"), store.Check("a", folder, program));

        File.Delete(Path.Combine(folder, "lib", "deep", "json.py"));
        Put(folder, "python.cmd", "@echo planted");
        Assert.Equal(Changed("python.cmd"), store.Check("a", folder, program));
    }

    [Fact]
    public void AFolderEntryWithATrailingSlashCoversTheFolder()
    {
        var (folder, program) = Plugin("a", "lib/");
        Put(folder, "lib/a.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Assert.Contains("lib/a.py", JsonNode.Parse(File.ReadAllText(TrustFile))!["custom"]!["a"]!["files"]!.AsObject().Select(f => f.Key));

        Put(folder, "lib/b.py");
        Assert.Equal(Changed("lib/b.py"), store.Check("a", folder, program));
    }

    /// <summary>
    /// A linked folder is not entered, but it is a program file of its own, by where it points: one added to a listed
    /// folder can shadow a module there, as a package <c>lib/foo</c> shadows <c>lib/foo.py</c> in Python.
    /// </summary>
    [Fact]
    public void AnAddedFolderLinkIsChanged()
    {
        var (folder, program) = Plugin("a", "lib");
        Put(folder, "lib/foo.py");
        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        Put(elsewhere, "__init__.py");
        var store = NewStore();
        store.Confirm("a", folder, program);

        _links.Add(Path.Combine(folder, "lib", "foo"), elsewhere);

        Assert.Equal(Changed("lib/foo"), store.Check("a", folder, program));
    }

    [Fact]
    public void ARetargetedFolderLinkIsChanged()
    {
        var (folder, program) = Plugin("a", "lib");
        Put(folder, "lib/a.py");
        var (first, second) = (Path.Combine(_temp.Path, "first"), Path.Combine(_temp.Path, "second"));
        Put(first, "x.py");
        Put(second, "x.py");
        var link = Path.Combine(folder, "lib", "linked");
        _links.Add(link, first);
        var store = NewStore();
        store.Confirm("a", folder, program);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);

        _links.Remove(link);
        _links.Add(link, second);
        Assert.Equal(Changed("lib/linked"), store.Check("a", folder, program));

        _links.Remove(link);
        Assert.Equal(Changed("lib/linked"), store.Check("a", folder, program));
    }

    [Fact]
    public void ALinkedFileIsHashedByItsTarget()
    {
        var (folder, program) = Plugin("a", "lib");
        var target = Path.Combine(_temp.Path, "elsewhere", "target.py");
        Put(Path.GetDirectoryName(target)!, "target.py", "before");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, "lib", "file.py"), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This account cannot make symbolic links: {ex.Message}");
        }

        var store = NewStore();
        store.Confirm("a", folder, program);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);

        File.WriteAllText(target, "after");

        Assert.Equal(Changed("lib/file.py"), store.Check("a", folder, program));
    }

    [Fact]
    public void TheSamePluginFromAnotherFolderIsNotConfirmed()
    {
        var (folder, program) = Plugin("a");
        var (otherFolder, otherProgram) = Plugin("b");
        var store = NewStore();
        store.Confirm("a", folder, program);

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", otherFolder, otherProgram).Trust);
    }

    [Fact]
    public void ForgetRemovesTheRecord()
    {
        var (folder, program) = Plugin("a");
        var store = NewStore();
        store.Confirm("a", folder, program);

        store.Forget("a");

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
    }

    [Fact]
    public void ADamagedFileTrustsNothingAndIsReplacedOnConfirm()
    {
        var (folder, program) = Plugin("a");
        File.WriteAllText(TrustFile, "}{ garbage");
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning);

        store.Confirm("a", folder, program);

        Assert.Equal(PluginTrust.Confirmed, NewStore().Check("a", folder, program).Trust);
    }

    [Theory]
    [InlineData("""{"version":1,"custom":{"a":null}}""")]
    [InlineData("""{"version":1,"custom":{"a":{}}}""")]
    [InlineData("""{"version":1,"custom":{"a":{"folder":"bad\u0000path","executable":"x","files":{}}}}""")]
    [InlineData("""{"version":1,"custom":{"a":{"folder":"x","executable":"x","files":{"plugin.exe":null}}}}""")]
    public void ARecordOfTheWrongShapeIsNotConfirmedAndIsReplacedOnConfirm(string json)
    {
        var (folder, program) = Plugin("a");
        File.WriteAllText(TrustFile, json);
        var store = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, store.Check("a", folder, program).Trust);
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning);

        store.Confirm("a", folder, program);

        Assert.Equal(PluginTrust.Confirmed, NewStore().Check("a", folder, program).Trust);
    }

    [Fact]
    public void RecordsSurviveANewStore()
    {
        var (folderA, programA) = Plugin("a");
        var (folderB, programB) = Plugin("b");
        var store = NewStore();
        store.Confirm("a", folderA, programA);
        store.Confirm("b", folderB, programB);
        store.Forget("a");

        var fresh = NewStore();

        Assert.Equal(PluginTrust.NotConfirmed, fresh.Check("a", folderA, programA).Trust);
        Assert.Equal(PluginTrust.Confirmed, fresh.Check("b", folderB, programB).Trust);
    }

    [Fact]
    public void TheHashIsLowercaseSha256Hex()
    {
        var file = _temp.File("x.bin");
        File.WriteAllText(file, "abc");

        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", PluginTrustStore.HashFile(file));
    }

    // Official plugins: every file under the version folder, the marker aside, keyed by id and version, not by folder.
    private string Official(string name = "official")
    {
        var folder = Path.Combine(_temp.Path, name, "1.0.0");
        Put(folder, "plugin.json", "{}");
        Put(folder, "plugin.exe", "program");
        Put(folder, Path.Combine("lib", "model.dll"), "library");
        Put(folder, PluginFiles.MarkerFile, "");
        return folder;
    }

    [Fact]
    public void AnOfficialRecordConfirmsTheSameFiles()
    {
        var folder = Official();
        NewStore().RecordOfficial("test", "1.0.0", folder);

        Assert.Equal(new PluginTrustResult(PluginTrust.Confirmed), NewStore().CheckOfficial("test", "1.0.0", folder));
    }

    [Fact]
    public void AnOfficialRecordSeesAChangedAddedOrRemovedFile()
    {
        var changed = Official("changed");
        var added = Official("added");
        var removed = Official("removed");
        var store = NewStore();
        store.RecordOfficial("changed", "1.0.0", changed);
        store.RecordOfficial("added", "1.0.0", added);
        store.RecordOfficial("removed", "1.0.0", removed);

        Put(changed, Path.Combine("lib", "model.dll"), "other");
        Put(added, "extra.txt", "new");
        File.Delete(Path.Combine(removed, "plugin.exe"));

        Assert.Equal(Changed("lib/model.dll"), store.CheckOfficial("changed", "1.0.0", changed));
        Assert.Equal(Changed("extra.txt"), store.CheckOfficial("added", "1.0.0", added));
        Assert.Equal(Changed("plugin.exe"), store.CheckOfficial("removed", "1.0.0", removed));
    }

    [Fact]
    public void TheMarkerIsNotPartOfTheRecord()
    {
        var folder = Official();
        NewStore().RecordOfficial("test", "1.0.0", folder);

        File.WriteAllText(Path.Combine(folder, PluginFiles.MarkerFile), "written again");

        Assert.Equal(PluginTrust.Confirmed, NewStore().CheckOfficial("test", "1.0.0", folder).Trust);
        Assert.DoesNotContain(PluginFiles.MarkerFile, File.ReadAllText(TrustFile), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOfficialRecordDoesNotDependOnTheFolder()
    {
        var folder = Official();
        NewStore().RecordOfficial("test", "1.0.0", folder);
        var copy = Path.Combine(_temp.Path, "moved", "1.0.0");
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            Put(copy, Path.GetRelativePath(folder, file), File.ReadAllText(file));
        }

        Assert.Equal(PluginTrust.Confirmed, NewStore().CheckOfficial("test", "1.0.0", copy).Trust);
    }

    [Fact]
    public void ARecordForAnotherVersionIsNotConfirmed()
    {
        var folder = Official();
        NewStore().RecordOfficial("test", "1.0.0", folder);

        Assert.Equal(PluginTrust.NotConfirmed, NewStore().CheckOfficial("test", "1.1.0", folder).Trust);
        Assert.Equal(PluginTrust.NotConfirmed, NewStore().CheckOfficial("other", "1.0.0", folder).Trust);
    }

    [Fact]
    public void AVersion1FileStillConfirmsItsCustomPlugins()
    {
        var (folder, program) = Plugin("a");
        NewStore().Confirm("a", folder, program);
        var v2 = JsonNode.Parse(File.ReadAllText(TrustFile))!.AsObject();
        var v1 = new JsonObject { ["version"] = 1, ["custom"] = v2["custom"]!.DeepClone() };
        File.WriteAllText(TrustFile, v1.ToJsonString());

        Assert.Equal(PluginTrust.Confirmed, NewStore().Check("a", folder, program).Trust);

        var (other, otherProgram) = Plugin("b");
        NewStore().Confirm("b", other, otherProgram);
        var written = JsonNode.Parse(File.ReadAllText(TrustFile))!;
        Assert.Equal(2, (int)written["version"]!);
        Assert.Equal(PluginTrust.Confirmed, NewStore().Check("a", folder, program).Trust);
    }

    [Fact]
    public void ForgetOfficialLeavesCustomRecords()
    {
        var (folder, program) = Plugin("a");
        var official = Official();
        var store = NewStore();
        store.Confirm("a", folder, program);
        store.RecordOfficial("test", "1.0.0", official);

        store.ForgetOfficial("test");

        Assert.Equal(PluginTrust.NotConfirmed, store.CheckOfficial("test", "1.0.0", official).Trust);
        Assert.Equal(PluginTrust.Confirmed, store.Check("a", folder, program).Trust);
    }
}
