namespace FolderSync.Core.Tests;

public class FileFilterTests
{
    private readonly FileFilter f = new();

    [Theory]
    [InlineData("a.pdf"), InlineData("A.PDF"), InlineData("b.docx"), InlineData("c.doc"), InlineData("d.eml"), InlineData("e.msg"),
     InlineData("f.jpg"), InlineData("g.JPEG"), InlineData("h.png"), InlineData("i.tiff"), InlineData("i2.tif"), InlineData("j.heic"),
     InlineData("atto di citazione (v2).pdf"), InlineData("perizia è già pronta.docx")]
    public void IncludesSupportedTypes(string name) => Assert.True(f.ShouldInclude(name));

    [Theory]
    [InlineData(".DS_Store"), InlineData("~$contratto.docx"), InlineData("x.tmp"), InlineData("._scan.pdf"), InlineData(".~lock.atto.docx#"),
     InlineData("Thumbs.db"), InlineData("thumbs.db"), InlineData("big.pdf.crdownload"), InlineData("f.pdf.part"), InlineData("~WRL0001.tmp"),
     InlineData(".hidden.pdf"), InlineData("desktop.ini"), InlineData("notes.txt"), InlineData("noextension"), InlineData("archive.zip"),
     InlineData("x.pdf.TEMP"), InlineData("~bozza.docx")]
    public void SkipsHiddenTempAndSystemFiles(string name) => Assert.False(f.ShouldInclude(name));

    [Theory]
    [InlineData("Rossi vs Bianchi/atto.pdf", true)]
    [InlineData("Rossi/.git/x.pdf", false)]
    [InlineData("Rossi/@eaDir/x.pdf", false)]
    [InlineData("Rossi/$RECYCLE.BIN/x.pdf", false)]
    [InlineData("System Volume Information/x.pdf", false)]
    [InlineData("Rossi/#recycle/x.pdf", false)]
    [InlineData("Rossi/~$x.docx", false)]
    public void RelativePathChecksEveryComponent(string rel, bool expected) => Assert.Equal(expected, f.ShouldIncludeRelativePath(rel));

    [Fact]
    public void ClientOrMatterIsTheFirstFolderLevel()
    {
        Assert.Equal("Rossi vs Bianchi", RelativePaths.ClientOrMatter("Rossi vs Bianchi/Atti/citazione.pdf"));
        Assert.Null(RelativePaths.ClientOrMatter("loose.pdf"));
    }
}
