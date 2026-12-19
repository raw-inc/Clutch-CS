namespace ReArtWord.Contents.BackgroundService.SignalCapture.Protocol;

/// <summary>バックエンド単位の利用可否。</summary>
internal readonly record struct BackendError(string Backend, string Message);
