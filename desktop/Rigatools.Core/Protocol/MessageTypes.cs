namespace Rigatools.Core.Protocol;

/// <summary>The message type names from shared/protocol.md section 5.</summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string Welcome = "welcome";
    public const string Reject = "reject";
    public const string MessageSend = "message.send";
    public const string MessageReceived = "message.received";
    public const string Ack = "ack";
    public const string Presence = "presence";
    public const string FileOffer = "file.offer";
    public const string FileAccept = "file.accept";
    public const string FileReject = "file.reject";
    public const string FileReceived = "file.received";
    public const string FileFailed = "file.failed";
    public const string VoiceOffer = "voice.offer";
    public const string VoiceAnswer = "voice.answer";
    public const string VoiceIce = "voice.ice";
    public const string VoiceFrame = "voice.frame";
    public const string VoiceEnd = "voice.end";
    public const string ScreenStart = "screen.start";
    public const string ScreenStop = "screen.stop";
    public const string ScreenFrame = "screen.frame";
    public const string InputEvent = "input.event";
    public const string Error = "error";
    public const string Disconnect = "disconnect";
    public const string Ping = "ping";
    public const string Pong = "pong";

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        Hello, Welcome, Reject, MessageSend, MessageReceived, Ack, Presence,
        FileOffer, FileAccept, FileReject, FileReceived, FileFailed,
        VoiceOffer, VoiceAnswer, VoiceIce, VoiceFrame, VoiceEnd,
        ScreenStart, ScreenStop, ScreenFrame, InputEvent,
        Error, Disconnect, Ping, Pong,
    };

    private static readonly IReadOnlySet<string> ServerOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        Welcome, Reject, MessageReceived, Presence, FileReceived, ScreenFrame,
    };

    /// <summary>True for types that only the server may send to a client.</summary>
    public static bool IsServerOnly(string type) => ServerOnly.Contains(type);

    /// <summary>Feature types that this skeleton answers with not_implemented.</summary>
    public static bool IsStubbed(string type) => type is
        FileOffer or FileAccept or FileReject or FileFailed or
        VoiceOffer or VoiceAnswer or VoiceIce or VoiceFrame or VoiceEnd or
        ScreenStart or ScreenStop or InputEvent;
}
