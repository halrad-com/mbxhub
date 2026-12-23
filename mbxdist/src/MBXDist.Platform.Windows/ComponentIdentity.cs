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

    // Strict sources accept an unsigned file only with a reviewed digest here. A DiffyCat build signed by HALRAD needs none.
    // Never trust a digest supplied by the source.
    private static string[] ApprovedDigests(string id) => id switch
    {
        "diffycat" => [
            "A8D570B8D6B90F541FB0308031B8C37741B4568D4E3E14E7E04F0E89C80F92E5",
            "34903F4FC47658FDE9108E07BF0FEE98C6A04154A97EA5A2FE49E5EC1833DC46",
            "25478BC0CA4181C109160D91C14F970364D60D518D4D371CB35F2AD6E02D70C1"],
        "essentia" => ["35B833C8958E4CFE6DCC1C71ED42ED5DCBDFE90E5B04826FF69A4CBDAA71B10D"],
        "ffmpeg" => ["3AB4A9C404504EBFF6662D6A48661DB952F88EE7FB7D5949A711CAD7A763B2CF"],
        "ffprobe" => ["FF181A5B52664AAE7A9F673C3A718440706B33511E8A3E38064FF4F21F1A7BED"],
        "fpcalc" => ["1FFF0E00387AE96EB461F9913511E3ADFD4F634CF80C67C761FC88F69027251E"],
        _ => []
    };

    private static bool IsToolFile(string path, string name)
    {
        string file = Path.GetFileName(path);
        if (file.Equals(name, StringComparison.OrdinalIgnoreCase)
            || file.Equals(name + ".pending", StringComparison.OrdinalIgnoreCase)) return true;

        // The installer verifies a private <filename>.<guid>.tmp before placement.
        return file.Length == name.Length + 1 + 32 + 4
            && file.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)
            && file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(file.AsSpan(name.Length + 1, 32), "N", out _);
    }

    /// <summary>Read a file that will be installed. HALRAD programs must be signed. DiffyCat and the TrueDat
    /// helpers are taken from the source as they are, unless strict requires an approved build.</summary>
    public SourceComponent Read(string id, string path, bool strict = false)
        => ReadFile(id, path, mustTrust: strict || InstallManifest.Default.IsSigned(id));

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
        if (mustTrust)
        {
            bool approved = IsToolFile(path, name) && ApprovedDigests(id).Contains(hash, StringComparer.OrdinalIgnoreCase);
            if (!approved && (SourceComponent.HelperIds.Contains(id) || !pins.IsAcceptable(signature.Check(path))))
                throw new InvalidDataException($"{name} is not signed by HALRAD and is not an approved build.");
        }
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!SourceComponent.HelperIds.Contains(id)
            && (!Matches(id, v.ProductName, v.OriginalFilename) || string.IsNullOrWhiteSpace(v.ProductVersion)))
            throw new InvalidDataException($"{name} has an unexpected product, original filename or build stamp.");
        var version = $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}";
        PackageVersion.Parse(version);
        return new SourceComponent(id, version, SourceComponent.ProductVersionFor(id, v.ProductVersion, hash), handle.Length, hash);
    }
}
