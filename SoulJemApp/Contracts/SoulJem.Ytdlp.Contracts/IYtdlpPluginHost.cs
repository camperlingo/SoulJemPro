using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulJem.Ytdlp.Contracts;

public sealed record YtdlpToolchain(
    string YtdlpPath,
    string? JsRuntimeName,
    string? JsRuntimePath,
    string? FfmpegDirectory,
    long Generation);

public sealed record YtdlpProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    TimeSpan? Timeout = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

public sealed record YtdlpProcessResult(
    int ExitCode,
    bool TimedOut,
    string StdOutTail,
    string StdErrTail);

public interface IYtdlpPluginHost
{
    string DefaultDownloadFolder { get; }
    string JobsStagingRootFolder { get; }

    YtdlpToolchain GetToolchainSnapshot();

    Task<YtdlpProcessResult> RunProcessAsync(
        YtdlpProcessRequest request,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken cancellationToken = default);
}
