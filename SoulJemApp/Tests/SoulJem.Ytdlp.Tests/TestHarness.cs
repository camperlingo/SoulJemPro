using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulJem.Ytdlp.Tests;

internal sealed class TempWorkspace : IDisposable
{
    public string Root { get; }
    public string UserDataRoot { get; }
    public string FakeFfmpegDir { get; }

    public TempWorkspace(string prefix = "sj_v56_test_")
    {
        Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        UserDataRoot = Path.Combine(Root, "SoulJem_v5");
        FakeFfmpegDir = Path.Combine(Root, "ff_cli");
        Directory.CreateDirectory(UserDataRoot);
        Directory.CreateDirectory(FakeFfmpegDir);
    }

    public void InstallFakeFfmpegCli(string probeSampleRate = "48000", string? argsLogFile = null)
    {
        string logLine = argsLogFile is not null
            ? $"printf '%s\\n' \"$@\" >> \"{argsLogFile}\"\n"
            : "";

        string ffprobeScript =
            "#!/usr/bin/env bash\n" +
            logLine +
            $"echo \"{probeSampleRate}\"\n" +
            "exit 0\n";

        string ffmpegScript =
            "#!/usr/bin/env bash\n" +
            logLine +
            "in_file=\"\"\n" +
            "out_file=\"\"\n" +
            "prev=\"\"\n" +
            "for arg in \"$@\"; do\n" +
            "  if [ \"$prev\" = \"-i\" ]; then in_file=\"$arg\"; fi\n" +
            "  prev=\"$arg\"\n" +
            "  out_file=\"$arg\"\n" +
            "done\n" +
            "if [ -n \"$in_file\" ] && [ -n \"$out_file\" ] && [ -f \"$in_file\" ]; then\n" +
            "  cp \"$in_file\" \"$out_file\"\n" +
            "else\n" +
            "  printf 'FAKE_AUDIO_DATA_1234567890' > \"$out_file\"\n" +
            "fi\n" +
            "exit 0\n";

        WriteExecutable(Path.Combine(FakeFfmpegDir, "ffprobe"), ffprobeScript);
        WriteExecutable(Path.Combine(FakeFfmpegDir, "ffmpeg"), ffmpegScript);
    }

    public static void WriteExecutable(string path, string scriptBody)
    {
        string padded = PadScript(scriptBody);
        File.WriteAllText(path, padded, new UTF8Encoding(false));
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    public static byte[] BuildPaddedScriptBytes(string scriptBody)
        => new UTF8Encoding(false).GetBytes(PadScript(scriptBody));

    public static byte[] BuildZipWithSingleFile(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
            using var es = entry.Open();
            es.Write(content, 0, content.Length);
        }
        return ms.ToArray();
    }

    private static string PadScript(string body)
    {
        var sb = new StringBuilder(body);
        if (!body.EndsWith('\n')) sb.Append('\n');
        while (sb.Length < 1400)
            sb.Append("# padding_for_binary_size_validation_0123456789abcdef\n");
        return sb.ToString();
    }

    public static string LocateBuiltExternalPluginDll()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string relRelease = Path.Combine(dir, "ExternalPlugins", "SoulJem.YtdlpPlugin", "bin", "Release", "net8.0", "SoulJem.YtdlpPlugin.dll");
            if (File.Exists(relRelease)) return relRelease;

            string relDebug = Path.Combine(dir, "ExternalPlugins", "SoulJem.YtdlpPlugin", "bin", "Debug", "net8.0", "SoulJem.YtdlpPlugin.dll");
            if (File.Exists(relDebug)) return relDebug;

            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException("SoulJem.YtdlpPlugin.dll non trovata: compilare prima ExternalPlugins/SoulJem.YtdlpPlugin.");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
    }
}

internal sealed class FakeGitHubHandler : HttpMessageHandler
{
    public string YtdlpTag { get; set; } = "2026.12.13";
    public string DenoTag { get; set; } = "v2.9.9";
    public byte[] YtdlpBinaryBytes { get; set; }
    public byte[] DenoZipBytes { get; set; }

    public bool FailAllRequests { get; set; }
    public bool CorruptYtdlpChecksum { get; set; }
    public int TotalRequestCount => _totalRequests;
    public int YtdlpBinaryDownloadCount => _ytdlpDownloads;
    public ConcurrentQueue<string> RequestedUrls { get; } = new();

    private int _totalRequests;
    private int _ytdlpDownloads;

    public FakeGitHubHandler(string ytdlpScript, string denoVersion = "2.9.9")
    {
        YtdlpBinaryBytes = TempWorkspace.BuildPaddedScriptBytes(ytdlpScript);
        DenoZipBytes = BuildDenoZip(denoVersion);
    }

    public static byte[] BuildDenoZip(string denoVersion)
    {
        string denoScript = $"#!/usr/bin/env bash\necho \"deno {denoVersion} (release, x86_64-unknown-linux-gnu)\"\nexit 0\n";
        byte[] denoBytes = TempWorkspace.BuildPaddedScriptBytes(denoScript);
        return TempWorkspace.BuildZipWithSingleFile("deno", denoBytes);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _totalRequests);
        string url = request.RequestUri?.ToString() ?? "";
        RequestedUrls.Enqueue(url);

        if (FailAllRequests)
            throw new HttpRequestException("Simulated GitHub offline", null, HttpStatusCode.ServiceUnavailable);

