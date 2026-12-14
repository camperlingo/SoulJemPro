using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Plugins;
using Xunit;

namespace SoulJem.Ytdlp.Tests;

public sealed class PluginHotSwapTests
{
    private static YtdlpPluginProxy CreateProxy(TempWorkspace ws, FakeGitHubHandler? handler = null, Action<string>? loaderFault = null)
    {
        handler ??= new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));
        var binOpts = new SoulJemApp.Services.YtdlpBinaryManagerOptions
        {
            UserDataRoot = ws.UserDataRoot,
            AppBaseDirectory = ws.FakeFfmpegDir,
            CustomHttpHandler = handler,
            AllowSystemJsRuntimes = false
        };
        var loaderOpts = new YtdlpPluginLoaderOptions
        {
            UserDataRoot = ws.UserDataRoot,
            FaultInjectionHook = loaderFault
        };
        return new YtdlpPluginProxy(ws.UserDataRoot, binOpts, loaderOpts, writeToConsole: false);
    }

    [Fact]
    public async Task B01_MissingDll_UsesBuiltinFallback()
    {
        using var ws = new TempWorkspace();
        await using var proxy = CreateProxy(ws);

        await proxy.InitializeOfflineAsync();

        Assert.False(proxy.IsExternalPluginActive);
        Assert.Equal("5.6.1-builtin", proxy.PluginVersion);
    }

    [Fact]
    public async Task B02_CorruptDllOnDisk_FallsBackToBuiltin()
    {
        using var ws = new TempWorkspace();
        await using var proxy = CreateProxy(ws);

        byte[] junk = new byte[4096];
        Random.Shared.NextBytes(junk);
        await File.WriteAllBytesAsync(proxy.Loader.ActiveDllPath, junk);

        await proxy.InitializeOfflineAsync();

        Assert.False(proxy.IsExternalPluginActive);
        Assert.Equal("5.6.1-builtin", proxy.PluginVersion);
    }

    [Fact]
    public async Task B03_IncompatibleDllWithoutEntryPoint_Rejected()
    {
        using var ws = new TempWorkspace();
        await using var proxy = CreateProxy(ws);

        // Passiamo Contracts.dll stessa: è una DLL .NET valida ma NON contiene SoulJem.YtdlpPlugin.YtdlpPlugin
        string contractsPath = typeof(IYtdlpPlugin).Assembly.Location;
        await using var fs = File.OpenRead(contractsPath);
        var res = await proxy.ImportPluginAsync(fs);

        Assert.False(res.Success);
        Assert.Equal(YtdlpErrorCode.PluginIncompatible, res.Error?.Code);
        Assert.False(proxy.IsExternalPluginActive);
    }

    [Fact]
    public async Task B04_And_B08_ValidExternalDllHotSwapAndPersistenceAcrossRestart()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string dllPath = TempWorkspace.LocateBuiltExternalPluginDll();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13"));

        await using (var proxy1 = CreateProxy(ws, handler))
        {
            await proxy1.InitializeOfflineAsync();
            Assert.False(proxy1.IsExternalPluginActive);

            await using var fs = File.OpenRead(dllPath);
            var importRes = await proxy1.ImportPluginAsync(fs);

            Assert.True(importRes.Success, importRes.Error?.Message);
            Assert.True(proxy1.IsExternalPluginActive);
            Assert.Equal("5.6.1-ext", proxy1.PluginVersion);

            // Esegue davvero una ricerca con la DLL esterna appena caricata senza riavvio
            await proxy1.UpdateYtdlpAsync(force: true);
            var searchRes = await proxy1.SearchAsync("test live");
            Assert.True(searchRes.Success, searchRes.Error?.Message);
            Assert.Single(searchRes.Value!);
        }

        // B08: Riavvio -> nuovo proxy deve ricaricare automaticamente la DLL persistita
        await using (var proxy2 = CreateProxy(ws, handler))
        {
            await proxy2.InitializeOfflineAsync();
            Assert.True(proxy2.IsExternalPluginActive);
            Assert.Equal("5.6.1-ext", proxy2.PluginVersion);
        }
    }

    [Fact]
    public async Task B05_HotSwapDuringActiveDownload_OldFinishesCleanlyNewUsesNewPlugin()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        string dllPath = TempWorkspace.LocateBuiltExternalPluginDll();
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", sleepSeconds: 1));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var activeDownload = proxy.DownloadOrSearchAsync("https://www.youtube.com/watch?v=duringSwap", "");
        await Task.Delay(150);

        // Hot-swap mentre il download è in corso
        await using var fs = File.OpenRead(dllPath);
        var importRes = await proxy.ImportPluginAsync(fs);
        Assert.True(importRes.Success, importRes.Error?.Message);
        Assert.True(proxy.IsExternalPluginActive);

        var dlResult = await activeDownload;
        Assert.True(dlResult.Success, dlResult.Error?.Message);
        Assert.True(File.Exists(dlResult.Value));
    }

    [Fact]
    public async Task B06_InvalidUpgrade_PreservesCurrentlyActiveExternalPlugin()
    {
        using var ws = new TempWorkspace();
        string dllPath = TempWorkspace.LocateBuiltExternalPluginDll();
        await using var proxy = CreateProxy(ws);

        await using (var fs = File.OpenRead(dllPath))
        {
            var ok = await proxy.ImportPluginAsync(fs);
            Assert.True(ok.Success);
        }

        byte[] corrupt = new byte[4096];
        Random.Shared.NextBytes(corrupt);
        await using (var ms = new MemoryStream(corrupt))
        {
            var fail = await proxy.ImportPluginAsync(ms);
            Assert.False(fail.Success);
        }

        Assert.True(proxy.IsExternalPluginActive);
        Assert.Equal("5.6.1-ext", proxy.PluginVersion);
    }

    [Fact]
    public async Task B07_RepeatedUpgrades_UnloadCollectibleAssemblyLoadContext()
    {
        using var ws = new TempWorkspace();
        string dllPath = TempWorkspace.LocateBuiltExternalPluginDll();
        await using var proxy = CreateProxy(ws);

        WeakReference? retiredRef = await PerformTwoImportsAndCaptureRetiredWeakRefAsync(proxy, dllPath);
        Assert.NotNull(retiredRef);

        // Attesa breve per il Task di DisposeAsync + Unload() del contesto ritirato
        await Task.Delay(150);

        // GC.Collect consentito SOLO nei test (mai nel codice live)
        for (int i = 0; i < 12 && retiredRef!.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(40);
        }

        Assert.False(retiredRef!.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference?> PerformTwoImportsAndCaptureRetiredWeakRefAsync(YtdlpPluginProxy proxy, string dllPath)
    {
        for (int i = 0; i < 3; i++)
        {
            await using var fs = File.OpenRead(dllPath);
            var res = await proxy.ImportPluginAsync(fs);
            Assert.True(res.Success, res.Error?.Message);
        }
        return proxy.Loader.GetLastRetiredContextWeakReference();
    }

    [Fact]
    public async Task B09_FaultDuringPluginCommit_RollsBackCleanly()
    {
        using var ws = new TempWorkspace();
        string dllPath = TempWorkspace.LocateBuiltExternalPluginDll();

        bool failCommit = false;
        await using var proxy = CreateProxy(ws, loaderFault: phase =>
        {
            if (failCommit && phase == "PluginAfterMove")
                throw new IOException("Simulated power loss during plugin install");
        });

        // Prima installazione valida
        await using (var fs1 = File.OpenRead(dllPath))
        {
            var r1 = await proxy.ImportPluginAsync(fs1);
            Assert.True(r1.Success);
        }

        // Seconda installazione interrotta a metà -> rollback
        failCommit = true;
        await using (var fs2 = File.OpenRead(dllPath))
        {
            var r2 = await proxy.ImportPluginAsync(fs2);
            Assert.False(r2.Success);
        }

        // Il file attivo sul disco deve essere ripristinato ed il journal rimosso
        Assert.True(File.Exists(proxy.Loader.ActiveDllPath));
        Assert.False(File.Exists(proxy.Loader.JournalPath));
    }
}
