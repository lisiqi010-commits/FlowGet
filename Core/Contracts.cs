namespace FlowGet.Core;

public sealed record TransferRequest(string Url, string PartPath, int Connections)
{
    internal Uri? SourcePage { get; init; }
}
public sealed record TransferProgress(long Bytes, long? Total, int Connections, bool Resumable);
public sealed record TransferResult(string SuggestedName, long Bytes);
