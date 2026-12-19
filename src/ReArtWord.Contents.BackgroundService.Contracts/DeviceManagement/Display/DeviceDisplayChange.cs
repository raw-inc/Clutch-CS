using ReArtWord.Contents.BackgroundService.Contracts.Values;

namespace ReArtWord.Contents.BackgroundService.Contracts.DeviceManagement.Display;

/// <summary>利用者が選択したドライバー公開モードです。</summary>
/// <param name="Mode">解像度・Hzを組として変更するモードです。</param>
public sealed record DeviceDisplayChange(DeviceDisplayMode Mode)
{
    /// <summary>任意のドライバーデータや無効な画面寸法を受け付けません。</summary>
    public void Validate()
    {
        if (Mode is null || !IntegerRange.Contains(Mode.Width, 1, 32768) || !IntegerRange.Contains(Mode.Height, 1, 32768)
            || !IntegerRange.Contains(Mode.RefreshRate, 2, 2000) || !IntegerRange.Contains(Mode.BitsPerPixel, 8, 64) || 3 < Mode.Flags)
        {
            throw new ArgumentException("Device.InvalidDisplayMode");
        }
    }
}
