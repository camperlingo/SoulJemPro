using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Plugins;
using SoulJemApp.Services;
using Xunit;

namespace SoulJem.Ytdlp.Tests;

public sealed class SearchFix01Tests
{
    private static YtdlpPluginProxy CreateProxy(TempWorkspace ws, FakeGitHubHandler handler)
    {
        var opts = new YtdlpBinaryManagerOptions
        {
            UserDataRoot = ws.UserDataRoot,
            CustomHttpHandler = handler,
            AllowSystemJsRuntimes = false
        };
        return new YtdlpPluginProxy(ws.UserDataRoot, binaryOptions: opts, writeToConsole: false);
    }

    private sealed class FaultingTextReader : TextReader
    {
        public override Task<int> ReadAsync(char[] buffer, int index, int count)
            => Task.FromException<int>(new IOException("Simulated stdout read failure"));
    }

    [Fact]
    public async Task S03_BootBarrier_ImmediateSearchLoadsPersistedExternalPlugin()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));

        // Installa binari e Micro-DLL esterna v5.6.1 su disco
        await using (var setup = CreateProxy(ws, handler))
        {
            await setup.UpdateYtdlpAsync(force: true);
            await using var fs = File.OpenRead(TempWorkspace.LocateBuiltExternalPluginDll());
            var imp = await setup.ImportPluginAsync(fs);
            Assert.True(imp.Success);
        }

        // Nuovo avvio: ricerca immediata SENZA attendere prima InitializeOfflineAsync()
        await using var cold = CreateProxy(ws, handler);
        var res = await cold.SearchAsync("vasco rossi karaoke", 5);

        Assert.True(res.Success);
        Assert.Equal("5.6.1-ext", cold.PluginVersion);
        Assert.Single(res.Value!);
    }

    [Fact]
    public async Task S04_S05_S06_ProtocolValidation_EmptyStdoutAndMalformedJsonFail()
    {
        // S04: ExitCode 0 con stdout vuoto -> OutputMissing (nessun falso successo)
        using (var ws = new TempWorkspace())
        {
            ws.InstallFakeFfmpegCli();
            var h = new FakeGitHubHandler("#!/usr/bin/env bash\nif [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\nexit 0\n");
            await using var proxy = CreateProxy(ws, h);
            await proxy.UpdateYtdlpAsync(force: true);
            int dlBefore = h.YtdlpBinaryDownloadCount;

            var res = await proxy.SearchAsync("query");
            Assert.False(res.Success);
            Assert.Equal(YtdlpErrorCode.OutputMissing, res.Error!.Code);
            Assert.Equal(dlBefore, h.YtdlpBinaryDownloadCount); // no update storm
        }

        // S06: JSON malformato -> OutputMissing
        using (var ws = new TempWorkspace())
        {
            ws.InstallFakeFfmpegCli();
            var h = new FakeGitHubHandler("#!/usr/bin/env bash\nif [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\necho '{\"_type\":\"playlist\",\"entries\":[{\"title\":\"Cut'\nexit 0\n");
            await using var proxy = CreateProxy(ws, h);
            await proxy.UpdateYtdlpAsync(force: true);

            var res = await proxy.SearchAsync("query");
            Assert.False(res.Success);
            Assert.Equal(YtdlpErrorCode.OutputMissing, res.Error!.Code);
        }

        // S06b: JSON senza array entries -> OutputMissing
        using (var ws = new TempWorkspace())
        {
            ws.InstallFakeFfmpegCli();
            var h = new FakeGitHubHandler("#!/usr/bin/env bash\nif [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\necho '{\"_type\":\"playlist\",\"entries\":123}'\nexit 0\n");
            await using var proxy = CreateProxy(ws, h);
            await proxy.UpdateYtdlpAsync(force: true);

            var res = await proxy.SearchAsync("query");
            Assert.False(res.Success);
            Assert.Equal(YtdlpErrorCode.OutputMissing, res.Error!.Code);
        }
    }

    [Fact]
    public async Task S07_ValidJsonOver16KiB_ParsesIntactWithoutTruncation()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string bigTitle = "Karaoke_" + new string('A', 22000);
        string payloadFile = Path.Combine(ws.Root, "big_search.json");
        await File.WriteAllTextAsync(payloadFile,
            $"{{\"_type\":\"playlist\",\"entries\":[{{\"id\":\"dQw4w9WgXcQ\",\"title\":\"{bigTitle}\",\"duration\":210,\"thumbnail\":\"https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg\"}}]}}\n");

        var h = new FakeGitHubHandler(
            $"#!/usr/bin/env bash\nif [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\ncat \"{payloadFile}\"\nexit 0\n");
        await using var proxy = CreateProxy(ws, h);
        await proxy.UpdateYtdlpAsync(force: true);

        var res = await proxy.SearchAsync("big payload", 5);
        Assert.True(res.Success);
        Assert.Single(res.Value!);
        Assert.Equal(bigTitle.Length, res.Value![0].Title.Length);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", res.Value![0].Url);
    }

    [Fact]
    public async Task S08_S09_OverflowAndStreamIoError_FailExplicitlyWithoutPluginRetirement()
    {
        // S08: superamento limite JSON -> YtdlpProcessStreamException
        using (var ws = new TempWorkspace())
        {
            var logger = new YtdlpLogger(ws.UserDataRoot, writeToConsole: false);
            var runner = new YtdlpProcessRunner(logger, maxJsonLineChars: 256);
            string over = "{\"_type\":\"playlist\",\"entries\":[],\"pad\":\"" + new string('x', 500) + "\"}";
            runner.TestStdOutInterceptor = _ => new StringReader(over);

            var exe = Path.Combine(ws.Root, "fake_yt.sh");
            TempWorkspace.WriteExecutable(exe, "#!/usr/bin/env bash\nexit 0\n");
            var req = new YtdlpProcessRequest(exe, new[] { "--dump-single-json", "ytsearch1:x" }, Timeout: TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<YtdlpProcessStreamException>(() =>
                runner.RunForPluginAsync(req, new[] { exe }));
        }

        // S09: errore lettura stdout -> OutputMissing via proxy, plugin esterno preservato
        using (var ws = new TempWorkspace())
        {
            ws.InstallFakeFfmpegCli();
            var h = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
            await using var proxy = CreateProxy(ws, h);
            await proxy.UpdateYtdlpAsync(force: true);
            await using (var fs = File.OpenRead(TempWorkspace.LocateBuiltExternalPluginDll()))
                Assert.True((await proxy.ImportPluginAsync(fs)).Success);

            proxy.ProcessRunner.TestStdOutInterceptor = _ => new FaultingTextReader();
            var res = await proxy.SearchAsync("io error test");

            Assert.False(res.Success);
            Assert.Equal(YtdlpErrorCode.OutputMissing, res.Error!.Code);
            Assert.Equal("5.6.1-ext", proxy.PluginVersion); // non degradato a builtin
        }
    }

    [Fact]
    public async Task S10_S11_S15_Http403SelfHealing_ConcurrentSearch_AndDiagnosticsLog()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        var logArgs = Path.Combine(ws.Root, "args.log");
        var h = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.12", failWith403: true));
        await using var proxy = CreateProxy(ws, h);
        await proxy.UpdateYtdlpAsync(force: true);

        // Prepara release fissa per il self-healing su 403
        h.YtdlpTag = "2026.12.13";
        h.YtdlpBinaryBytes = TempWorkspace.BuildPaddedScriptBytes(
            FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", logArgsPath: logArgs));

        // S10: 403 -> self-healing + singolo retry
        var r1 = await proxy.SearchAsync("albachiara karaoke", 5);
        Assert.True(r1.Success);
        Assert.Single(r1.Value!);
        Assert.Equal(2, h.YtdlpBinaryDownloadCount);

        // S11: ricerche simultanee
        var concurrent = await Task.WhenAll(
            proxy.SearchAsync("query 1", 5),
            proxy.SearchAsync("query 2", 5));
        Assert.All(concurrent, r => Assert.True(r.Success));

        // Verifica argomenti protocollo e diagnostica [SEARCH] / [PROCESS]
        string argsTxt = await File.ReadAllTextAsync(logArgs);
        Assert.Contains("--dump-single-json", argsTxt);
        Assert.Contains("--simulate", argsTxt);
        Assert.DoesNotContain("--no-warnings", argsTxt);

        string logFile = Directory.GetFiles(Path.Combine(ws.UserDataRoot, "logs"), "*.log").Single();
        string logTxt = await File.ReadAllTextAsync(logFile);
        Assert.Contains("[SEARCH]", logTxt);
        Assert.Contains("BEGIN operation=", logTxt);
        Assert.Contains("END operation=", logTxt);
        Assert.Contains("[PROCESS]", logTxt);
    }
}
