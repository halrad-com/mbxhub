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
            or ("go", "MBXGO", "mbxgo.dll") or ("truedat", "truedat", "truedat.exe")
            or ("diffycat", "diffycat", "diffycat.dll");

    /// <summary>Read a file that arrives from another PC. HALRAD programs must be signed. Strict requires it of every file.</summary>
    public SourceComponent Read(string id, string path, bool strict = false)
        => ReadFile(id, path, mustTrust: strict || InstallManifest.Default.IsSigned(id));

    /// <summary>Read a file from the user's own folder. It does not need a signature, but one that is present
    /// on a HALRAD program must be valid.</summary>
    public SourceComponent ReadFromFolder(string id, string path)
    {
        if (InstallManifest.Default.IsSigned(id) && signature.Check(path) is { ThumbprintSha256: not null } found && !pins.IsAcceptable(found))
            throw new InvalidDataException($"{SourceComponent.FileNameFor(id)} has a signature that is not valid.");
        return ReadFile(id, path, mustTrust: false);
    }

    /// <summary>Read a file already on disk, to compare or replace it. An old copy does not need to be trusted.</summary>
    public SourceComponent ReadInstalled(string id, string path) => ReadFile(id, path, mustTrust: false);

    private SourceComponent ReadFile(string id, string path, bool mustTrust)
    {
        string name = SourceComponent.FileNameFor(id);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{name} is a link.");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (handle.Length is <= 0 or > SourceComponent.MaxBytes)
            throw new InvalidDataException($"Invalid size for {name}.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(handle));
        if (mustTrust && !pins.IsAcceptable(signature.Check(path)))
            throw new InvalidDataException($"{name} is not signed by HALRAD.");
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!SourceComponent.HelperIds.Contains(id)
            && (!Matches(id, v.ProductName, v.OriginalFilename) || string.IsNullOrWhiteSpace(v.ProductVersion)))
            throw new InvalidDataException($"{name} has an unexpected product, original filename or build stamp.");
        var version = $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}";
        PackageVersion.Parse(version);
        return new SourceComponent(id, version, SourceComponent.ProductVersionFor(id, v.ProductVersion, hash), handle.Length, hash);
    }
}