        string path = request.RequestUri!.AbsolutePath;

        if (path.Equals("/yt-dlp/yt-dlp/releases/latest", StringComparison.Ordinal))
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri($"https://github.com/yt-dlp/yt-dlp/releases/tag/{YtdlpTag}");
            return Task.FromResult(r);
        }

        if (path.Equals("/denoland/deno/releases/latest", StringComparison.Ordinal))
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri($"https://github.com/denoland/deno/releases/tag/{DenoTag}");
            return Task.FromResult(r);
        }

        if (path.EndsWith("/SHA2-256SUMS", StringComparison.Ordinal))
        {
            string sha = CorruptYtdlpChecksum
                ? new string('0', 64)
                : Convert.ToHexString(SHA256.HashData(YtdlpBinaryBytes)).ToLowerInvariant();
            string txt = $"{sha}  yt-dlp_linux\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(txt, Encoding.UTF8, "text/plain")
            });
        }

        if (path.EndsWith("/yt-dlp_linux", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _ytdlpDownloads);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(YtdlpBinaryBytes)
            });
        }

        if (path.EndsWith(".sha256sum", StringComparison.Ordinal))
        {
            string sha = Convert.ToHexString(SHA256.HashData(DenoZipBytes)).ToLowerInvariant();
            string txt = $"{sha}  deno-x86_64-unknown-linux-gnu.zip\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(txt, Encoding.UTF8, "text/plain")
            });
        }

        if (path.EndsWith(".zip", StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(DenoZipBytes)
            });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static string BuildFakeYtdlpScript(
        string version,
        bool failWith403 = false,
        bool emptySearch = false,
        int sleepSeconds = 0,
        string? logArgsPath = null)
    {
        string logSnippet = logArgsPath is not null
            ? $"printf 'CALL\\n' >> \"{logArgsPath}\"; for a in \"$@\"; do printf '%s\\n' \"$a\" >> \"{logArgsPath}\"; done\n"
            : "";

        string sleepSnippet = sleepSeconds > 0 ? $"sleep {sleepSeconds}\n" : "";

        string failSnippet = failWith403
            ? "echo 'ERROR: unable to download video data: HTTP Error 403: Forbidden' >&2\nexit 1\n"
            : "";

        string searchOutput = emptySearch
            ? "echo '{\"_type\":\"playlist\",\"entries\":[]}'\n"
            : "echo '{\"_type\":\"playlist\",\"entries\":[{\"title\":\"Brano Test\",\"webpage_url\":\"https://www.youtube.com/watch?v=abc123\",\"duration_string\":\"03:45\",\"thumbnail\":\"https://i.ytimg.com/vi/abc123/hqdefault.jpg\"}]}'\n";

        return
            "#!/usr/bin/env bash\n" +
            logSnippet +
            "if [ \"$1\" = \"--version\" ]; then\n" +
            $"  echo \"{version}\"\n" +
            "  exit 0\n" +
            "fi\n" +
            sleepSnippet +
            failSnippet +
            "is_search=0\n" +
            "is_title=0\n" +
            "out_tpl=\"\"\n" +
            "fmt=\"mp4\"\n" +
            "prev=\"\"\n" +
            "last_arg=\"\"\n" +
            "for arg in \"$@\"; do\n" +
            "  if [ \"$arg\" = \"--dump-json\" ] || [ \"$arg\" = \"--dump-single-json\" ]; then is_search=1; fi\n" +
            "  if [ \"$arg\" = \"%(title)s\" ]; then is_title=1; fi\n" +
            "  if [ \"$prev\" = \"-o\" ]; then out_tpl=\"$arg\"; fi\n" +
            "  if [ \"$prev\" = \"--audio-format\" ]; then fmt=\"$arg\"; fi\n" +
            "  prev=\"$arg\"\n" +
            "  last_arg=\"$arg\"\n" +
            "done\n" +
            "if [ \"$is_search\" = \"1\" ]; then\n" +
            searchOutput +
            "  exit 0\n" +
            "fi\n" +
            "if [ \"$is_title\" = \"1\" ]; then\n" +
            "  echo \"Titolo Dal Link\"\n" +
            "  exit 0\n" +
            "fi\n" +
            "dir_name=$(dirname \"$out_tpl\")\n" +
            "base_tpl=$(basename \"$out_tpl\")\n" +
            "safe_id=$(printf '%s' \"$last_arg\" | tr -cd 'A-Za-z0-9' | tail -c 10)\n" +
            "if printf '%s' \"$base_tpl\" | grep -q '%(title)'; then\n" +
            "  final_file=\"$dir_name/Track_${safe_id}.${fmt}\"\n" +
            "else\n" +
            "  stem=\"${base_tpl%.%(ext)s}\"\n" +
            "  stem=\"${stem//%%/%}\"\n" +
            "  final_file=\"$dir_name/${stem}.${fmt}\"\n" +
            "fi\n" +
            "printf 'MEDIA_PAYLOAD_%s_%s' \"$last_arg\" \"" + version + "\" > \"$final_file\"\n" +
            "echo \"[download]  50.0% of 1.00MiB\"\n" +
            "echo \"[download] 100.0% of 1.00MiB\"\n" +
            "echo \"__SOULJEM_FINAL_FILE__:${final_file}\"\n" +
            "exit 0\n";
    }
}
