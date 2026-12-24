using System.Diagnostics;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Contracts.Terminal;
using ReArtWord.Contents.BackgroundService.ManagementTransport.Terminal.Commands;

namespace ReArtWord.Contents.BackgroundService.ClientHost.Terminal.Commands;

/// <summary>計画の消費と操作の受付を一件のファイルで確定します。ClientHost は状態フォルダーを排他所有します。</summary>
internal sealed class TerminalLedger(ClientHostOptions options)
{
    private readonly Lock sync = new();
    private readonly Dictionary<Guid, TerminalPlan> plans = [];
    private readonly Dictionary<Guid, Guid> consumed = [];
    private readonly HashSet<Guid> running = [];
    private string Root => TerminalFiles.Root(options.StateDirectory);

    /// <summary>同じ内容でも確認のたびに別の ID を発行します。</summary>
    /// <returns>開始時に再照合する計画です。</returns>
    internal TerminalPlan Prepare(TerminalCommand command, string actor, TerminalTarget[] targets)
    {
        TerminalPlan plan = new(Guid.NewGuid(), actor, Stopwatch.GetTimestamp(), command, targets);
        using (sync.EnterScope())
        {
            foreach (Guid id in plans.Where(item => item.Value.Expired).Select(item => item.Key).ToArray())
            {
                plans.Remove(id);
            }
            if (256 <= plans.Count)
            {
                throw new InvalidOperationException("Too many pending plans.");
            }
            plans.Add(plan.Id, plan);
        }
        return plan;
    }

    /// <summary>他の端末が計画を消費する瞬間に照会しても、元の操作と未使用の計画のどちらかを返します。</summary>
    /// <returns>操作と計画のいずれか一方です。</returns>
    internal (TerminalOperation? Operation, TerminalPlan? Plan) Resolve(TerminalCommand command, string actor)
    {
        using (sync.EnterScope())
        {
            if (Existing(command, actor) is { } prior)
            {
                return (prior, null);
            }
            return (null, Plan(command, actor));
        }
    }

    /// <summary>未使用の計画だけを返します。再起動時に引数を復元して実行することはありません。</summary>
    /// <returns>確認済みの対象と実行内容です。</returns>
    internal TerminalPlan Plan(TerminalCommand command, string actor)
    {
        using (sync.EnterScope())
        {
            if (!plans.TryGetValue(command.PlanId!.Value, out TerminalPlan? plan) || plan.Expired)
            {
                throw new ArgumentException("Plan missing or expired. Run terminal preview again.");
            }
            Authorize(plan.Command.Cluster, plan.Actor, command.Cluster, actor);
            return plan;
        }
    }

    /// <summary>要求 ID または消費済みの計画から、元の操作を返します。</summary>
    /// <returns>元の操作。未受付なら null。</returns>
    internal TerminalOperation? Existing(TerminalCommand command, string actor)
    {
        using (sync.EnterScope())
        {
            Guid id = command.OperationId!.Value;
            if (File.Exists(PathFor(id)))
            {
                TerminalOperation current = Read(id, command.Cluster, actor);
                if (!string.Equals(current.Fingerprint, Fingerprint(command), StringComparison.Ordinal))
                {
                    throw new ArgumentException("Operation ID already belongs to another request. Use terminal status.");
                }
                return current;
            }
            if (command.PlanId is Guid plan)
            {
                if (consumed.TryGetValue(plan, out Guid owner))
                {
                    return Read(owner, command.Cluster, actor);
                }
                if (!plans.ContainsKey(plan))
                {
                    foreach (string path in Directory.EnumerateFiles(Root, "*.json"))
                    {
                        TerminalOperation item = TerminalFiles.Read<TerminalOperation>(path);
                        if (item.PlanId == plan)
                        {
                            consumed[plan] = item.OperationId;
                            return Read(item.OperationId, command.Cluster, actor);
                        }
                    }
                }
            }
            return null;
        }
    }

