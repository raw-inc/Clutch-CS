namespace ReArtWord.Contents.BackgroundService.Contracts.Processes;

/// <summary>同じ PC と PID 名前空間で、壁時計の補正に影響されずに Linux の起動回を識別します。</summary>
/// <param name="BootId">カーネルが発行した OS 起動 ID です。</param>
/// <param name="StartTicks">OS 起動からプロセス開始までのカーネルのクロック数です。</param>
public sealed record LinuxProcessStart(Guid BootId, ulong StartTicks);
