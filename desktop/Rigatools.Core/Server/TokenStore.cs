using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Rigatools.Core.Server;

/// <summary>
/// The shared pairing token. 26 lowercase base32 characters, as shared/protocol.md section 2 says.
/// On Windows the file is restricted to the current account with icacls.
/// </summary>
public sealed class TokenStore
{
    public const int TokenLength = 26;
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public TokenStore(string? directory = null)
    {
        var folder = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Rigatools");
        FilePath = Path.Combine(folder, "token");
    }

    public string FilePath { get; }

    public string LoadOrCreate()
    {
        if (File.Exists(FilePath))
        {
            var existing = File.ReadAllText(FilePath).Trim();
            if (IsWellFormed(existing))
            {
                return existing;
            }
        }

        var token = CreateToken();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, token);
        RestrictToCurrentUser(FilePath);
        return token;
    }

    /// <summary>Writes and returns a new token. The caller must drop existing clients.</summary>
    public string Rotate()
    {
        var token = CreateToken();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, token);
        RestrictToCurrentUser(FilePath);
        return token;
    }

    public static string CreateToken()
    {
        Span<byte> bytes = stackalloc byte[TokenLength];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[TokenLength];
        for (var i = 0; i < TokenLength; i++)
        {
            chars[i] = Alphabet[bytes[i] & 31];
        }

        return new string(chars);
    }

    public static bool IsWellFormed(string? token)
    {
        if (token is null || token.Length != TokenLength)
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!Alphabet.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Constant-time comparison. A wrong shape fails before the comparison.</summary>
    public static bool Matches(string expected, string? candidate)
    {
        if (!IsWellFormed(candidate) || !IsWellFormed(expected))
        {
            return false;
        }

        var left = Encoding.ASCII.GetBytes(expected);
        var right = Encoding.ASCII.GetBytes(candidate!);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    /// <summary>
    /// Remove inherited access and grant only this Windows account. Best effort:
    /// the user profile permissions still protect the file if icacls is blocked.
    /// </summary>
    private static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var user = Environment.UserName;
        if (string.IsNullOrWhiteSpace(user))
        {
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo("icacls")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("/inheritance:r");
            startInfo.ArgumentList.Add("/grant:r");
            startInfo.ArgumentList.Add($"{user}:F");

            using var process = Process.Start(startInfo);
            process?.WaitForExit(3000);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // The profile permissions still apply.
        }
    }
}
