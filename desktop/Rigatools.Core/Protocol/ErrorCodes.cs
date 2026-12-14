namespace Rigatools.Core.Protocol;

/// <summary>Error codes from shared/protocol.md section 8.</summary>
public static class ErrorCodes
{
    public const string BadMessage = "bad_message";
    public const string InvalidField = "invalid_field";
    public const string UnsupportedType = "unsupported_type";
    public const string UnsupportedVersion = "unsupported_version";
    public const string AuthFailed = "auth_failed";
    public const string NotAllowed = "not_allowed";
    public const string NotFound = "not_found";
    public const string Busy = "busy";
    public const string LimitExceeded = "limit_exceeded";
    public const string Internal = "internal";
    public const string Timeout = "timeout";

    /// <summary>Added in v1 for server builds that do not handle a valid type yet.</summary>
    public const string NotImplemented = "not_implemented";
}

/// <summary>WebSocket close codes from shared/protocol.md section 8.</summary>
public static class CloseCodes
{
    public const int Normal = 1000;
    public const int GoingAway = 1001;
    public const int BadMessage = 4400;
    public const int AuthFailed = 4401;
    public const int NotAllowed = 4403;
    public const int IdleTimeout = 4408;
    public const int Busy = 4429;
}
