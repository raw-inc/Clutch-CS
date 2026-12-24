using ReArtWord.Contents.BackgroundService.Contracts.Terminal;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

/// <summary>CLI と受付側で同じ対象指定の規則を適用します。</summary>
public static class TerminalSelection
{
    /// <summary>複数への直接入力や、計画外の対象への起動を禁止します。</summary>
    public static void Validate(TerminalCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Cluster);
        ArgumentNullException.ThrowIfNull(command.Peers);
        ArgumentNullException.ThrowIfNull(command.Exclude);
        bool byId = command.Action is "start" or "status";
        bool multiple = command.Action is "targets" or "list" or "preview";
        bool session = command.Action is "attach" or "detach" or "close";
        bool application = command.Action is "exec" or "preview";
        bool plan = command.Action is "start";
        bool operation = command.Action is "exec" or "start" or "status";
        bool preview = command.Action is "preview";
        bool validPrivilege = command.Privilege is "user" or "admin" or "system";
        if (!validPrivilege || (byId && (command.Peers.Count != 0 || command.All)) || !byId && command.All == (command.Peers.Count != 0)
            || !multiple && !byId && command.Peers.Count != 1 || !command.All && command.Exclude.Count != 0
            || command.Peers.Concat(command.Exclude).Any(string.IsNullOrWhiteSpace)
            || command.Peers.Distinct(StringComparer.Ordinal).Count() != command.Peers.Count
            || command.Exclude.Distinct(StringComparer.Ordinal).Count() != command.Exclude.Count)
        {
            throw new ArgumentException("Check duplicate targets. Use --cluster NAME --peer ID or --cluster NAME --all-peers [--exclude-peer ID].");
        }
        if (session != command.SessionId.HasValue || plan != command.PlanId.HasValue || operation != command.OperationId.HasValue
            || command.OperationId == Guid.Empty || command.PlanId == Guid.Empty || command.SessionId == Guid.Empty
            || application != (command.Application is not null) || command.Parallel < 1 || 16 < command.Parallel
            || command.ExpectCount is < 1 || !preview && (command.Parallel != 1 || command.ExpectCount.HasValue)
            || (preview || command.Detached) && command.Application is { Input: true } or { Pty: true })
        {
            throw new ArgumentException("Check the required ID, application and parallelism. Use terminal --help.");
        }
        command.Application?.Validate();
    }
}