    /// <summary>配布先ごとの要求 ID と計画 ID を同時に公開してから送信を許可します。</summary>
    /// <returns>確定した操作と、呼出元が実行を担当するかどうかです。</returns>
    internal (TerminalOperation Operation, bool Owner) Accept(TerminalCommand command, string actor, IReadOnlyList<TerminalTarget> targets)
    {
        using (sync.EnterScope())
        {
            if (Existing(command, actor) is { } known)
            {
                return (known, false);
            }
            if (command.PlanId.HasValue)
            {
                _ = Plan(command, actor);
            }
            Guid id = command.OperationId!.Value;
            TerminalStep[] steps = targets.Select(peer => new TerminalStep(peer, new(id, Guid.NewGuid(), Guid.NewGuid()), false, null)).ToArray();
            TerminalOperation operation = new(id, command.PlanId, command.Cluster, actor, Fingerprint(command), DateTimeOffset.UtcNow, steps);
            TerminalFiles.Write(PathFor(id), operation);
            if (command.PlanId is Guid plan)
            {
                consumed[plan] = id;
                plans.Remove(plan);
            }
            running.Add(id);
            return (operation, true);
        }
    }

    /// <summary>同じ ID の入力が変わっていないことを確認します。待ち方の違いは再実行理由にしません。</summary>
    /// <returns>引数を含む比較用の識別子です。</returns>
    private static string Fingerprint(TerminalCommand command)
        => ContractJson.Hash(command with { Detached = false, AllowSameHost = false });

    /// <summary>確定済みの対象だけを更新し、別のピアの結果を上書きしません。</summary>
    internal void Save(TerminalOperation operation, int index, TerminalStep value)
    {
        using (sync.EnterScope())
        {
            TerminalOperation current = Read(operation.OperationId, operation.ClusterId, operation.CreatedBy);
            TerminalStep[] steps = current.Steps.ToArray();

            // 先に照会で確定した結果を、遅れて届いた開始応答や未確認の状態で巻き戻しません。
            bool confirmed = steps[index].Result?.Outcome is "succeeded" or "failed" or "cancelled" or "notStarted";
            if (confirmed)
            {
                return;
            }
            steps[index] = value;
            TerminalFiles.Write(PathFor(current.OperationId), current with { Steps = steps }, true);
        }
    }

    /// <summary>送信タスクがなくなった後、未送信の対象を起動待ちと表示し続けないようにします。</summary>
    internal void Finish(Guid id)
    {
        using (sync.EnterScope())
        {
            running.Remove(id);
        }
    }

    /// <summary>保存記録と現在の配送状態を同じ時点で確認します。</summary>
    /// <returns>照会者の操作と配送の継続状況です。</returns>
    internal (TerminalOperation Operation, bool Active) Lookup(Guid id, string cluster, string actor)
    {
        using (sync.EnterScope())
        {
            return (Read(id, cluster, actor), running.Contains(id));
        }
    }

    /// <summary>保存先は操作 ID だけから決定します。</summary>
    /// <returns>操作の保存先です。</returns>
    private string PathFor(Guid id) => Path.Combine(Root, id.ToString("N") + ".json");

    /// <summary>他のアカウントの操作結果は返しません。</summary>
    /// <returns>検証済みの操作記録です。</returns>
    private TerminalOperation Read(Guid id, string cluster, string actor)
    {
        TerminalOperation operation = TerminalFiles.Read<TerminalOperation>(PathFor(id));
        Authorize(operation.ClusterId, operation.CreatedBy, cluster, actor);
        if (operation.OperationId != id)
        {
            throw new InvalidDataException("Wrong operation ID.");
        }
        return operation;
    }

    /// <summary>表示名ではなくローカルの実行アカウントを照合します。</summary>
    private static void Authorize(string expected, string owner, string cluster, string actor)
    {
        if (!string.Equals(owner, actor, StringComparison.Ordinal) || !string.Equals(expected, cluster, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException();
        }
    }
}
