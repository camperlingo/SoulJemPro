using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Plugins;
using SoulJemApp.Services;
using Xunit;

namespace SoulJem.Ytdlp.Tests;

public sealed class SearchFix02Tests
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

    [Fact]
    public async Task F01_ExplicitBrowserPreferencePassesCookiesFromBrowser()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        await File.WriteAllTextAsync(Path.Combine(ws.UserDataRoot, "yt_search_browser.txt"), "chrome");
        var logArgs = Path.Combine(ws.Root, "args_browser.log");
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", logArgsPath: logArgs));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var res = await proxy.SearchAsync("annalisa esibizionista karaoke", 10);
        Assert.True(res.Success);
        Assert.Single(res.Value!);
        string logged = await File.ReadAllTextAsync(logArgs);
        Assert.Contains("--cookies-from-browser", logged);
        Assert.Contains("chrome", logged);
    }

    [Fact]
    public async Task F02_LockedBrowserFallsBackToAnonymousSocsAndCleansTempFile()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        await File.WriteAllTextAsync(Path.Combine(ws.UserDataRoot, "yt_search_browser.txt"), "chrome");
        string cookieCapture = Path.Combine(ws.Root, "cookie_capture.txt");
        string cookiePathLog = Path.Combine(ws.Root, "cookie_path.txt");

        string script =
            "#!/usr/bin/env bash\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\n" +
            "prev=\"\"\n" +
            "for a in \"$@\"; do\n" +
            "  if [ \"$a\" = \"--cookies-from-browser\" ]; then echo 'ERROR: Could not copy Chrome cookie database' >&2; exit 1; fi\n" +
            $"  if [ \"$prev\" = \"--cookies\" ]; then echo \"$a\" > \"{cookiePathLog}\"; cat \"$a\" > \"{cookieCapture}\"; fi\n" +
            "  prev=\"$a\"\n" +
            "done\n" +
            "echo '{\"_type\":\"playlist\",\"entries\":[{\"title\":\"Annalisa - Esibizionista (Karaoke)\",\"webpage_url\":\"https://www.youtube.com/watch?v=nESUnU-i1K8\"}]}'\n" +
            "exit 0\n";

        var handler = new FakeGitHubHandler(script);
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);
        int dlBefore = handler.YtdlpBinaryDownloadCount;

        var res = await proxy.SearchAsync("annalisa esibizionista karaoke", 10);
        Assert.True(res.Success);
        Assert.Single(res.Value!);
        Assert.Equal(dlBefore, handler.YtdlpBinaryDownloadCount);
        Assert.Contains("\tSOCS\t", await File.ReadAllTextAsync(cookieCapture));
        Assert.False(File.Exists((await File.ReadAllTextAsync(cookiePathLog)).Trim()));
    }

    [Fact]
    public async Task F03_StrictFallbackFiltersOutUnrelatedSongs()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        await File.WriteAllTextAsync(Path.Combine(ws.UserDataRoot, "yt_search_browser.txt"), "none");

        string script =
            "#!/usr/bin/env bash\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 2026.12.13; exit 0; fi\n" +
            "last=\"${!#}\"\n" +
            "if [[ \"$last\" == *\"esibizionista\"* ]]; then\n" +
            "  echo '{\"_type\":\"playlist\",\"entries\":[]}'\n" +
            "else\n" +
            "  echo '{\"_type\":\"playlist\",\"entries\":[" +
                "{\"title\":\"Annalisa - Sinceramente (Karaoke)\",\"webpage_url\":\"https://www.youtube.com/watch?v=aaa11111111\"}," +
                "{\"title\":\"Annalisa - Bellissima (Karaoke)\",\"webpage_url\":\"https://www.youtube.com/watch?v=ccc33333333\"}," +
                "{\"title\":\"Annalisa - Esibizionista (Karaoke)\",\"webpage_url\":\"https://www.youtube.com/watch?v=bbb22222222\"}," +
                "{\"title\":\"Annalisa - Esibizionista (Karaoke) Dup\",\"webpage_url\":\"https://www.youtube.com/watch?v=bbb22222222\"}" +
            "]}'\n" +
            "fi\n" +
            "exit 0\n";

        var handler = new FakeGitHubHandler(script);
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        var res = await proxy.SearchAsync("annalisa esibizionista karaoke", 10);
        Assert.True(res.Success);
        Assert.Single(res.Value!); // Sinceramente e Bellissima scartati, duplicato rimosso
        Assert.Equal("Annalisa - Esibizionista (Karaoke)", res.Value![0].Title);
    }

    [Fact]
    public async Task F04_ExternalPluginV562LoadsAndUsesBrowserCookies()
    {
        using var ws = new TempWorkspace();
        ws.InstallFakeFfmpegCli();
        await File.WriteAllTextAsync(Path.Combine(ws.UserDataRoot, "yt_search_browser.txt"), "firefox");
        var logArgs = Path.Combine(ws.Root, "args_ext.log");
        var handler = new FakeGitHubHandler(FakeGitHubHandler.BuildFakeYtdlpScript("2026.12.13", logArgsPath: logArgs));
        await using var proxy = CreateProxy(ws, handler);
        await proxy.UpdateYtdlpAsync(force: true);

        await using var fs = File.OpenRead(TempWorkspace.LocateBuiltExternalPluginDll());
        var imp = await proxy.ImportPluginAsync(fs);
        Assert.True(imp.Success);
        Assert.Equal("5.6.2-ext", proxy.PluginVersion);

        var res = await proxy.SearchAsync("esibizionista karaoke", 5);
        Assert.True(res.Success);
        string logged = await File.ReadAllTextAsync(logArgs);
        Assert.Contains("--cookies-from-browser", logged);
        Assert.Contains("firefox", logged);
    }
}
