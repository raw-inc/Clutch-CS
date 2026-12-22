namespace ReArtWord.Contents.BackgroundService.Infrastructure.Cluster.Membership;

/// <summary>保存されたグループは、メンバーの停止や退役で自動変更しません。</summary>
internal sealed class PeerHostGroups
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, IReadOnlyList<string>> groups = new(StringComparer.Ordinal);

    /// <summary>共有設定のGroup集合を更新します。</summary>
    public void UpdateHostGroups(IReadOnlyDictionary<string, IReadOnlyList<string>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        using (gate.EnterScope())
        {
            groups.Clear();
            foreach (KeyValuePair<string, IReadOnlyList<string>> value in values)
            {
                groups[value.Key] = value.Value.Distinct(StringComparer.Ordinal).ToArray();
            }
        }
    }

    /// <summary>呼出元から変更できないGroup集合を返します。</summary>
    /// <returns>現在の所属。</returns>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetHostGroups()
    {
        using (gate.EnterScope())
        {
            return groups.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal);
        }
    }
}
