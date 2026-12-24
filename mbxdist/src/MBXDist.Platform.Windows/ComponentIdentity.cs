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

    // What a file's signature has to be before the file is read any further.
    private enum Rule { Any, ValidIfPresent, Required }

    // A third-party file is not signed by HALRAD, so no rule applies to its signature, strict or not.
    private static Rule RuleFor(string id, bool folder, bool strict) =>
        !InstallManifest.Default.IsSigned(id) ? Rule.Any : folder && !strict ? Rule.ValidIfPresent : Rule.Required;

    /// <summary>Read a file offered by a folder or by another PC, and say what its signature is. A file HALRAD
    /// signs must carry that signature when it comes from another PC, or from a folder under strict. From a
    /// folder without strict it may be unsigned, but a signature that is present must be HALRAD's and valid.
    /// A third-party file is taken whatever its signature.</summary>
    public (SourceComponent File, SignatureState Signature) ReadOffered(string id, string path, bool folder, bool strict)
    {
        var file = ReadFile(id, path, RuleFor(id, folder, strict), describe: true, out var found);
        return (file, found!.Value);
    }

    /// <summary>Read a file that arrived from another PC. HALRAD programs must be signed.</summary>
    public SourceComponent Read(string id, string path)
        => ReadFile(id, path, RuleFor(id, folder: false, strict: false), describe: false, out _);

    /// <summary>Read a file from the user's own folder. It does not need a signature, but one that is present
    /// on a HALRAD program must be valid.</summary>
    public SourceComponent ReadFromFolder(string id, string path)
        => ReadFile(id, path, RuleFor(id, folder: true, strict: false), describe: false, out _);

    /// <summary>Read a file already on disk, to compare or replace it. An old copy does not need to be trusted.</summary>
    public SourceComponent ReadInstalled(string id, string path) => ReadFile(id, path, Rule.Any, describe: false, out _);

    private SourceComponent ReadFile(string id, string path, Rule rule, bool describe, out SignatureState? found)
    {
        string name = SourceComponent.FileNameFor(id);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{name} is a link.");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (handle.Length is <= 0 or > SourceComponent.MaxBytes)
            throw new InvalidDataException($"Invalid size for {name}.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(handle));
        // The signature is only read when a rule or the review needs it. Reading it hashes the file again.
        found = rule != Rule.Any || describe ? pins.Describe(signature.Check(path)) : null;
        if (rule == Rule.Required && found != SignatureState.Halrad)
            throw new InvalidDataException($"{name} is not signed by HALRAD.");
        if (rule == Rule.ValidIfPresent && found is SignatureState.OtherPublisher or SignatureState.NotValid)
            throw new InvalidDataException($"{name} has a signature that is not valid.");
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!SourceComponent.HelperIds.Contains(id)
            && (!Matches(id, v.ProductName, v.OriginalFilename) || string.IsNullOrWhiteSpace(v.ProductVersion)))
            throw new InvalidDataException($"{name} has an unexpected product, original filename or build stamp.");
        var version = $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}";
        PackageVersion.Parse(version);
        return new SourceComponent(id, version, SourceComponent.ProductVersionFor(id, v.ProductVersion, hash), handle.Length, hash);
    }
}
