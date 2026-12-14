using System.Globalization;

namespace Rigatools.Core.Protocol;

/// <summary>Fixed values from shared/protocol.md version 1.</summary>
public static class ProtocolConstants
{
    public const int Version = 1;
    public const int DefaultPort = 6767;
    public const int MaxControlBytes = 64 * 1024;
    public const int MaxMessageTextLength = 8000;
    public const int HandshakeTimeoutMs = 10_000;
    public const int IdleTimeoutMs = 90_000;
    public const long MaxFileBytes = 8L * 1024 * 1024 * 1024;
    public const int MaxFrameBytes = 2 * 1024 * 1024;
    public const int VoiceFrameMs = 20;
    public const int ScreenMaxFps = 10;
    public const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
}
