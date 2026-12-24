namespace MBXDist.Core.Verify;

/// <summary>What the signature check found on a file.</summary>
public enum SignatureState
{
    /// <summary>The file carries no signature.</summary>
    NotSigned,
    /// <summary>Windows accepts the signature and the signer is a pinned HALRAD certificate.</summary>
    Halrad,
    /// <summary>Windows accepts the signature and the signer is someone else.</summary>
    OtherPublisher,
    /// <summary>A signature is present and Windows does not accept it.</summary>
    NotValid
}
