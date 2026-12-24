using MBXDist.Platform.Windows;

namespace MBXDist.Platform.Windows.Tests;

public class WindowsAuthenticodeCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbxdist-auth-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Unsigned_file_is_not_trusted_and_has_no_thumbprint()
    {
        Directory.CreateDirectory(_dir);
        var f = Path.Combine(_dir, "unsigned.bin");
        File.WriteAllBytes(f, new byte[] { 1, 2, 3, 4 });

        var result = new WindowsAuthenticodeCheck().Check(f);

        Assert.False(result.Trusted);
        Assert.Null(result.ThumbprintSha256);
    }

    // Real files through Windows' own check: the .NET runtime this test runs on carries Microsoft's signature,
    // and this test assembly carries none.
    [Fact]
    public void Real_files_are_described_as_what_Windows_finds_on_them()
    {
        var check = new WindowsAuthenticodeCheck();
        var policy = new MBXDist.Core.Verify.PinnedThumbprintPolicy(["ABCD"]);
        var runtime = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");

        var signed = check.Check(runtime);
        Assert.True(signed.Trusted);
        Assert.Equal(MBXDist.Core.Verify.SignatureState.OtherPublisher, policy.Describe(signed));
        Assert.Equal(MBXDist.Core.Verify.SignatureState.NotSigned, policy.Describe(check.Check(typeof(WindowsAuthenticodeCheckTests).Assembly.Location)));
    }

    [SignedFixtureFact]
    public void Signed_fixture_is_trusted_with_expected_thumbprint()
    {
        // Guarded: runs only when a real signed binary is provided out-of-band.
        // MBXDIST_SIGNED_THUMBPRINT must be the SHA-256 cert hash, NOT the "SHA1 hash"
        // that signtool prints — see SignatureResult.
        var fixture = Environment.GetEnvironmentVariable("MBXDIST_SIGNED_FIXTURE");
        var expected = Environment.GetEnvironmentVariable("MBXDIST_SIGNED_THUMBPRINT");
        Assert.False(string.IsNullOrEmpty(fixture));
        Assert.False(string.IsNullOrEmpty(expected));

        var result = new WindowsAuthenticodeCheck().Check(fixture);

        Assert.True(result.Trusted);
        Assert.Equal(
            new string(expected.Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant(),
            new string((result.ThumbprintSha256 ?? "").Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}

public sealed class SignedFixtureFactAttribute : FactAttribute
{
    public SignedFixtureFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MBXDIST_SIGNED_FIXTURE"))
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MBXDIST_SIGNED_THUMBPRINT")))
            Skip = "Supply a real signed fixture and its SHA-256 certificate hash to exercise signature acceptance.";
    }
}
