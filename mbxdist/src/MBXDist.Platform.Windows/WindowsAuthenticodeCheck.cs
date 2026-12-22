using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MBXDist.Core.Verify;

namespace MBXDist.Platform.Windows;

/// <summary>Authenticode signature check via WinVerifyTrust + signer-thumbprint extraction. Windows only.</summary>
public sealed class WindowsAuthenticodeCheck : ISignatureCheck
{
    // WINTRUST_ACTION_GENERIC_VERIFY_V2
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;

    public SignatureResult Check(string filePath)
    {
        var file = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, pFile, false);
            try { return Verify(pFile); }
            finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile); }
        }
        finally { Marshal.FreeHGlobal(pFile); }
    }

    private static SignatureResult Verify(IntPtr pFile)
    {
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = WTD_CHOICE_FILE,
            pFile = pFile,
            dwStateAction = WTD_STATEACTION_VERIFY
        };
        int result = WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
        try
        {
            // The signer can still be available for diagnostics when Windows rejects the signature.
            return new SignatureResult(result == 0, TryGetSha256Thumbprint(data.hWVTStateData));
        }
        finally
        {
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
        }
    }

    private static string? TryGetSha256Thumbprint(IntPtr state)
    {
        // These pointers belong to the open trust state. Select the primary signer and its leaf
        // certificate so the pin identifies the signer Windows evaluated, never a timestamp signer.
        if (state == IntPtr.Zero) return null;
        var provider = WTHelperProvDataFromStateData(state);
        if (provider == IntPtr.Zero) return null;
        var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero) return null;
        var leaf = WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == IntPtr.Zero) return null;
        var entry = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT_PREFIX>(leaf);
        if (entry.cbStruct < Marshal.SizeOf<CRYPT_PROVIDER_CERT_PREFIX>() || entry.pCert == IntPtr.Zero) return null;
        var context = Marshal.PtrToStructure<CERT_CONTEXT_PREFIX>(entry.pCert);
        if (context.pbCertEncoded == IntPtr.Zero || context.cbCertEncoded is 0 or > int.MaxValue) return null;

        var encoded = new byte[(int)context.cbCertEncoded];
        Marshal.Copy(context.pbCertEncoded, encoded, 0, encoded.Length);
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(encoded);
            return cert.GetCertHashString(HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return null; // The pin policy rejects a missing thumbprint.
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, in Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certIndex);

    // Only the leading fields of these read-only Windows SDK structures are needed.
    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT_PREFIX
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CONTEXT_PREFIX
    {
        public uint dwCertEncodingType;
        public IntPtr pbCertEncoded;
        public uint cbCertEncoded;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
