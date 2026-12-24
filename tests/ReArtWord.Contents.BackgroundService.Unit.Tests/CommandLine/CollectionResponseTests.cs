using System.Text.Json;
using ReArtWord.Contents.BackgroundService.CommandLine;
using Xunit;

namespace ReArtWord.Contents.BackgroundService.Unit.Tests.CommandLine;

/// <summary>管理 CLI の一覧を、コマンド名の末尾ではなく各 API の応答形式で確認します。</summary>
public sealed class CollectionResponseTests
{
    /// <summary>配列を直接返す API は、空配列と欠落・別形式の結果を区別します。</summary>
    [Theory]
    [InlineData("catalog")]
    [InlineData("cluster list")]
    [InlineData("fleet list")]
    [InlineData("resources history")]
    public void ArrayEndpointsRequireArrays(string command)
    {
        Assert.Equal(0, Classify(command, "[]"));
        Assert.Equal(5, Classify(command, "false"));
        Assert.Equal(5, Classify(command, "1"));
        Assert.Equal(5, Classify(command, "[null]"));
        Assert.Equal(5, Classify(command, """{"entries":[]}"""));
        Assert.Equal(5, Classify(command, """{"outcome":"succeeded"}"""));
        Assert.Equal(5, Classify(command, "[]", 202));
    }

    /// <summary>ページの項目が空でも取得成功ですが、項目自体がない場合は確認不能です。</summary>
    [Theory]
    [InlineData("workflow list")]
    [InlineData("workflow query")]
    [InlineData("workflow detached")]
    [InlineData("workflow detached-query")]
    [InlineData("conflict list")]
    [InlineData("conflict query")]
    [InlineData("execution list")]
    [InlineData("execution query")]
    [InlineData("snapshot list")]
    [InlineData("snapshot query")]
    public void PageEndpointsRequireEntries(string command)
    {
        Assert.Equal(0, Classify(command, """{"entries":[],"cursor":null}"""));
        Assert.Equal(5, Classify(command, "[]"));
        Assert.Equal(5, Classify(command, """{"entries":null}"""));
        Assert.Equal(5, Classify(command, """{"entries":[null]}"""));
        Assert.Equal(5, Classify(command, """{"items":[],"outcome":"succeeded"}"""));
        Assert.Equal(5, Classify(command, """{"entries":[]}""", 202));
    }

    /// <summary>実行中の一覧と安全・追跡設定の一覧は、形式や取得状態が違えば代用できません。</summary>
    [Theory]
    [InlineData("workflow running", """{"items":[],"next":null}""")]
    [InlineData("workflow running-query", """{"items":[],"next":null}""")]
    [InlineData("trace get", """{"loaded":true,"states":[]}""")]
    [InlineData("safety list", """{"loaded":true,"states":[]}""")]
    public void OtherListsRequireTheirOwnResults(string command, string success)
    {
        Assert.Equal(0, Classify(command, success));
        Assert.Equal(5, Classify(command, success, 202));
        Assert.Equal(5, Classify(command, """{"loaded":true}"""));
        Assert.Equal(5, Classify(command, """{"loaded":false,"states":[]}"""));
        Assert.Equal(5, Classify(command, """{"entries":[]}"""));
        Assert.Equal(5, Classify(command, "[]"));
    }

    /// <summary>実際の HTTP 応答と同じ JSON を判定します。</summary>
    /// <returns>CLI の終了コードです。</returns>
    private static int Classify(string command, string json, int status = 200)
        => CliResponse.Classify(command, JsonSerializer.Deserialize<JsonElement>(json), status);
}
