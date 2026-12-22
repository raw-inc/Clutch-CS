using System.Text.Json;
using ReArtWord.Contents.BackgroundService.Contracts.Execution;
using ReArtWord.Contents.BackgroundService.Contracts.Nodes;
using ReArtWord.Contents.BackgroundService.Contracts.Serialization;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Documents;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.History;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Json;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Receipts;
using ReArtWord.Contents.BackgroundService.Infrastructure.Persistence.Sqlite;
using ReArtWord.Contents.BackgroundService.Unit.Tests.Media;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence;

/// <summary>圧縮した中間版が通常の同期でも親版の照合に使われることを確認します。</summary>
public sealed class JsonAncestryTests
{
    private const string Scope = "state:cluster";
    private const string Key = "cue";

    /// <summary>二つの中間版が圧縮された後に、古い値だけを再び受け取ります。</summary>
    /// <returns>現在値を戻さず、照合に使った履歴を通常領域に書き戻さないことの確認です。</returns>
    [Fact]
    public async Task ReimportingAnAncestorAfterRestartKeepsTheCurrentValueAsync()
    {
        using MediaTestFiles files = new();
        string path = Path.Combine(files.Root, "state.json");
        JsonFileRepository store = new(path);
        using HistoryArchiveService archive = new(store);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await archive.MaintainAsync(new(), new(7, 30), now);
        DurableReceipt first = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, null, NodeValue.FromObject(0))]);
        DurableEntry current = Assert.Single(first.Entries);
        for (int index = 1; index <= 3; index++)
        {
            DurableReceipt result = await store.ApplyBatchAsync(Guid.NewGuid(), [new(Scope, Key, current.Version, NodeValue.FromObject(index))]);
            Assert.Equal(EOutcome.Succeeded, result.Outcome);
            current = Assert.Single(result.Entries);
        }
        await archive.MaintainAsync(new(), new(7, 30), now);
        await archive.MaintainAsync(new(), new(7, 30), now.AddDays(9));
        RepositoryDocument before = RepositoryCodec.Decode(await File.ReadAllBytesAsync(path));
        Assert.Empty(before.Receipts);
        Assert.Equal(4, before.History!.Archives.Values.Count(record => record.Kind is "receipt"));

        JsonFileRepository reopened = new(path);
        Assert.True(await reopened.ImportAsync(new(first.Entries, [first])));
        Assert.Empty(await reopened.GetConflictsAsync(Scope));
        Assert.Equal(ContractJson.Hash(current), ContractJson.Hash(await reopened.ReadAsync(Scope, Key)));
        RepositoryDocument after = RepositoryCodec.Decode(await File.ReadAllBytesAsync(path));
        Assert.Empty(after.Receipts);
        Assert.Equal(ContractJson.Hash(before.History.Archives), ContractJson.Hash(after.History!.Archives));
    }

    /// <summary>同じ操作内でも、別のキーや保存範囲から親子関係を借りません。</summary>
    [Theory]
    [InlineData("other", Key)]
    [InlineData(Scope, "other")]
    [InlineData(Scope, Key)]
    public void FollowsOnlyTheRequestedEntry(string scope, string key)
    {
        string root = Guid.NewGuid().ToString("N");
        Guid middle = Guid.NewGuid();
        DurableEntry parent = new(Scope, Key, root, NodeValue.FromObject(1));
        DurableEntry next = new(Scope, Key, Guid.NewGuid().ToString("N"), null, middle.ToString("N"));
        RepositoryDocument document = new() { History = new() };
        Archive(document, new(middle, "middle", EOutcome.Succeeded, [new(scope, key, middle.ToString("N"), null, root)]));
        Archive(document, new(Guid.Parse(root), "first", EOutcome.Succeeded, [parent]));
        Assert.Equal(scope is Scope && key is Key, RepositoryMerge.IsAncestor(document, parent, next));
        Assert.False(RepositoryMerge.IsAncestor(document, parent with { Value = NodeValue.FromObject(2) }, next));
    }

    /// <summary>無関係な圧縮履歴を展開せず、必要な中間版が壊れているときは照合を中止します。</summary>
    [Fact]
    public void DoesNotUseMissingOrCorruptProof()
    {
        Guid id = Guid.NewGuid();
        DurableEntry parent = new(Scope, Key, Guid.NewGuid().ToString("N"), NodeValue.FromObject(1));
        DurableEntry next = new(Scope, Key, Guid.NewGuid().ToString("N"), null, id.ToString("N"));
        RepositoryDocument document = new() { History = new() };
        document.Receipts.Add(Guid.Parse(parent.Version), new(Guid.Parse(parent.Version), "parent", EOutcome.Succeeded, [parent]));
        Assert.False(RepositoryMerge.IsAncestor(document, parent, next));
        string address = Archive(document, new(id, "middle", EOutcome.Succeeded, [new(Scope, Key, id.ToString("N"), null, parent.Version)]));
        document.History.Archives[address].Data[0] ^= 1;
        Assert.True(RepositoryMerge.IsAncestor(document, parent, next with { ParentVersion = parent.Version }));
        Assert.Throws<InvalidDataException>(() => RepositoryMerge.IsAncestor(document, parent, next));
    }

    /// <summary>外側の文書とは別に、実際の圧縮と内容検査を通す試験用の履歴です。</summary>
    /// <returns>圧縮した操作結果を参照するキーです。</returns>
    private static string Archive(RepositoryDocument document, DurableReceipt receipt)
    {
        string key = receipt.OperationId.ToString("N");
        string body = JsonSerializer.Serialize(receipt);
        (byte[] data, int length, string hash) = HistoryBlockCodec.Encode([new("receipt", key, "shared", body, SqlitePayload.Hash(body))]);
        string address = JsonHistoryAccess.Address("receipt", key);
        document.History!.Archives.Add(address, new("receipt", key, "shared", data, length, hash));
        return address;
    }
}
