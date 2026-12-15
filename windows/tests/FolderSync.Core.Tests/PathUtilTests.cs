namespace FolderSync.Core.Tests;

public class PathUtilTests
{
    [Theory]
    [InlineData(@"\\server\share\Clienti\Rossi\a.pdf", @"\\server\share\Clienti", "Rossi/a.pdf")]
    [InlineData(@"Z:\Clienti\a.pdf", @"Z:\", "Clienti/a.pdf")]
    [InlineData(@"C:\Studio\Clienti\x\y.pdf", @"C:\Studio\Clienti", "x/y.pdf")]
    [InlineData("/data/Clienti/a.pdf", "/data/Clienti/", "a.pdf")]
    public void RelativePathsUseForwardSlashes(string absolute, string root, string expected) =>
        Assert.Equal(expected, PathUtil.RelativeTo(root, absolute));

    [Theory]
    [InlineData(@"\\server\share\Clienti-bis\a.pdf", @"\\server\share\Clienti")]
    [InlineData(@"\\server\share\Clienti", @"\\server\share\Clienti")]
    [InlineData(@"\\server\share2\a.pdf", @"\\server\share")]
    public void PathsOutsideTheRootAreRejected(string absolute, string root) => Assert.Null(PathUtil.RelativeTo(root, absolute));

    [Theory]
    [InlineData(@"\\server\share\Clienti", "Clienti")]
    [InlineData(@"\\server\share", "share")]
    [InlineData(@"D:\", "D:")]
    [InlineData(@"C:\Studio\Clienti\", "Clienti")]
    public void RootNameIsTheLastSegment(string path, string expected) => Assert.Equal(expected, PathUtil.RootName(path));

    [Fact]
    public void IsSameOrInsideIsAnExactFolderMatch()
    {
        Assert.True(PathUtil.IsSameOrInside("/tmp/x/state/db.sqlite", "/tmp/x"));
        Assert.True(PathUtil.IsSameOrInside("/tmp/x", "/tmp/x/"));
        Assert.False(PathUtil.IsSameOrInside("/tmp/xy/db.sqlite", "/tmp/x"));
        Assert.False(PathUtil.IsSameOrInside("/tmp/x", "/tmp/x/state"));
    }

    [Fact]
    public void RootIdIsStableAndDistinct()
    {
        Assert.Equal(PathUtil.RootId("/a/b"), PathUtil.RootId("/a/b/"));
        Assert.NotEqual(PathUtil.RootId("/a/b"), PathUtil.RootId("/a/c"));
    }

    [Fact]
    public void DriveRootKeepsItsSeparator() => Assert.Equal(@"D:\", PathUtil.ToRoot(@"D:\").Path);
}
