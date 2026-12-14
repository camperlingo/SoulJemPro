using Avalonia.Media.Imaging;
using SoulJem.Ytdlp.Contracts;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SoulJemApp.Models
{
    public sealed class YouTubeResultItem : IDisposable
    {
        private const int MaxThumbnailBytes = 5 * 1024 * 1024;
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();
        private static readonly SemaphoreSlim DownloadConcurrency = new(4, 4);

        private int _disposed;

        public string Title { get; set; } = "Sconosciuto";
        public string Url { get; set; } = "";
        public string Duration { get; set; } = "00:00";
        public string ThumbnailUrl { get; set; } = "";
        public Bitmap? ThumbnailImage { get; set; }

        public static YouTubeResultItem FromDto(YtdlpSearchResult dto) => new()
        {
            Title = dto.Title,
            Url = dto.Url,
            Duration = dto.Duration,
            ThumbnailUrl = dto.ThumbnailUrl
        };

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SoulJemPro/5.6");
            return client;
        }

        public async Task<Bitmap?> LoadImageAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(ThumbnailUrl))
                return null;

            if (!Uri.TryCreate(ThumbnailUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            bool entered = false;
            try
            {
                await DownloadConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;

                using var resp = await SharedHttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return null;

                if (resp.Content.Headers.ContentLength is > MaxThumbnailBytes)
                    return null;

                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] buffer = new byte[16384];
                int total = 0;

                while (true)
                {
                    int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                        break;

                    total += read;
                    if (total > MaxThumbnailBytes)
                        return null;

                    ms.Write(buffer, 0, read);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0)
                    return null;

                ms.Position = 0;
                var bmp = new Bitmap(ms);

                if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                {
                    bmp.Dispose();
                    return null;
                }

                ThumbnailImage?.Dispose();
                ThumbnailImage = bmp;
                return bmp;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (entered)
                    DownloadConcurrency.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var bmp = ThumbnailImage;
            ThumbnailImage = null;
            try { bmp?.Dispose(); } catch { }
        }
    }
}
