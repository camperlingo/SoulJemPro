using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Plugins;
using SoulJemApp.Services;
using SoulJemApp.Views;
using Xunit;

namespace SoulJem.Ytdlp.Tests;

public sealed class SelfHealingAndBinaryTests
{
    private static YtdlpPluginProxy CreateProxy(TempWorkspace ws, FakeGitHubHandler handler, Action<string>? faultHook = null, TimeSpan? cooldown = null)
    {
        var opts = new YtdlpBinaryManagerOptions
        {
            UserDataRoot = ws.UserDataRoot,
            AppBaseDirectory = ws.FakeFfmpegDir,
            CustomHttpHandler = handler,
            AllowSystemJsRuntimes = false,
            RecoveryCooldown = cooldown ?? TimeSpan.FromMinutes(5),
            LockTimeout = TimeSpan.FromSeconds(10),
            FaultInjectionHook = faultHook
        };
        return new YtdlpPluginProxy(ws.UserDataRoot, opts, writeToConsole: false);
    }

    [Fact]
    public async Task A01_BootOffline_MakesZeroGitHubRequests()
    {
        using var ws = new TempWorkspace();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13")) { FailAllRequests = true };
        await using var proxy = CreateProxy(ws, handler);

        await proxy.InitializeOfflineAsync();

        Assert.Equal(0, handler.TotalRequestCount);
    }

