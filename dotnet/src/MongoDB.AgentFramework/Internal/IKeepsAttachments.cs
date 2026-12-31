namespace MongoDB.AgentFramework.Internal;

/// <summary>A component that may keep files, which the clean-up at startup then goes through.</summary>
internal interface IKeepsAttachments
{
    bool KeepsAttachments { get; }

    Task<long> DeleteUnreferencedAttachmentsAsync(TimeSpan? olderThan, CancellationToken cancellationToken);
}
