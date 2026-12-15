using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace FolderSync.Core.Tests;

public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, (int Status, string Body)> respond;
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = new();

    public StubHandler(int status, string body) : this(_ => (status, body)) { }
    public StubHandler(Func<HttpRequestMessage, (int, string)> respond) => this.respond = respond;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? "" : Encoding.UTF8.GetString(await request.Content.ReadAsByteArrayAsync(cancellationToken));
        lock (Requests) Requests.Add((request, body));
        var (status, text) = respond(request);
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}

public class UploaderTests
{
    private const string Token = "placeholder-token-123";

    // Size and mtime come from the real file, as the engine takes them from its record: the uploader re-checks them.
    private static UploadRequest Request(string abs, string rel = "Rossi vs Bianchi/Atti/citazione.pdf", string content = "contenuto") => new(
        abs, "Clienti", rel, RelativePaths.ClientOrMatter(rel), Sha256Hasher.Hex(Encoding.UTF8.GetBytes(content)), new FileInfo(abs).Length,
        File.GetLastWriteTimeUtc(abs).Ticks, rel[(rel.LastIndexOf('/') + 1)..]);

    private static string Field(string body, string name)
    {
        var m = Regex.Match(body, "name=\"" + name + "\"\r\n\r\n(.*?)\r\n--");
        Assert.True(m.Success, "missing field " + name);
        return m.Groups[1].Value;
    }

