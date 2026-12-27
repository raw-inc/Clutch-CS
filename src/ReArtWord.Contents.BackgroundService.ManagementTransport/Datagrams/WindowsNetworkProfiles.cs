using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

/// <summary>同じ IPv4 のまま変わる Windows のネットワーク分類を、アダプターごとに読み取ります。</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNetworkProfiles
{
    private static readonly Guid managerClass = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Lock gate = new();
    private static Task<Dictionary<Guid, NetworkProfile>>? pending;
    private static long started;

    /// <summary>複数の待受で同じ列挙を共有し、COM の応答待ちをパケット処理や停止に持ち込みません。</summary>
    /// <returns>選択した NIC が未接続なら null です。</returns>
    internal static async ValueTask<NetworkProfile?> ReadAsync(string interfaceId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(interfaceId, out Guid adapter))
        {
            return null;
        }
        Task<Dictionary<Guid, NetworkProfile>> observation;
        using (gate.EnterScope())
        {
            if (pending is null || (pending.IsCompleted && TimeSpan.FromSeconds(1) <= TimeProvider.System.GetElapsedTime(started)))
            {
                started = TimeProvider.System.GetTimestamp();
                pending = Task.Run(Capture, CancellationToken.None);
            }
            observation = pending;
        }
        Dictionary<Guid, NetworkProfile> snapshot = await observation.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.TryGetValue(adapter, out NetworkProfile profile))
        {
            return profile;
        }
        return null;
    }

    /// <summary>アダプター名や既定経路ではなく、構成に保存した GUID をキーにします。</summary>
    /// <returns>1 回の列挙で確認できた接続と分類です。</returns>
    private static Dictionary<Guid, NetworkProfile> Capture()
    {
        Dictionary<Guid, NetworkProfile> result = [];
        Type type = Type.GetTypeFromCLSID(managerClass, true)!;
        INetworkListManager manager = (INetworkListManager)Activator.CreateInstance(type)!;
        try
        {
            IConnections connections = manager.GetNetworkConnections();
            try
            {
                connections.Next(1, out IConnection connection, out uint fetched);
                while (fetched != 0)
                {
                    try
                    {
                        INetwork network = connection.GetNetwork();
                        try
                        {
                            result[connection.GetAdapterId()] = new(network.GetNetworkId(), network.GetCategory());
                        }
                        finally
                        {
                            _ = Marshal.ReleaseComObject(network);
                        }
                    }
                    finally
                    {
                        _ = Marshal.ReleaseComObject(connection);
                    }
                    connections.Next(1, out connection, out fetched);
                }
                return result;
            }
            finally
            {
                _ = Marshal.ReleaseComObject(connections);
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(manager);
        }
    }

    // netlistmgr.h の dual interface は宣言順で呼び出されるため、読み取らない項目のスロットも残します。
    // https://learn.microsoft.com/windows/win32/api/netlistmgr/
    /// <summary>接続一覧を提供する Network List Manager です。</summary>
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        /// <summary>条件に合うネットワークを列挙します。</summary>
        public void GetNetworks(int flags, out IntPtr networks);

        /// <summary>指定したネットワークを取得します。</summary>
        public void GetNetwork(Guid id, out IntPtr network);

        /// <summary>接続を列挙します。</summary>
        /// <returns>アダプターごとの接続列挙子です。</returns>
        public IConnections GetNetworkConnections();
    }

    /// <summary>INetworkConnection の列挙子です。</summary>
    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnections
    {
        /// <summary>Automation 用の列挙子を取得します。</summary>
        public void GetEnumerator(out IntPtr enumerator);

        /// <summary>接続を一件ずつ読みます。末尾では fetched が 0 になります。</summary>
        public void Next(uint count, out IConnection connection, out uint fetched);
    }

    /// <summary>ネットワークと NIC の対応を示す接続です。</summary>
    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnection
    {
        /// <summary>接続先を取得します。</summary>
        /// <returns>この接続に対するネットワークです。</returns>
        public INetwork GetNetwork();

        /// <summary>インターネット接続状態を取得します。</summary>
        public void IsConnectedToInternet(out short connected);

        /// <summary>接続状態を取得します。</summary>
        public void IsConnected(out short connected);

        /// <summary>接続の種類を取得します。</summary>
        public void GetConnectivity(out int connectivity);

        /// <summary>接続の識別子を取得します。</summary>
        public void GetConnectionId(out Guid id);

        /// <summary>接続に使用する NIC を特定します。</summary>
        /// <returns>構成の interfaceId と照合する GUID です。</returns>
        public Guid GetAdapterId();
    }

    /// <summary>Windows が識別したネットワークです。</summary>
    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        /// <summary>ネットワーク名を取得します。</summary>
        public void GetName(out IntPtr name);

        /// <summary>ネットワーク名の設定スロットです。</summary>
        public void SetName(IntPtr name);

        /// <summary>説明を取得します。</summary>
        public void GetDescription(out IntPtr description);

        /// <summary>説明の設定スロットです。</summary>
        public void SetDescription(IntPtr description);

        /// <summary>接続先を識別します。</summary>
        /// <returns>ネットワークの GUID です。</returns>
        public Guid GetNetworkId();

        /// <summary>ドメインの種類を取得します。</summary>
        public void GetDomainType(out int domain);

        /// <summary>所属する接続を取得します。</summary>
        public void GetNetworkConnections(out IntPtr connections);

        /// <summary>作成と接続の時刻を取得します。</summary>
        public void GetTimeCreatedAndConnected(out uint low, out uint high, out uint connectedLow, out uint connectedHigh);

        /// <summary>インターネット接続状態を取得します。</summary>
        public void IsConnectedToInternet(out short connected);

        /// <summary>接続状態を取得します。</summary>
        public void IsConnected(out short connected);

        /// <summary>接続の種類を取得します。</summary>
        public void GetConnectivity(out int connectivity);

        /// <summary>現在のネットワーク分類を取得します。</summary>
        /// <returns>NLM_NETWORK_CATEGORY の値です。</returns>
        public int GetCategory();
    }
}
