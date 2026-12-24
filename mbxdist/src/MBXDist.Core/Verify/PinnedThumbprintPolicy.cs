namespace MBXDist.Core.Verify;

/// <summary>Accepts a signature only if it is trusted AND the signer thumbprint matches one pinned in the client.
/// Thumbprints are normalized (hex digits only, uppercased) so formatting differences do not matter.</summary>
public sealed class PinnedThumbprintPolicy
{
    private readonly HashSet<string> _pinned;

    public PinnedThumbprintPolicy(IEnumerable<string> pinnedThumbprints)
        => _pinned = new HashSet<string>(pinnedThumbprints.Select(Normalize), StringComparer.Ordinal);

    /// <summary>Accepts when the signature is trusted AND the signer's SHA-256 cert hash matches a
    /// pinned value. Pinned values are SHA-256 — a SHA-1 thumbprint (what signtool prints) will never
    /// match, by design.</summary>
    public bool IsAcceptable(SignatureResult result)
    {
        if (!result.Trusted || string.IsNullOrEmpty(result.ThumbprintSha256)) return false;
        return _pinned.Contains(Normalize(result.ThumbprintSha256));
    }

    /// <summary>Say what a signature is, without accepting or refusing the file. A file with no signer
    /// certificate counts as not signed.</summary>
    public SignatureState Describe(SignatureResult result)
    {
        if (string.IsNullOrEmpty(result.ThumbprintSha256)) return SignatureState.NotSigned;
        if (!result.Trusted) return SignatureState.NotValid;
        return IsAcceptable(result) ? SignatureState.Halrad : SignatureState.OtherPublisher;
    }

    private static string Normalize(string t)
        => new string(t.Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
}
