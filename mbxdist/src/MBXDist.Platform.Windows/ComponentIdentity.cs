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

    // These internal tool builds are unsigned. A replacement needs a reviewed
    // digest in the receiver. Never trust a digest supplied by the source here.
    private static string? ApprovedDigest(string id) => id switch
    {
        "diffycat" => SourceComponent.DiffyCatSha256,
        "essentia" => "35B833C8958E4CFE6DCC1C71ED42ED5DCBDFE90E5B04826FF69A4CBDAA71B10D",
        "ffmpeg" => "3AB4A9C404504EBFF6662D6A48661DB952F88EE7FB7D5949A711CAD7A763B2CF",
        "ffprobe" => "FF181A5B52664AAE7A9F673C3A718440706B33511E8A3E38064FF4F21F1A7BED",
        "fpcalc" => "1FFF0E00387AE96EB461F9913511E3ADFD4F634CF80C67C761FC88F69027251E",
        _ => null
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

    public SourceComponent Read(string id, string path)
    {
        string name = SourceComponent.FileNameFor(id);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{name} is a link.");
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (handle.Length is <= 0 or > SourceComponent.MaxBytes)
            throw new InvalidDataException($"Invalid size for {name}.");
        var approved = ApprovedDigest(id);
        if (approved is null && !pins.IsAcceptable(signature.Check(path)))
            throw new InvalidDataException($"{name} does not have a trusted HALRAD signature.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(handle));
        if (id == "diffycat" && hash == SourceComponent.BundledDiffyCatSha256) approved = SourceComponent.BundledDiffyCatSha256;
        if (approved is not null && (!IsToolFile(path, name) || !approved.Equals(hash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"{name} does not match the approved filename and SHA-256 digest.");
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!SourceComponent.HelperIds.Contains(id)
            && (!Matches(id, v.ProductName, v.OriginalFilename) || string.IsNullOrWhiteSpace(v.ProductVersion)))
            throw new InvalidDataException($"{name} has an unexpected product, original filename or build stamp.");
        var version = $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}";
        PackageVersion.Parse(version);
        return new SourceComponent(id, version, SourceComponent.ProductVersionFor(id, v.ProductVersion, hash), handle.Length, hash);
    }
}
