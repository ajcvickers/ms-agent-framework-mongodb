namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Which failed direct saves a provider still keeps the ids of, so that a retry does not store a message twice. A save that
/// is never retried would otherwise stay for as long as the provider lives. Saves through an agent keep theirs in the
/// session instead. Not thread-safe: the provider's retry lock guards it.
/// </summary>
internal sealed class AbandonedSaves
{
    /// <summary>How many different failed batches are kept.</summary>
    public const int Max = 1000;

    // Oldest first.
    private readonly List<string> _fingerprints = [];

    /// <summary>Records a failure as the most recent one. Returns the batch to forget, when there are too many.</summary>
    public string? Add(string fingerprint)
    {
        _fingerprints.Remove(fingerprint);
        _fingerprints.Add(fingerprint);
        if (_fingerprints.Count <= Max)
        {
            return null;
        }

        string oldest = _fingerprints[0];
        _fingerprints.RemoveAt(0);
        return oldest;
    }

    /// <summary>Forgets a batch that has been stored.</summary>
    public void Remove(string fingerprint) => _fingerprints.Remove(fingerprint);
}
