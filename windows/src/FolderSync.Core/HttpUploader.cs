using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FolderSync.Core;

public static class IngestEndpoint
{
    /// <summary>Builds <c>{endpoint}/v1/ingest</c>. HTTPS is required; plain HTTP only for loopback hosts (the local mock server).</summary>
    public static Uri IngestUri(string? raw)
    {
        var text = (raw ?? "").Trim().TrimEnd('/');
        if (text.Length == 0 || !Uri.TryCreate(text + "/v1/ingest", UriKind.Absolute, out var uri))
            throw new UploadException(UploadErrorKind.NotConfigured, "Endpoint URL is missing or invalid");
        var loopback = uri.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && loopback))
            throw new UploadException(UploadErrorKind.NotConfigured, "Endpoint must use https (http is allowed only for localhost)");
        return uri;
    }

    /// <summary>Canonical form used to detect an endpoint change.</summary>
    public static string Normalize(string raw) => raw.Trim().TrimEnd('/');
}

/// <summary>
/// POST {endpoint}/v1/ingest, multipart, Bearer token, Idempotency-Key = sha256 (docs/openapi.yaml on the macOS branch).
/// The token only goes into the Authorization header and is never logged or put in an error message.
/// There is no retry here: failures are classified and the engine's per-file cooldown is the only retry layer.
/// </summary>
public sealed class HttpUploader : IUploader
{
    private readonly Func<string?> endpoint;
    private readonly Func<string?> token;
    private readonly IFileSystem fs;
    private readonly HttpClient http;

    public HttpUploader(Func<string?> endpoint, Func<string?> token, IFileSystem fs, HttpMessageHandler? handler = null)
    {
        this.endpoint = endpoint;
        this.token = token;
        this.fs = fs;
        http = handler == null
            ? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = TimeSpan.FromMinutes(30) }
            : new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
    }

    public async Task<UploadOutcome> UploadAsync(UploadRequest r, CancellationToken cancellationToken)
    {
        var url = IngestEndpoint.IngestUri(endpoint());
        var bearer = token();
        if (string.IsNullOrEmpty(bearer)) throw new UploadException(UploadErrorKind.NotConfigured, "API token is not set. Open Set endpoint/token.");
        if (!IsValidToken(bearer)) throw new UploadException(UploadErrorKind.NotConfigured, InvalidTokenMessage);

        var fields = new List<(string, string)>
        {
            ("relative_path", r.RelPath), ("root_folder", r.RootName), ("sha256", r.Sha256),
            ("size", r.Size.ToString()), ("mtime", Iso8601(r.MtimeTicks)), ("original_filename", r.Filename),
        };
        if (r.ClientOrMatter != null) fields.Add(("client_or_matter", r.ClientOrMatter));

        var (body, boundary) = await Stage(fields, r, cancellationToken).ConfigureAwait(false);
        await using (body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StreamContent(body) };
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
            try
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                request.Headers.Add("Idempotency-Key", r.Sha256);
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return Interpret((int)response.StatusCode, text);
            }
            catch (FormatException)
            {
                throw new UploadException(UploadErrorKind.NotConfigured, InvalidTokenMessage);
            }
            catch (HttpRequestException e)
            {
                throw new UploadException(UploadErrorKind.Transient, "Network error: " + e.Message, e);
            }
            catch (IOException e)
            {
                throw new UploadException(UploadErrorKind.Transient, "Network error: " + e.Message, e);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new UploadException(UploadErrorKind.Transient, "Network error: request timed out");
            }
        }
    }

    /// <summary>
    /// Copies the multipart body to a scratch file so it can be sent with a known length. Disk full and I/O errors
    /// here (including a share that drops while the file is read) are transient: the file is retried later.
    /// </summary>
    private async Task<(Stream Body, string Boundary)> Stage(List<(string, string)> fields, UploadRequest r, CancellationToken ct)
    {
        Stream? staging = null;
        try
        {
            staging = fs.CreateStagingFile();
            var boundary = "lexroom-" + Guid.NewGuid().ToString("N");
            foreach (var (name, value) in fields)
                await Write(staging, $"--{boundary}\r\nContent-Disposition: form-data; name=\"{Sanitize(name)}\"\r\n\r\n{value}\r\n", ct).ConfigureAwait(false);
            await Write(staging, $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{Sanitize(r.Filename)}\"\r\n"
                + $"Content-Type: {MimeType(r.Filename)}\r\n\r\n", ct).ConfigureAwait(false);
            Stream sourceStream;
            try { sourceStream = fs.OpenRead(r.AbsolutePath); }
            catch (UnauthorizedAccessException e)
            {
                // Only an access error on the source file is permanent; one on the staging file is a local, transient problem.
                throw new UploadException(UploadErrorKind.Permanent, "Cannot read file: access denied", e);
            }
            await using (sourceStream.ConfigureAwait(false))
                await sourceStream.CopyToAsync(staging, 1 << 20, ct).ConfigureAwait(false);
            // The hash was computed earlier: a file edited while it was copied must not be sent under that hash.
            if (fs.GetMeta(r.AbsolutePath) is not { Kind: FileKind.File } after || after.Size != r.Size || after.MtimeTicks != r.MtimeTicks)
                throw new UploadException(UploadErrorKind.Transient, "File changed while it was being read; it will be retried");
            await Write(staging, $"\r\n--{boundary}--\r\n", ct).ConfigureAwait(false);
            await staging.FlushAsync(ct).ConfigureAwait(false);
            staging.Position = 0;
            return (staging, boundary);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            staging?.Dispose();
            throw new UploadException(UploadErrorKind.Transient, "Cannot stage upload (disk full or I/O error): " + e.Message, e);
        }
        catch
        {
            staging?.Dispose();
            throw;
        }
    }

    private const string InvalidTokenMessage = "API token contains characters that cannot be sent in an HTTP header. Set the token again.";

    /// <summary>Visible ASCII only (no spaces, control characters or non-ASCII): what a Bearer token may contain in a header.</summary>
    public static bool IsValidToken(string token) => token.Length > 0 && token.All(c => c is >= '!' and <= '~');

    private static Task Write(Stream s, string text, CancellationToken ct) => s.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

    private static string Sanitize(string s) => s.Replace("\"", "%22").Replace("\r", "").Replace("\n", "");

    public static string MimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".doc" => "application/msword",
        ".eml" => "message/rfc822",
        ".msg" => "application/vnd.ms-outlook",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".tif" or ".tiff" => "image/tiff",
        ".heic" => "image/heic",
        _ => "application/octet-stream",
    };

    public static UploadOutcome Interpret(int status, string body)
    {
        var snippet = body.Length > 200 ? body[..200] : body;
        switch (status)
        {
            case 200 or 201 or 202 or 204:
                return IsDuplicate(body) ? UploadOutcome.Duplicate : UploadOutcome.Created;
            case 401 or 403:
                throw new UploadException(UploadErrorKind.Unauthorized, $"Server rejected the API token (HTTP {status})");
            case 408 or 425 or 429 or (>= 500 and <= 599):
                throw new UploadException(UploadErrorKind.Transient, $"Server error HTTP {status} {snippet}");
            default:
                throw new UploadException(UploadErrorKind.Permanent, $"Rejected by server: HTTP {status} {snippet}");
        }
    }

    private static bool IsDuplicate(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("status", out var s) && s.GetString() == "duplicate";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string Iso8601(long mtimeTicks) =>
        new DateTime(mtimeTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
