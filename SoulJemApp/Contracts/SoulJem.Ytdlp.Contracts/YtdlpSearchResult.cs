namespace SoulJem.Ytdlp.Contracts;

public sealed record YtdlpSearchResult(
    string Title,
    string Url,
    string Duration,
    string ThumbnailUrl);
