using System.Text.Json;
using Rigatools.Core.Protocol;
using Rigatools.Core.Server;

namespace Rigatools.Tests;

public sealed class TokenAndEnvelopeTests
{
    [Fact]
    public void CreateToken_IsTwentySixBase32Characters()
    {
        for (var i = 0; i < 100; i++)
        {
            var token = TokenStore.CreateToken();
            Assert.Equal(26, token.Length);
            Assert.True(TokenStore.IsWellFormed(token));
            Assert.Matches("^[a-z2-7]{26}$", token);
        }
    }

    [Fact]
    public void Matches_AcceptsOnlyTheSameToken()
    {
        var token = TokenStore.CreateToken();

        Assert.True(TokenStore.Matches(token, token));
        Assert.False(TokenStore.Matches(token, TokenStore.CreateToken()));
        Assert.False(TokenStore.Matches(token, token.ToUpperInvariant()));
        Assert.False(TokenStore.Matches(token, "short"));
        Assert.False(TokenStore.Matches(token, null));
    }

    [Fact]
    public void LoadOrCreate_WritesTheFileAndReusesIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rigatools-token-" + Guid.NewGuid().ToString("n"));
        try
        {
            var store = new TokenStore(directory);
            var first = store.LoadOrCreate();
            var second = store.LoadOrCreate();

            Assert.True(File.Exists(store.FilePath));
            Assert.Equal(first, second);
            Assert.True(TokenStore.IsWellFormed(first));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void Envelope_RoundTrips()
    {
        var json = Envelope.Create(MessageTypes.Ping, writer => writer.WriteString("nonce", "abc"));

        Assert.True(Envelope.TryParse(json, out var envelope, out var error), error?.Message);
        using (envelope)
        {
            Assert.Equal(MessageTypes.Ping, envelope!.Type);
            Assert.Equal("abc", envelope.Payload.GetProperty("nonce").GetString());
            Assert.NotEqual(Guid.Empty, envelope.Id);
        }
    }

    [Fact]
    public void Envelope_RejectsUnknownTopLevelField()
    {
        var json = Envelope.Create(MessageTypes.Ping, writer => writer.WriteString("nonce", "abc"))
            .Replace("{\"v\"", "{\"extra\":1,\"v\"", StringComparison.Ordinal);

        Assert.False(Envelope.TryParse(json, out _, out var error));
        Assert.Equal(ErrorCodes.BadMessage, error!.Code);
        Assert.Contains("extra", error.Message);
    }

    [Fact]
    public void Envelope_RejectsUnsupportedVersion()
    {
        var json = Envelope.Create(MessageTypes.Ping, writer => writer.WriteString("nonce", "abc"))
            .Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal);

        Assert.False(Envelope.TryParse(json, out _, out var error));
        Assert.Equal(ErrorCodes.UnsupportedVersion, error!.Code);
    }

    [Fact]
    public void Envelope_RejectsMissingTimestamp()
    {
        var json = """{"v":1,"type":"ping","id":"0f8fad5b-d9cb-469f-a165-70867728950e","payload":{"nonce":"a"}}""";

        Assert.False(Envelope.TryParse(json, out _, out var error));
        Assert.Equal(ErrorCodes.BadMessage, error!.Code);
        Assert.Contains("ts", error.Message);
    }

    [Fact]
    public void Envelope_RejectsInvalidJson()
    {
        Assert.False(Envelope.TryParse("{not json", out _, out var error));
        Assert.Equal(ErrorCodes.BadMessage, error!.Code);
    }

    [Fact]
    public void Envelope_RejectsNullPayload()
    {
        var json = """{"v":1,"type":"ping","id":"0f8fad5b-d9cb-469f-a165-70867728950e","ts":"2026-12-14T10:00:00.000Z","payload":null}""";

        Assert.False(Envelope.TryParse(json, out _, out var error));
        Assert.Equal(ErrorCodes.BadMessage, error!.Code);
    }

    [Fact]
    public void Envelope_CreateUsesProtoVersionOne()
    {
        using var document = JsonDocument.Parse(Envelope.Create(MessageTypes.Disconnect));
        Assert.Equal(1, document.RootElement.GetProperty("v").GetInt32());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", document.RootElement.GetProperty("ts").GetString()!);
    }

    [Fact]
    public void Rotate_WritesANewTokenAndReusesTheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rigatools-token-" + Guid.NewGuid().ToString("n"));
        try
        {
            var store = new TokenStore(directory);
            var first = store.LoadOrCreate();
            var rotated = store.Rotate();

            Assert.NotEqual(first, rotated);
            Assert.True(TokenStore.IsWellFormed(rotated));
            Assert.Equal(rotated, File.ReadAllText(store.FilePath).Trim());
            Assert.Equal(rotated, store.LoadOrCreate());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }
}
