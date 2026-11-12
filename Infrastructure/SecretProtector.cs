using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PathwayDevTool.Infrastructure;

/// <summary>Protects secrets at rest. On Windows uses DPAPI (scoped to the current
/// user); elsewhere falls back to plain base64 so the app still runs cross-platform.</summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:v1:";
    private const string PlainPrefix = "plain:v1:";

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            if (OperatingSystem.IsWindows())
                return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
        }
        catch { /* fall through to plain */ }
        return PlainPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                // A DPAPI blob only opens on the Windows account that wrote it. On any other host (a profiles file copied
                // from Windows) it must not fall through to the "legacy plain text" branch below, or the blob itself
                // would be sent as the password.
                return OperatingSystem.IsWindows()
                    ? Encoding.UTF8.GetString(ProtectedData.Unprotect(
                        Convert.FromBase64String(stored[DpapiPrefix.Length..]), null, DataProtectionScope.CurrentUser))
                    : "";
            }

            if (stored.StartsWith(PlainPrefix, StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored[PlainPrefix.Length..]));

            // Legacy / unmarked values are treated as plain text.
            return stored;
        }
        catch { return ""; }
    }
}
