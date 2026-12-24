using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>送信意図を保存した後は、結果を確認できなくても送信し直しません。</summary>
internal sealed record TerminalStep(TerminalTarget Target, TerminalRunKey Key, bool Sent, TerminalCompletion? Result)
{
    /// <summary>操作に固定した実体を結果へ引き継ぎます。</summary>
    /// <returns>対象ごとの結果です。</returns>
    internal TerminalResult Row(TerminalCompletion value, int maximumCharacters = int.MaxValue)
    {
        bool truncated = value.Truncated || maximumCharacters < value.Stdout?.Length || maximumCharacters < value.Stderr?.Length;
        return new(Target.PeerId, Target.HostId, Target.InstanceId, Key.RequestId, value.Outcome, value.ProcessExitCode, Limit(value.Stdout),
            Limit(value.Stderr), value.Reason, value.DurationMs, truncated, value.FinishedAt, value.SessionId, Target.Principal);

        string? Limit(string? text)
        {
            if (text is null || text.Length <= maximumCharacters)
            {
                return text;
            }
            int length = maximumCharacters;
            if (0 < length && char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }
            return text[..length];
        }
    }
}
