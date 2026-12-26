using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.Json;

namespace MBXDist.App;

internal static class PublisherSignature
{
    internal static void Verify(JsonElement payload, JsonElement signature, string name)
    {
        // The signature covers the original UTF-8 JSON, including its punctuation
        // and escapes. Never reconstruct a signed payload from parsed values.
        if (signature.ValueKind != JsonValueKind.String || !signature.TryGetBytesFromBase64(out var encoded))
            throw new InvalidDataException($"Invalid {name} signature.");
        var envelope = new SignedCms();
        envelope.Decode(encoded);
        if (envelope.ContentInfo.Content.Length != 0 || envelope.ContentInfo.ContentType.Value != "1.2.840.113549.1.7.1")
            throw new InvalidDataException($"Expected a detached {name} signature.");

        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(payload.GetRawText())), detached: true);
        cms.Decode(encoded);
        if (cms.SignerInfos.Count != 1 || cms.SignerInfos[0].DigestAlgorithm.Value != "2.16.840.1.101.3.4.2.1"
            || cms.SignerInfos[0].Certificate is not { } certificate
            || !AppInfo.PinnedThumbprints.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256),
                StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"The {name} must be signed by a trusted publisher using SHA-256.");
        // The pinned signing certificate is the trust anchor, including during offline recovery.
        cms.CheckSignature(verifySignatureOnly: true);
    }
}