    [Fact]
    public async Task A02_FirstUseWithoutBinaries_InstallsAndSucceeds()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);

        var res = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=first01", "");

        Assert.True(res.Success, res.Error?.Message);
        Assert.True(File.Exists(res.Value));
        Assert.Equal(1, handler.YtdlpBinaryDownloadCount);
    }

    [Fact]
    public async Task A03_Http403_TriggersAutoUpdateAndSingleRetrySucceeds()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string v1Script = FakeGitHubHandler.BuildFakeYtdlpScript("2026.11.01", failWith403: true);
        string v2Script = FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", failWith403: false);

        var handler = new FakeGitHubHandler(v1Script) { YtdlpTag = "2026.11.01" };
        await using var proxy = CreateProxy(ws, handler);

        var init = await proxy.UpdateYtdlpAsync(force: true);
        Assert.True(init.Success);

        // Nuova release su GitHub che risolve il 403
        handler.YtdlpTag = "2026.12.13";
        handler.YtdlpBinaryBytes = TempWorkspace.BuildPaddedScriptBytes(v2Script);

        var stages = new List<YtdlpStage>();
        var progress = new Progress<YtdlpProgress>(p => { lock (stages) stages.Add(p.Stage); });

        var res = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=fix403", "", progress);

        Assert.True(res.Success, res.Error?.Message);
        Assert.True(File.Exists(res.Value));
        Assert.Contains("2026.12.13", File.ReadAllText(res.Value!));
        Assert.Equal(2, handler.YtdlpBinaryDownloadCount); // 1 init + 1 auto-recovery
    }

    [Fact]
    public async Task A04_RetryFailsAfterUpdate_ReturnsDefinitiveError()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string badScript = FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", failWith403: true);
        var handler = new FakeGitHubHandler(badScript);
        await using var proxy = CreateProxy(ws, handler);

        await proxy.UpdateYtdlpAsync(force: true);
        var res = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=still403", "");

        Assert.False(res.Success);
        Assert.Equal(YtdlpErrorCode.HttpForbidden, res.Error?.Code);
    }

    [Fact]
    public async Task A05_FiveSimultaneousErrors_TriggerOnlyOneUpdate()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string v1Script = FakeGitHubHandler.BuildFakeYtdlpScript("2026.11.01", failWith403: true);
        string v2Script = FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", failWith403: false);

        var handler = new FakeGitHubHandler(v1Script) { YtdlpTag = "2026.11.01" };
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        handler.YtdlpTag = "2026.12.13";
        handler.YtdlpBinaryBytes = TempWorkspace.BuildPaddedScriptBytes(v2Script);
        int before = handler.YtdlpBinaryDownloadCount;

        var tasks = Enumerable.Range(1, 5)
            .Select(i => proxy.DownloadOrSearchAsync($"https://www.youtube.com/watch?v=conc{i}", ""))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Success, r.Error?.Message));
        Assert.Equal(before + 1, handler.YtdlpBinaryDownloadCount);
    }

    [Fact]
    public async Task A06_GitHubUnreachable_CooldownPreventsUpdateStorm()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string badScript = FakeGitHubHandler.BuildFakeYtdlpScript("2026.11.01", failWith403: true);
        var handler = new FakeGitHubHandler(badScript);
        await using var proxy = CreateProxy(ws, handler);

        await proxy.UpdateYtdlpAsync(force: true);
        handler.FailAllRequests = true;
        int reqBefore = handler.TotalRequestCount;

        var r1 = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=storm1", "");
        int reqAfterFirst = handler.TotalRequestCount;
        var r2 = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=storm2", "");
        int reqAfterSecond = handler.TotalRequestCount;

        Assert.False(r1.Success);
        Assert.False(r2.Success);
        Assert.True(reqAfterFirst > reqBefore);
        Assert.Equal(reqAfterFirst, reqAfterSecond); // Zero nuove chiamate GitHub durante cooldown
    }

    [Fact]
    public async Task A07_CorruptBinaryOrCommitFault_RollsBackToPreviousWorkingBinary()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string v1Script = FakeGitHubHandler.BuildFakeYtdlpScript("2026.11.01");
        var handler = new FakeGitHubHandler(v1Script) { YtdlpTag = "2026.11.01" };

        bool injectFault = false;
        await using var proxy = CreateProxy(ws, handler, faultHook: phase =>
        {
            if (injectFault && phase == "AfterYtdlpMove")
                throw new IOException("Simulated crash mid-commit");
        });

        var init = await proxy.UpdateYtdlpAsync(force: true);
        Assert.True(init.Success);

        // 1) SHA-256 corrotto -> rifiutato prima del commit
        handler.YtdlpTag = "2026.12.13";
        handler.YtdlpBinaryBytes = TempWorkspace.BuildPaddedScriptBytes(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        handler.CorruptYtdlpChecksum = true;

        var badHashRes = await proxy.UpdateYtdlpAsync(force: true);
        Assert.False(badHashRes.Success);
        Assert.Equal("2026.11.01", badHashRes.YtdlpVersion);

        // 2) Fault durante commit -> rollback automatico a v1
        handler.CorruptYtdlpChecksum = false;
        injectFault = true;
        var faultRes = await proxy.UpdateYtdlpAsync(force: true);
        Assert.False(faultRes.Success);

        var dl = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=afterrollback", "");
        Assert.True(dl.Success, dl.Error?.Message);
        Assert.Contains("2026.11.01", File.ReadAllText(dl.Value!));
    }

    [Fact]
    public async Task A08_ManualUpdate_ReportsChangedThenUnchangedAccurately()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);

        var first = await proxy.UpdateYtdlpAsync(force: true);
        Assert.True(first.Success);
        Assert.True(first.Changed);
        Assert.Equal("2026.12.13", first.YtdlpVersion);
        Assert.Equal("deno", first.JsRuntimeName);

        var second = await proxy.UpdateYtdlpAsync(force: true);
        Assert.True(second.Success);
        Assert.False(second.Changed);
        Assert.Equal("2026.12.13", second.YtdlpVersion);
    }

    [Fact]
    public async Task A09_IncompatibleDenoReplacedAndExplicitNoJsRuntimesPassed()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string argsLog = Path.Combine(ws.Root, "ytdlp_args.log");
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", logArgsPath: argsLog), denoVersion: "2.9.9");
        await using var proxy = CreateProxy(ws, handler);

        // Installa un Deno locale vecchio (incompatibile < 2.3.0)
        TempWorkspace.WriteExecutable(proxy.BinaryManager.LocalDenoExecutablePath,
            "#!/usr/bin/env bash\necho 'deno 1.40.0'\nexit 0\n");

        var res = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=jschk", "");
        Assert.True(res.Success, res.Error?.Message);

        string[] logged = File.ReadAllLines(argsLog);
        Assert.Contains("--ignore-config", logged);
        Assert.Contains("--no-js-runtimes", logged);
        Assert.Contains("--js-runtimes", logged);
        Assert.Contains(logged, l => l.StartsWith("deno:", StringComparison.Ordinal) && l.EndsWith("deno", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A10_And_E01_CrossProcessSharedReaderLeaseBlocksUpdaterCommitUntilReleased()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);

        // Avvia un secondo processo OS reale (python3) che acquisisce flock LOCK_SH su .toolchain.lock
        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(
            "import fcntl, sys; " +
            "f = open(sys.argv[1], 'r+'); " +
            "fcntl.flock(f.fileno(), fcntl.LOCK_SH); " +
            "print('LOCKED', flush=True); " +
            "sys.stdin.readline(); " +
            "fcntl.flock(f.fileno(), fcntl.LOCK_UN); " +
            "f.close()");
        psi.ArgumentList.Add(proxy.BinaryManager.ToolchainLockPath);

        using var externalReader = Process.Start(psi)!;
        string? ready = await externalReader.StandardOutput.ReadLineAsync();
        Assert.Equal("LOCKED", ready);

        var updateTask = proxy.UpdateYtdlpAsync(force: true);

        // Finché il processo esterno detiene il lease lettore, il commit NON può completarsi
        await Task.Delay(400);
        Assert.False(updateTask.IsCompleted);

        // Rilascia il lease nel processo esterno -> l'update deve completarsi subito
        await externalReader.StandardInput.WriteLineAsync("RELEASE");
        await externalReader.StandardInput.FlushAsync();
        await externalReader.WaitForExitAsync();

        var updateResult = await updateTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(updateResult.Success, updateResult.Error?.Message);
    }

    [Fact]
    public async Task C01_ConcurrentDownloads_NeverSwapFiles()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var tA = proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=SONGAAA111", "");
        var tB = proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=SONGBBB222", "");

        var results = await Task.WhenAll(tA, tB);
        Assert.True(results[0].Success);
        Assert.True(results[1].Success);
        Assert.NotEqual(results[0].Value, results[1].Value);
        Assert.Contains("SONGAAA111", File.ReadAllText(results[0].Value!));
        Assert.Contains("SONGBBB222", File.ReadAllText(results[1].Value!));
    }

    [Fact]
    public async Task C02_FailedDownloadWithExistingCacheFile_NeverReturnsOldFile()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string failScript = FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", failWith403: true);
        var handler = new FakeGitHubHandler(failScript);
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        // Inserisce un vecchio mp4 nella cartella cache
        string staleMp4 = Path.Combine(proxy.DefaultDownloadFolder, "VecchioBrano.mp4");
        File.WriteAllText(staleMp4, "OLD_CONTENT");

        var res = await proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=fail999", "");

        Assert.False(res.Success);
        Assert.Null(res.Value);
    }

    [Fact]
    public async Task C06_And_E04_StudioDownloader_FormatsBitratesLosslessAndPercentEscape()
    {
        using var ws = new TempWorkspace();
        string ffLog = Path.Combine(ws.Root, "ff_args.log");
        string ytLog = Path.Combine(ws.Root, "yt_args.log");
        ws.InstallFakeFfmpegCli(probeSampleRate: "48000", argsLogFile: ffLog);

        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", logArgsPath: ytLog));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        string outDir = Path.Combine(ws.Root, "CustomAudio");

        // 1. MP3 CBR 320 -> deve passare 320K e gestire '%' letterale
        var mp3 = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=m1", outDir, "100% Live", "mp3", "320", "48000");
        Assert.True(mp3.Success, mp3.Error?.Message);
        Assert.Equal("100% Live.mp3", Path.GetFileName(mp3.Value));
        string ytText = File.ReadAllText(ytLog);
        Assert.Contains("320K", ytText);
        Assert.Contains("100%% Live.%(ext)s", ytText);

        // 2. FLAC lossless -> NON deve passare --audio-quality
        File.Delete(ytLog);
        var flac = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=m2", outDir, "BranoFlac", "flac", "320", "48000");
        Assert.True(flac.Success, flac.Error?.Message);
        Assert.DoesNotContain("--audio-quality", File.ReadAllText(ytLog));

        // 3. M4A VBR -> deve passare --audio-quality 0
        File.Delete(ytLog);
        var m4a = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=m3", outDir, "BranoM4a", "m4a", "VBR (Auto)", "48000");
        Assert.True(m4a.Success, m4a.Error?.Message);
        Assert.Contains("--audio-quality", File.ReadAllText(ytLog));

        // 4. WAV -> lossless, nessun --audio-quality
        File.Delete(ytLog);
        var wav = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=m4", outDir, "BranoWav", "wav", "256", "48000");
        Assert.True(wav.Success, wav.Error?.Message);
        Assert.DoesNotContain("--audio-quality", File.ReadAllText(ytLog));
    }

    [Fact]
    public async Task C07_ValidEmptySearch_ReturnsSuccessWithEmptyList()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", emptySearch: true));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var res = await proxy.SearchAsync("query_senza_risultati_xyz");

        Assert.True(res.Success);
        Assert.NotNull(res.Value);
        Assert.Empty(res.Value!);
    }

    [Fact]
    public async Task C08_ShutdownDuringActiveOperation_CancelsAndClosesWithinDeadline()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", sleepSeconds: 20));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var dlTask = proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=slowjob", "");
        await Task.Delay(300);

        var sw = Stopwatch.StartNew();
        await proxy.ShutdownAsync(TimeSpan.FromSeconds(3));
        sw.Stop();

        Assert.Equal(ProxyLifecycleState.Closed, proxy.LifecycleState);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dlTask);
    }

    [Fact]
    public async Task C11_And_E02_StudioDownloader_CollisionNeverOverwritesAndCrossVolumeUsesPart()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli(probeSampleRate: "48000");
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        // Cartella esterna rispetto a DefaultDownloadFolder (esercita path .part + FileMode.CreateNew + rename no-overwrite)
        string externalFolder = Path.Combine(ws.Root, "USB_Target");

        var first = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=col1", externalFolder, "MiaBase", "mp3", "320", "48000");
        Assert.True(first.Success, first.Error?.Message);
        string originalContent = File.ReadAllText(first.Value!);

        var second = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=col2", externalFolder, "MiaBase", "mp3", "320", "48000");
        Assert.False(second.Success);
        Assert.Equal(YtdlpErrorCode.OutputConflict, second.Error?.Code);
        Assert.Equal(originalContent, File.ReadAllText(first.Value!));
        Assert.Empty(Directory.GetFiles(externalFolder, "*.part"));
    }

    [Fact]
    public async Task D05_SpacesAndUnicodePaths_WorkEndToEnd()
    {
        using var ws = new TempWorkspace("sj_spazi_èàò_日本語_");
        ws.InstallFakeFfmpegCli(probeSampleRate: "48000");
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        string unicodeDir = Path.Combine(ws.Root, "Basi Karaoke Èèòàù 日本語");
        var res = await proxy.DownloadAudioCustomAsync("https://www.youtube.com/watch?v=uni1", unicodeDir, "Città d'Amore 🎵", "mp3", "320", "48000");

        Assert.True(res.Success, res.Error?.Message);
        Assert.True(File.Exists(res.Value));
    }

    [Fact]
    public void E03_AllWindowsInjectSharedProxy_NoPrivateYtdlpPluginFields()
    {
        var studioCtor = typeof(StudioDownloaderWindow).GetConstructor(new[] { typeof(IYtdlpPlugin) });
        var searchCtor = typeof(YouTubeSearchWindow).GetConstructor(new[] { typeof(string), typeof(string), typeof(IYtdlpPlugin), typeof(bool), typeof(Action<string>) });
        var addCtor = typeof(AddSingerWindow).GetConstructor(new[] { typeof(string), typeof(YtdlpPluginProxy), typeof(MainWindow), typeof(string) });
        var histCtor = typeof(HistoryWindow).GetConstructor(new[] { typeof(System.Collections.ObjectModel.ObservableCollection<HistoryItem>), typeof(MainWindow), typeof(YtdlpPluginProxy) });

        Assert.NotNull(studioCtor);
        Assert.NotNull(searchCtor);
        Assert.NotNull(addCtor);
        Assert.NotNull(histCtor);

        // Nessuna finestra deve avere un campo diretto di tipo SoulJemApp.Plugins.YtdlpPlugin
        foreach (var winType in new[] { typeof(MainWindow), typeof(StudioDownloaderWindow), typeof(YouTubeSearchWindow), typeof(AddSingerWindow), typeof(HistoryWindow) })
        {
            var directFields = winType.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(YtdlpPlugin))
                .ToArray();
            Assert.Empty(directFields);
        }
    }
}
