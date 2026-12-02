namespace QimErp.Proxy.Shared.Clients;

public sealed record DownstreamFile(byte[] Content, string ContentType, string FileName);