    [Fact]
    public async Task PostsMultipartWithBearerIdempotencyKeyAndFolderMetadata()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("citazione.pdf", "contenuto");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 3, 4, 5, 6, 7, 890, DateTimeKind.Utc));
        var handler = new StubHandler(201, """{"status":"created","id":"abc"}""");
        var up = new HttpUploader(() => "https://api.example.com/", () => Token, rig.Fs, handler);
        var req = Request(path);

        Assert.Equal(UploadOutcome.Created, await up.UploadAsync(req, default));

        var (http, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, http.Method);
        Assert.Equal("https://api.example.com/v1/ingest", http.RequestUri!.ToString());
        Assert.Equal("Bearer " + Token, http.Headers.Authorization!.ToString());
        Assert.Equal(req.Sha256, http.Headers.GetValues("Idempotency-Key").Single());
        Assert.StartsWith("multipart/form-data; boundary=", http.Content!.Headers.ContentType!.ToString());
        Assert.Equal("Rossi vs Bianchi/Atti/citazione.pdf", Field(body, "relative_path"));
        Assert.Equal("Clienti", Field(body, "root_folder"));
        Assert.Equal("Rossi vs Bianchi", Field(body, "client_or_matter"));
        Assert.Equal(req.Sha256, Field(body, "sha256"));
        Assert.Equal("9", Field(body, "size"));
        Assert.Equal("2026-03-04T05:06:07.890Z", Field(body, "mtime"));
        Assert.Equal("citazione.pdf", Field(body, "original_filename"));
        Assert.Contains("name=\"file\"; filename=\"citazione.pdf\"\r\nContent-Type: application/pdf\r\n\r\ncontenuto\r\n", body);
    }

    [Fact]
    public async Task OmitsClientOrMatterForFilesInTheRootAndKeepsUnicodeNames()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("perizia è pronta.pdf", "contenuto");
        var handler = new StubHandler(200, """{"status":"duplicate","id":"abc"}""");
        var up = new HttpUploader(() => "https://api.example.com", () => Token, rig.Fs, handler);
        var outcome = await up.UploadAsync(Request(path, "perizia è pronta.pdf"), default);
        Assert.Equal(UploadOutcome.Duplicate, outcome);
        var body = handler.Requests.Single().Body;
        Assert.DoesNotContain("client_or_matter", body);
        Assert.Contains("filename=\"perizia è pronta.pdf\"", body);
    }

    [Theory]
    [InlineData(401, UploadErrorKind.Unauthorized)]
    [InlineData(403, UploadErrorKind.Unauthorized)]
    [InlineData(408, UploadErrorKind.Transient)]
    [InlineData(425, UploadErrorKind.Transient)]
    [InlineData(429, UploadErrorKind.Transient)]
    [InlineData(500, UploadErrorKind.Transient)]
    [InlineData(503, UploadErrorKind.Transient)]
    [InlineData(400, UploadErrorKind.Permanent)]
    [InlineData(413, UploadErrorKind.Permanent)]
    [InlineData(422, UploadErrorKind.Permanent)]
    public void ClassifiesStatusCodes(int status, UploadErrorKind kind)
    {
        var e = Assert.Throws<UploadException>(() => HttpUploader.Interpret(status, "nope"));
        Assert.Equal(kind, e.Kind);
    }

    [Fact]
    public void SuccessStatusesMapToCreatedOrDuplicate()
    {
        Assert.Equal(UploadOutcome.Created, HttpUploader.Interpret(201, """{"status":"created","id":"x"}"""));
        Assert.Equal(UploadOutcome.Duplicate, HttpUploader.Interpret(200, """{"status":"duplicate","id":"x"}"""));
        Assert.Equal(UploadOutcome.Created, HttpUploader.Interpret(200, "not json"));
    }

    [Fact]
    public async Task ARejectedTokenIsReportedWithoutLeakingIt()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var handler = new StubHandler(401, """{"detail":"invalid or missing bearer token"}""");
        var up = new HttpUploader(() => "https://api.example.com", () => Token, rig.Fs, handler);
        var e = await Assert.ThrowsAsync<UploadException>(() => up.UploadAsync(Request(path, "a.pdf"), default));
        Assert.Equal(UploadErrorKind.Unauthorized, e.Kind);
        Assert.DoesNotContain(Token, e.Message);
    }

    [Fact]
    public async Task NetworkFailuresAreTransientAndDoNotLeakTheToken()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var handler = new StubHandler(_ => throw new HttpRequestException("connection refused"));
        var up = new HttpUploader(() => "https://api.example.com", () => Token, rig.Fs, handler);
        var e = await Assert.ThrowsAsync<UploadException>(() => up.UploadAsync(Request(path, "a.pdf"), default));
        Assert.Equal(UploadErrorKind.Transient, e.Kind);
        Assert.DoesNotContain(Token, e.Message);
    }

    [Fact]
    public async Task MissingEndpointOrTokenIsNotConfiguredAndSendsNothing()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var handler = new StubHandler(201, "{}");
        var noEndpoint = new HttpUploader(() => null, () => Token, rig.Fs, handler);
        var noToken = new HttpUploader(() => "https://api.example.com", () => "", rig.Fs, handler);
        Assert.Equal(UploadErrorKind.NotConfigured, (await Assert.ThrowsAsync<UploadException>(() => noEndpoint.UploadAsync(Request(path, "a.pdf"), default))).Kind);
        Assert.Equal(UploadErrorKind.NotConfigured, (await Assert.ThrowsAsync<UploadException>(() => noToken.UploadAsync(Request(path, "a.pdf"), default))).Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DiskFullWhileStagingIsATransientUploadErrorAndLeavesNoFile()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        rig.Fs.StagingOverride = () => new ThrowingStream();
        var handler = new StubHandler(201, "{}");
        var up = new HttpUploader(() => "https://api.example.com", () => Token, rig.Fs, handler);
        var e = await Assert.ThrowsAsync<UploadException>(() => up.UploadAsync(Request(path, "a.pdf"), default));
        Assert.Equal(UploadErrorKind.Transient, e.Kind);
        Assert.Contains("disk", e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AnIoErrorOrAVanishedFileWhileReadingTheSourceIsTransient()
    {
        using var rig = new Rig();
        var up = new HttpUploader(() => "https://api.example.com", () => Token, rig.Fs, new StubHandler(201, "{}"));
        var gone = rig.Dir.Write("gone.pdf", "contenuto");
        var request = Request(gone, "gone.pdf");
        File.Delete(gone);
        var e = await Assert.ThrowsAsync<UploadException>(() => up.UploadAsync(request, default));
        Assert.Equal(UploadErrorKind.Transient, e.Kind);
    }

    [Theory]
    [InlineData("https://api.example.com", true)]
    [InlineData("https://api.example.com/", true)]
    [InlineData("http://localhost:8000", true)]
    [InlineData("http://127.0.0.1:8000/", true)]
    [InlineData("http://api.example.com", false)]
    [InlineData("ftp://example.com", false)]
    [InlineData("", false)]
    [InlineData("not a url", false)]
    public void EndpointMustBeHttpsExceptForLoopback(string raw, bool ok)
    {
        if (ok) Assert.EndsWith("/v1/ingest", IngestEndpoint.IngestUri(raw).AbsolutePath);
        else Assert.Equal(UploadErrorKind.NotConfigured, Assert.Throws<UploadException>(() => IngestEndpoint.IngestUri(raw)).Kind);
    }

    [Fact]
    public void MimeTypes()
    {
        Assert.Equal("application/pdf", HttpUploader.MimeType("A.PDF"));
        Assert.Equal("message/rfc822", HttpUploader.MimeType("m.eml"));
        Assert.Equal("image/tiff", HttpUploader.MimeType("s.tif"));
        Assert.Equal("application/octet-stream", HttpUploader.MimeType("x.bin"));
    }

    private static HttpUploader Uploader(Rig rig, StubHandler handler, string token = Token) =>
        new(() => "https://api.example.com", () => token, rig.Fs, handler);

    [Fact]
    public async Task AFileEditedWhileItWasCopiedIsNeverSentUnderTheOldHash()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var request = Request(path, "a.pdf");
        var handler = new StubHandler(201, "{}");
        rig.Fs.OnOpenRead = p => { File.AppendAllText(p, " edited"); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(5)); };
        var e = await Assert.ThrowsAsync<UploadException>(() => Uploader(rig, handler).UploadAsync(request, default));
        Assert.Equal(UploadErrorKind.Transient, e.Kind);
        Assert.Contains("changed", e.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AccessDeniedOnTheSourceFileIsPermanentButOnTheStagingFileItIsTransient()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var request = Request(path, "a.pdf");
        var handler = new StubHandler(201, "{}");

        rig.Fs.OnOpenRead = _ => throw new UnauthorizedAccessException("denied");
        var source = await Assert.ThrowsAsync<UploadException>(() => Uploader(rig, handler).UploadAsync(request, default));
        Assert.Equal(UploadErrorKind.Permanent, source.Kind);

        rig.Fs.OnOpenRead = null;
        rig.Fs.StagingOverride = () => throw new UnauthorizedAccessException("staging folder is not writable");
        var staging = await Assert.ThrowsAsync<UploadException>(() => Uploader(rig, handler).UploadAsync(request, default));
        Assert.Equal(UploadErrorKind.Transient, staging.Kind);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("abc\ndef"), InlineData("abc def"), InlineData("t\u00f6ken"), InlineData("abc\r"), InlineData("tab\tbed")]
    public async Task ATokenThatCannotBeSentInAHeaderIsATokenErrorNotATransientOne(string token)
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("a.pdf", "contenuto");
        var handler = new StubHandler(201, "{}");
        var e = await Assert.ThrowsAsync<UploadException>(() => Uploader(rig, handler, token).UploadAsync(Request(path, "a.pdf"), default));
        Assert.Equal(UploadErrorKind.NotConfigured, e.Kind);
        Assert.Empty(handler.Requests);
        Assert.False(HttpUploader.IsValidToken(token));
    }

    [Fact]
    public void NormalTokensAreValid()
    {
        Assert.True(HttpUploader.IsValidToken("demo-token-placeholder"));
        Assert.True(HttpUploader.IsValidToken("eyJhbGciOi.J9_x-y+z/w=="));
    }
}
