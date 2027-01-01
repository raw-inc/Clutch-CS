using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Files;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Cluster;
using ReArtWord.Contents.BackgroundService.Infrastructure.Files.Transactions;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Routing;
using ReArtWord.Contents.BackgroundService.Nodes.FileSystem;
using ReArtWord.Contents.BackgroundService.Runtime.Nodes;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.FilesTransactions;

/// <summary>実際の保存先と UDP・許可ルート内のファイルを持つ試験Peerです。</summary>
internal sealed class FileTestPeer : IAsyncDisposable
{
    private readonly RepositoryRuntime runtime;
    private readonly MediaTestFiles files;

    /// <summary>試験の終了まで保存先を所有し、Coreと同じ接続寿命を使用します。</summary>
    private FileTestPeer(RepositoryRuntime runtime, MediaTestFiles files, string clusterId, string peerId, int port, bool fresh, Func<INode, INode>? wrap, Func<IDurableRepository, IDurableRepository>? clusterStorage)
    {
        this.runtime = runtime;
        this.files = files;
        Root = files.Root;
        Repository = runtime.Repository;
        Cluster = new PeerCluster(new ClusterOptions(clusterId, peerId, peerId, "127.0.0.1", "127.255.255.255", port, 1, fresh, Root) { HeartbeatInterval = TimeSpan.FromMilliseconds(50), RequestTimeout = TimeSpan.FromSeconds(2) }, clusterStorage?.Invoke(Repository) ?? Repository) { ReadinessCheck = token => ValueTask.FromResult(true) };
        FileSystemOptions options = new([Root], RecoveryDirectory: Path.Combine(Root, "recovery"));
        Registry = new NodeRegistry(FileSystemNodeRegistration.Create(options).Select(node => wrap?.Invoke(node) ?? node));
        Transactions = new FileTransactionService(Registry, Cluster, Repository, options);
        Cluster.RemoteExecutionHandler = (request, token) => Transactions.ExecuteFileAsync((IActionNode)Registry.Find(request.Node.Type)!, Context(request), token).AsTask();
    }

    /// <summary>既定の保存先で WAL と接続の所有期間を設定します。</summary>
    /// <returns>終了時に保存先も解放する試験 Peer です。</returns>
    internal static Task<FileTestPeer> CreateAsync(string clusterId, string peerId, int port, bool fresh, Func<INode, INode>? wrap = null, CancellationToken cancellationToken = default)
        => CreateWithStorageAsync(clusterId, peerId, port, fresh, new(), wrap, cancellationToken: cancellationToken);

    /// <summary>実行用と要求履歴の保存先を指定できるようにします。</summary>
    /// <returns>終了時に保存先も解放する試験Peerです。</returns>
    // 抑制理由: 成功時は試験Peerへ所有権を渡し、構築失敗時はfinallyで解放します。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SourceQuality", "RAW141", Justification = "返却する試験Peerが保存先を所有し、構築失敗時だけfinallyで破棄します。")]
    internal static async Task<FileTestPeer> CreateWithStorageAsync(string clusterId, string peerId, int port, bool fresh, PersistenceOptions options, Func<INode, INode>? wrap = null, Func<IDurableRepository, IDurableRepository>? clusterStorage = null, CancellationToken cancellationToken = default)
    {
        MediaTestFiles files = new();
        RepositoryRuntime? runtime = null;
        bool transferred = false;
        try
        {
            runtime = await RepositoryFactory.CreateRuntimeAsync(files.Root, peerId, options, cancellationToken).ConfigureAwait(false);
            FileTestPeer peer = new(runtime, files, clusterId, peerId, port, fresh, wrap, clusterStorage);
            transferred = true;
            return peer;
        }
        finally
        {
            using MediaTestFiles? abandonedFiles = transferred ? null
                                                               : files;
            using RepositoryRuntime? abandonedRuntime = transferred ? null
                                                                    : runtime;
        }
    }

    /// <summary>許可された作業領域です。</summary>
    public string Root
    {
        get;
    }

    /// <summary>永続保存先です。</summary>
    public IDurableRepository Repository
    {
        get;
    }

    /// <summary>実UDP参加管理です。</summary>
    public PeerCluster Cluster
    {
        get;
    }

    /// <summary>ファイル操作に対応するノードです。</summary>
    public NodeRegistry Registry
    {
        get;
    }

    /// <summary>予約と全対象補償です。</summary>
    public FileTransactionService Transactions
    {
        get;
    }

    /// <summary>元の実行IDをそのままノードへ渡します。</summary>
    /// <returns>実行文脈。</returns>
    public static NodeExecutionContext Context(RemoteExecutionRequest request) => new(request.Id, request.CausationId, request.WorkflowId, request.Revision, request.Node.Id, request.TargetPeerId, request.Node.Settings, request.Inputs, TimeProvider.System, TimeZoneInfo.Utc) { Operational = request.Operational };

    /// <summary>実タスク終了後に調停資源を解放します。</summary>
    /// <returns>試験Peerの終了。</returns>
    public async ValueTask DisposeAsync()
    {
        await ((IAsyncDisposable)Cluster).DisposeAsync().ConfigureAwait(false);
        Transactions.Dispose();
        runtime.Dispose();
        files.Dispose();
    }
}
