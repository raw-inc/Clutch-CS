namespace ReArtWord.Contents.BackgroundService.ManagementTransport.Datagrams;

/// <summary>同じ NIC の接続先と、Windows が判定した Public / Private / Domain の区分です。</summary>
internal readonly record struct NetworkProfile(Guid NetworkId, int Category);
