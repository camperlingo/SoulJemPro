namespace SoulJem.Ytdlp.Contracts;

public enum YtdlpStage
{
    Preparing = 0,
    Searching = 1,
    RetrievingMetadata = 2,
    Downloading = 3,
    PostProcessing = 4,

    WaitingForUpdate = 10,
    UpdatingYtdlp = 11,
    UpdatingJsRuntime = 12,
    VerifyingBinaries = 13,
    Retrying = 14,

    Completed = 20,
    Failed = 21,
    Cancelled = 22
}

public sealed record YtdlpProgress(
    YtdlpStage Stage,
    int? Percent = null,
    string? Message = null);
