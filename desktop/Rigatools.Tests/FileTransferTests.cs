using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rigatools.Core.Protocol;

namespace Rigatools.Tests;

public sealed class FileTransferTests
{
    [Fact]
    public async Task Upload_IsListedDownloadedAnnouncedAndAcked()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("hello rigatools");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes);
        using var _ = socket;
        using var http = harness.CreateHttp();

        var upload = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes));

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, body.GetProperty("transferId").GetString());
        Assert.Equal("note.txt", body.GetProperty("name").GetString());
        Assert.Equal(bytes.Length, body.GetProperty("size").GetInt64());
        Assert.Equal(Hash(bytes), body.GetProperty("sha256").GetString());

        var received = await Ws.ExpectAsync(socket, MessageTypes.FileReceived);
        Assert.Equal("note.txt", received.GetProperty("payload").GetProperty("name").GetString());
        Assert.Equal(Hash(bytes), received.GetProperty("payload").GetProperty("sha256").GetString());

        var ack = await Ws.ExpectAsync(socket, MessageTypes.Ack);
        Assert.Equal("ok", ack.GetProperty("payload").GetProperty("status").GetString());

        var saved = Path.Combine(harness.ReceiveFolder, "note.txt");
        Assert.True(File.Exists(saved));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(saved));

        var list = await http.GetFromJsonAsync<JsonElement>(harness.FilesUrl);
        var file = Assert.Single(list.GetProperty("files").EnumerateArray());
        Assert.Equal(id, file.GetProperty("transferId").GetString());
        Assert.Equal("note.txt", file.GetProperty("name").GetString());

        var download = await http.GetAsync($"{harness.FilesUrl}/{id}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal("attachment; filename*=UTF-8''note.txt", download.Content.Headers.ContentDisposition!.ToString());
    }

    [Fact]
    public async Task RequestsWithoutToken_Get401()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var http = harness.CreateHttp(withToken: false);

        var list = await http.GetAsync(harness.FilesUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        var listBody = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ErrorCodes.AuthFailed, listBody.GetProperty("error").GetString());

        var download = await http.GetAsync($"{harness.FilesUrl}/{Guid.NewGuid():d}");
        Assert.Equal(HttpStatusCode.Unauthorized, download.StatusCode);

        var upload = await http.PutAsync($"{harness.FilesUrl}/{Guid.NewGuid():d}", new ByteArrayContent([1, 2, 3]));
        Assert.Equal(HttpStatusCode.Unauthorized, upload.StatusCode);
    }

    [Fact]
    public async Task WrongToken_Get401()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("X-Rigatools-Token", new string('a', 26));

        var response = await http.GetAsync(harness.FilesUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongContentLength_KeepsTheOfferForACorrectRetry()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("hello!");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes);
        using var _ = socket;
        using var http = harness.CreateHttp();

        var shortBody = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(Encoding.UTF8.GetBytes("hel")));
        Assert.Equal(HttpStatusCode.BadRequest, shortBody.StatusCode);
        Assert.Equal("size_mismatch", (await shortBody.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        var retry = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);

        await Ws.ExpectAsync(socket, MessageTypes.FileReceived);
        await Ws.ExpectAsync(socket, MessageTypes.Ack);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(harness.ReceiveFolder, "note.txt")));
    }

    [Fact]
    public async Task UploadWithWrongHash_IsRejectedAndLeavesNothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("abc");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes, sha256: Hash(Encoding.UTF8.GetBytes("other")));
        using var _ = socket;
        using var http = harness.CreateHttp();

        var upload = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes));

        Assert.Equal(HttpStatusCode.BadRequest, upload.StatusCode);
        var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("hash_mismatch", body.GetProperty("error").GetString());

        var failed = await Ws.ExpectAsync(socket, MessageTypes.FileFailed);
        Assert.Equal("hash_mismatch", failed.GetProperty("payload").GetProperty("reason").GetString());
        Assert.DoesNotContain(Directory.EnumerateFiles(harness.ReceiveFolder), path => !Path.GetFileName(path).StartsWith(char.Parse(".")));
    }

    [Fact]
    public async Task PathInTheName_StaysInsideTheReceiveFolder()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("sneaky");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes, name: "..\\..\\evil.txt");
        using var _ = socket;
        using var http = harness.CreateHttp();

        var upload = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes));

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        Assert.True(File.Exists(Path.Combine(harness.ReceiveFolder, "evil.txt")));
        var parent = Path.GetDirectoryName(harness.ReceiveFolder)!;
        Assert.False(File.Exists(Path.Combine(parent, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(parent)!, "evil.txt")));
    }

    [Fact]
    public async Task OversizeOffer_IsRejectedWithFileReject()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        var id = Guid.NewGuid().ToString("d");
        await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
        {
            writer.WriteString("transferId", id);
            writer.WriteString("name", "huge.bin");
            writer.WriteNumber("size", ProtocolConstants.MaxFileBytes + 1);
            writer.WriteString("mime", "application/octet-stream");
        });

        var reject = await Ws.ExpectAsync(socket, MessageTypes.FileReject);
        Assert.Equal(id, reject.GetProperty("payload").GetProperty("transferId").GetString());
        Assert.Equal("too_large", reject.GetProperty("payload").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task MissingMime_IsRejected()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
        {
            writer.WriteString("transferId", Guid.NewGuid().ToString("d"));
            writer.WriteString("name", "note.txt");
            writer.WriteNumber("size", 3);
        });

        var error = await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidField, error.GetProperty("payload").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ClientWithoutFileCapability_GetsNotAllowed()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness, capabilities: ["message"]);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
        {
            writer.WriteString("transferId", Guid.NewGuid().ToString("d"));
            writer.WriteString("name", "note.txt");
            writer.WriteNumber("size", 3);
            writer.WriteString("mime", "text/plain");
        });

        var error = await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Equal(ErrorCodes.NotAllowed, error.GetProperty("payload").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ThirdPendingOffer_GetsBusyReject()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        for (var i = 0; i < 2; i++)
        {
            await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
            {
                writer.WriteString("transferId", Guid.NewGuid().ToString("d"));
                writer.WriteString("name", $"file{i}.txt");
                writer.WriteNumber("size", 3);
                writer.WriteString("mime", "text/plain");
            });
            await Ws.ExpectAsync(socket, MessageTypes.FileAccept);
        }

        var thirdId = Guid.NewGuid().ToString("d");
        await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
        {
            writer.WriteString("transferId", thirdId);
            writer.WriteString("name", "file3.txt");
            writer.WriteNumber("size", 3);
            writer.WriteString("mime", "text/plain");
        });

        var reject = await Ws.ExpectAsync(socket, MessageTypes.FileReject);
        Assert.Equal(thirdId, reject.GetProperty("payload").GetProperty("transferId").GetString());
        Assert.Equal("busy", reject.GetProperty("payload").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task UnknownTransferId_Is404()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var http = harness.CreateHttp();
        var id = Guid.NewGuid().ToString("d");

        var upload = await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent([1]));
        Assert.Equal(HttpStatusCode.NotFound, upload.StatusCode);

        var download = await http.GetAsync($"{harness.FilesUrl}/{id}");
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);

        var delete = await http.DeleteAsync($"{harness.FilesUrl}/{id}");
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }

    [Fact]
    public async Task RangeRequest_ReturnsTheRequestedBytes()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("0123456789");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes);
        using var _ = socket;
        using var http = harness.CreateHttp();
        (await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes))).EnsureSuccessStatusCode();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{harness.FilesUrl}/{id}");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(2, 5);
        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 2-5/10", response.Content.Headers.ContentRange!.ToString());
        Assert.Equal(Encoding.UTF8.GetBytes("2345"), await response.Content.ReadAsByteArrayAsync());

        using var suffixRequest = new HttpRequestMessage(HttpMethod.Get, $"{harness.FilesUrl}/{id}");
        suffixRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(null, 3);
        var suffix = await http.SendAsync(suffixRequest);

        Assert.Equal(HttpStatusCode.PartialContent, suffix.StatusCode);
        Assert.Equal("bytes 7-9/10", suffix.Content.Headers.ContentRange!.ToString());
        Assert.Equal(Encoding.UTF8.GetBytes("789"), await suffix.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task UnsatisfiableRange_Gets416()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("0123456789");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes);
        using var _ = socket;
        using var http = harness.CreateHttp();
        (await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes))).EnsureSuccessStatusCode();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{harness.FilesUrl}/{id}");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 200);
        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
        Assert.Equal("bytes */10", response.Content.Headers.ContentRange!.ToString());
    }

    [Fact]
    public async Task Delete_RemovesFileAndListingEntry()
    {
        await using var harness = await ServerHarness.StartAsync();
        var bytes = Encoding.UTF8.GetBytes("bye");
        var (socket, id) = await ConnectAndOfferAsync(harness, bytes);
        using var _ = socket;
        using var http = harness.CreateHttp();
        (await http.PutAsync($"{harness.FilesUrl}/{id}", new ByteArrayContent(bytes))).EnsureSuccessStatusCode();

        var delete = await http.DeleteAsync($"{harness.FilesUrl}/{id}");

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(File.Exists(Path.Combine(harness.ReceiveFolder, "note.txt")));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{harness.FilesUrl}/{id}")).StatusCode);

        var list = await http.GetFromJsonAsync<JsonElement>(harness.FilesUrl);
        Assert.Empty(list.GetProperty("files").EnumerateArray());
    }

    private static async Task<(ClientWebSocket Socket, string Id)> ConnectAndOfferAsync(
        ServerHarness harness,
        byte[] bytes,
        string name = "note.txt",
        long? size = null,
        string? sha256 = null)
    {
        var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        var id = Guid.NewGuid().ToString("d");
        await Ws.SendAsync(socket, MessageTypes.FileOffer, writer =>
        {
            writer.WriteString("transferId", id);
            writer.WriteString("name", name);
            writer.WriteNumber("size", size ?? bytes.Length);
            writer.WriteString("sha256", sha256 ?? Hash(bytes));
            writer.WriteString("mime", "text/plain");
        });

        var accept = await Ws.ExpectAsync(socket, MessageTypes.FileAccept);
        Assert.Equal(id, accept.GetProperty("payload").GetProperty("transferId").GetString());
        Assert.Equal($"/files/{id}", accept.GetProperty("payload").GetProperty("uploadUrl").GetString());

        return (socket, id);
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
