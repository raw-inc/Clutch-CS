using ReArtWord.Contents.BackgroundService.Contracts.Execution;

namespace ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;

/// <summary>段階要求の ID とは別に、本文を保存する試行の ID と発行元の受付期限を固定します。</summary>
internal sealed record FileStageSave(Guid SaveId, RequestClockStamp Clock, string Fingerprint);
