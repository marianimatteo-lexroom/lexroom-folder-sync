namespace FolderSync.Core.Tests;

public class Sha256Tests
{
    [Fact]
    public void KnownVectors()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Sha256Hasher.Hex(Array.Empty<byte>()));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Sha256Hasher.Hex("abc"u8.ToArray()));
        Assert.Equal("cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", Sha256Hasher.Hex(new string('a', 1_000_000).Select(c => (byte)c).ToArray()));
    }

    [Fact]
    public void HashesAFileThroughTheFileSystemAbstraction()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "abc");
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Sha256Hasher.HexOfFile(rig.Fs, path));
    }
}
