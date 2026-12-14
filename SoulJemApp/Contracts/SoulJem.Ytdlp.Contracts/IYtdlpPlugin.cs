using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulJem.Ytdlp.Contracts;

public interface IYtdlpPlugin : IAsyncDisposable
{
    int ContractVersion { get; }
    string PluginVersion { get; }

    Task<YtdlpResult<IReadOnlyList<YtdlpSearchResult>>>
        SearchAsync(
            string query,
            int maxResults = 9,
            IProgress<YtdlpProgress>? progress = null,
            CancellationToken cancellationToken = default);

    Task<YtdlpResult<string>>
        GetTitleFromUrlAsync(
            string url,
            IProgress<YtdlpProgress>? progress = null,
            CancellationToken cancellationToken = default);

    Task<YtdlpResult<string>>
        DownloadOrSearchAsync(
            string query,
            string targetFolder,
            IProgress<YtdlpProgress>? progress = null,
            bool onlyAudio = false,
            CancellationToken cancellationToken = default);

    Task<YtdlpResult<string>>
        DownloadAudioCustomAsync(
            string url,
            string targetFolder,
            string fileName,
            string format,
            string bitrate,
            string hz,
            IProgress<YtdlpProgress>? progress = null,
            CancellationToken cancellationToken = default);
}
