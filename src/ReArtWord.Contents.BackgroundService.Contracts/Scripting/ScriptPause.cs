namespace ReArtWord.Contents.BackgroundService.Contracts.Scripting;

/// <summary>子プロセスから取り出した一つの停止位置です。</summary>
/// <param name="Sequence">一時停止するごとに増える番号です。</param>
/// <param name="File">仮想パスです。</param>
/// <param name="Line">先頭を 1 とした行番号です。</param>
/// <param name="Variables">上限を設けたローカル変数の表示値です。</param>
/// <param name="Stack">コード定義内の呼び出し元です。</param>
public sealed record ScriptPause(int Sequence, string File, int Line, IReadOnlyDictionary<string, string> Variables, IReadOnlyList<string> Stack);
