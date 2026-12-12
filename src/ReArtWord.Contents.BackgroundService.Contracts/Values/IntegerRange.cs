namespace ReArtWord.Contents.BackgroundService.Contracts.Values;

/// <summary>設定値や通信で受け取った整数の範囲を検証します。</summary>
public static class IntegerRange
{
    /// <summary>件数など取得時点で変わり得る値は、一度の読み取りで上下限を判定します。</summary>
    /// <returns>両端を含む指定範囲に値が収まる場合はtrueです。</returns>
    public static bool Contains(long value, long minimum, long maximum) => minimum <= value && value <= maximum;
}
