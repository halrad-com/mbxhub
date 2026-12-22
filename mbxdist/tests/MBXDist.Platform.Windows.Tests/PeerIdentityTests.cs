using MBXDist.Core.Verify;
namespace MBXDist.Platform.Windows.Tests;

public class PeerIdentityTests
{
    [Theory]
    [InlineData("hub", "MBXHub", "mb_MBXHub.dll")]
    [InlineData("shell", "MBXHub", "MBXHub.dll")]
    [InlineData("cast", "MBXCast", "mb_MBXCast.dll")]
    [InlineData("go", "MBXGO", "mbxgo.dll")]
    public void Role_uses_signed_original_filename(string id, string product, string original)
    {
        Assert.True(ComponentIdentity.Matches(id, product, original));
        Assert.False(ComponentIdentity.Matches(id, product, "Other.dll"));
        Assert.False(ComponentIdentity.Matches(id, "Another product", original));
    }

    private sealed class Accepted : ISignatureCheck
    {
        public SignatureResult Check(string filePath) => new(true, "ABCD");
    }

    [Fact]
    public void Pinned_signer_alone_does_not_authorize_a_different_binary()
    {
        var reader = new ComponentIdentity(new Accepted(), new PinnedThumbprintPolicy(["ABCD"]));
        Assert.Throws<InvalidDataException>(() => reader.Read("hub", typeof(PeerIdentityTests).Assembly.Location));
    }
}
