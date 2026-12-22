using System.Diagnostics;
using System.Security.Cryptography;
using MBXDist.Core.Model;
using MBXDist.Core.Verify;
using MBXDist.Core.Versioning;
namespace MBXDist.Platform.Windows;

/// <summary>Read resource metadata without loading or executing the proposed program.</summary>
public sealed class ComponentIdentity(ISignatureCheck signature, PinnedThumbprintPolicy pins)
{
    public static bool Matches(string id, string? product, string? original)
        => (id, product, original) is ("hub", "MBXHub", "mb_MBXHub.dll")
            or ("shell", "MBXHub", "MBXHub.dll") or ("cast", "MBXCast", "mb_MBXCast.dll")
            or ("go", "MBXGO", "mbxgo.dll");

    public SourceComponent Read(string id, string path)
    {
        string name = SourceComponent.FileNameFor(id);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{name} is a link.");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!pins.IsAcceptable(signature.Check(path)))
            throw new InvalidDataException($"{name} does not have a trusted HALRAD signature.");
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!Matches(id, v.ProductName, v.OriginalFilename) || string.IsNullOrWhiteSpace(v.ProductVersion))
            throw new InvalidDataException($"{name} has an unexpected product, original filename or build stamp.");
        var version = $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}";
        PackageVersion.Parse(version);
        return new SourceComponent(id, version, v.ProductVersion, handle.Length,
            Convert.ToHexStringLower(SHA256.HashData(handle)));
    }
}
