namespace Rigatools.Core.Server;

/// <summary>Configuration for one Rigatools server instance.</summary>
public sealed class ServerOptions
{
    /// <summary>TCP port. 0 lets the OS pick a free port, which tests use.</summary>
    public int Port { get; set; } = 6767;

    /// <summary>An explicit bind address. Null means "find Tailscale, else loopback".</summary>
    public string? BindAddress { get; set; }

    /// <summary>Allow a bind address that is neither loopback nor Tailscale. Command line only.</summary>
    public bool ForceBind { get; set; }

    /// <summary>A token to use. Null means load or create the token file.</summary>
    public string? Token { get; set; }

    /// <summary>Folder for the token file. Null means %APPDATA%\Rigatools.</summary>
    public string? TokenDirectory { get; set; }

    /// <summary>Folder that receives uploaded files. Null means %USERPROFILE%\Downloads\Rigatools.</summary>
    public string? ReceiveFolder { get; set; }

    /// <summary>Version shown in /health and in the welcome message.</summary>
    public string Version { get; set; } = "0.2.0";

    /// <summary>Computer name shown in the welcome message.</summary>
    public string ServerName { get; set; } = Environment.MachineName;
}
