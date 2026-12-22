using MBXDist.Core.Diff;
using MBXDist.Core.Model;
namespace MBXDist.Core.Tests;

public class BuildComparisonTests
{
    private static SourceComponent FileAt(string stamp, char hash = 'a', string version = "0.5.5.5")
        => new("hub", version, stamp, 10, new string(hash, 64));

    [Fact]
    public void Compares_signed_build_identity_and_never_orders_commit_names()
    {
        var local = FileAt("0.5.5.5-EV5+src-b.build-FF");
        Assert.Equal(BuildChange.Identical, BuildComparison.Compare(local, local));
        Assert.Equal(BuildChange.Absent, BuildComparison.Compare(null, local));
        Assert.Equal(BuildChange.Unavailable, BuildComparison.Compare(local, null));
        Assert.Equal(BuildChange.Conflict, BuildComparison.Compare(local, local with { Sha256 = new string('b', 64) }));
        Assert.Equal(BuildChange.Newer, BuildComparison.Compare(local, FileAt("0.5.5.5-EV4+src-a.build-100", 'b')));
        Assert.Equal(BuildChange.Newer, BuildComparison.Compare(local, FileAt("0.5.5.5+build-100", 'b')));
        Assert.Equal(BuildChange.Older, BuildComparison.Compare(local, FileAt("0.5.5.5-EV6+src-x.build-F", 'b')));
        Assert.Equal(BuildChange.Different, BuildComparison.Compare(local, FileAt("0.5.5.5+commit", 'b')));
        Assert.Equal(BuildChange.Newer, BuildComparison.Compare(local, FileAt("0.5.5.10", 'b', "0.5.5.10")));
    }
}
