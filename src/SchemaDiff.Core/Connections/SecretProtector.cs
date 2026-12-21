using System.Security.Cryptography;
using System.Text;

namespace SchemaDiff.Core.Connections;

/// <summary>
/// Protects secrets such as saved passwords before a reference to them is written to disk.
/// Each platform has its own store, chosen once at start by <see cref="SecretProtectorFactory"/>.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Name of the store shown to the user, or null when passwords cannot be saved at all.</summary>
    string? StoreName { get; }

    /// <summary>Returns the value to keep in the file, or null when the secret cannot be protected and must not be stored.</summary>
    string? Protect(string secret);

    /// <summary>Returns the original secret, or null when it cannot be recovered.</summary>
    string? Unprotect(string protectedValue);

    /// <summary>Deletes the secret behind a value that is no longer used. Stores that keep nothing outside the file do nothing.</summary>
    void Remove(string protectedValue);
}

/// <summary>
/// Windows DPAPI bound to the current user account. Another account cannot decrypt the value even
/// if it can read the file. The encrypted value itself is what goes into the file, so there is
/// nothing to delete elsewhere.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SchemaDiff.RecentConnections.v1");

    public string? StoreName => OperatingSystem.IsWindows() ? "Windows Data Protection" : null;

    public string? Protect(string secret)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    public string? Unprotect(string protectedValue)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedValue), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Protected by another user account or not a valid value, so it cannot be recovered.
            return null;
        }
    }

    public void Remove(string protectedValue)
    {
    }
}

/// <summary>
/// Used when the platform offers no secret store. Nothing is saved, so the password has to be
/// entered again next time. Writing it in plain text would be worse than asking for it.
/// </summary>
public sealed class NullSecretProtector : ISecretProtector
{
    public string? StoreName => null;

    public string? Protect(string secret) => null;

    public string? Unprotect(string protectedValue) => null;

    public void Remove(string protectedValue)
    {
    }
}
