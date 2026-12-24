using System.IO.Hashing;
using System.Text;
using System.Text.Json;

namespace SchemaDiff.Core.Connections;

public sealed class StoredConnection
{
    public required string Id { get; set; }
    public required string Server { get; set; }
    public string? Database { get; set; }
    public SqlAuthentication Authentication { get; set; }
    public string? UserName { get; set; }
    public bool Encrypt { get; set; }
    public bool TrustServerCertificate { get; set; } = true;
    public DateTimeOffset LastUsed { get; set; }

    /// <summary>
    /// What the secret store returned for the password: DPAPI ciphertext on Windows, a reference to a
    /// keychain or Secret Service item on macOS and Linux. Never plain text.
    /// </summary>
    public string? ProtectedPassword { get; set; }

    public bool HasStoredPassword => !string.IsNullOrEmpty(ProtectedPassword);
}

/// <summary>
/// Recently used connections, the equivalent of the "Recent Connections" list in SSDT.
///
/// A password is only stored when the user asks for it, and only in protected form. It is
/// resolved on the server side when the user picks a saved connection and is never sent back
/// to the browser.
/// </summary>
public sealed class RecentConnections
{
    private const int MaxEntries = 20;

    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly object _gate = new();
    private List<StoredConnection> _entries = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public RecentConnections(string path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
        Load();
    }

    /// <summary>
    /// Store under the application data folder of the current user, with the secret store of the platform.
    /// The folder is created when missing, otherwise .NET returns an empty path on a fresh Linux account
    /// (no ~/.config yet) and the list would land in the working directory.
    /// </summary>
    public static RecentConnections ForCurrentUser() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create),
                "SchemaDiff", "recent.json"),
            SecretProtectorFactory.ForCurrentPlatform());

    /// <summary>Where saved passwords go, or null when this machine has no secret store and passwords are not saved.</summary>
    public string? SecretStore => _protector.StoreName;

    public IReadOnlyList<StoredConnection> All
    {
        get { lock (_gate) return [.. _entries.OrderByDescending(e => e.LastUsed)]; }
    }

    public void Remember(SqlConnectionInfo info, bool rememberPassword)
    {
        var id = MakeId(info.Key);

        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(e => e.Id == id);
            if (entry is null)
            {
                entry = new StoredConnection { Id = id, Server = info.Server };
                _entries.Add(entry);
            }

            entry.Server = info.Server;
            entry.Database = info.Database;
            entry.Authentication = info.Authentication;
            entry.UserName = info.UserName;
            entry.Encrypt = info.Encrypt;
            entry.TrustServerCertificate = info.TrustServerCertificate;
            entry.LastUsed = DateTimeOffset.UtcNow;

            var save = rememberPassword && info.Authentication == SqlAuthentication.SqlLogin
                && !string.IsNullOrEmpty(info.Password);
            if (save)
            {
                // The same password picked from the list again keeps its item instead of writing a new one.
                if (entry.ProtectedPassword is null || _protector.Unprotect(entry.ProtectedPassword) != info.Password)
                    ReplacePassword(entry, _protector.Protect(info.Password!));
            }
            else if (!rememberPassword)
            {
                ReplacePassword(entry, null);
            }

            var ordered = _entries.OrderByDescending(e => e.LastUsed).ToList();
            foreach (var dropped in ordered.Skip(MaxEntries)) ReplacePassword(dropped, null);
            _entries = [.. ordered.Take(MaxEntries)];
            Save();
        }
    }

    /// <summary>
    /// Resolves the password of a saved connection on the server side. The password only goes to the
    /// server and login it was saved for. When the user picks a saved connection and then types
    /// another server or user name, there is no saved password for that.
    /// </summary>
    public string? ResolvePassword(string? id, string server, string? userName)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(e => e.Id == id
                && string.Equals(e.Server, server, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.UserName ?? string.Empty, userName ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            return entry?.ProtectedPassword is null ? null : _protector.Unprotect(entry.ProtectedPassword);
        }
    }

    public void Forget(string id)
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Where(e => e.Id == id)) ReplacePassword(entry, null);
            _entries.RemoveAll(e => e.Id == id);
            Save();
        }
    }

    /// <summary>
    /// Sets the saved password and deletes the old one from the secret store. On macOS and Linux the
    /// file only refers to a keychain item, which would otherwise stay behind after the entry is gone.
    /// </summary>
    private void ReplacePassword(StoredConnection entry, string? protectedValue)
    {
        var old = entry.ProtectedPassword;
        entry.ProtectedPassword = protectedValue;
        if (old is not null && old != protectedValue) _protector.Remove(old);
    }

    // Persistence

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            _entries = JsonSerializer.Deserialize<List<StoredConnection>>(File.ReadAllText(_path), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A broken file must not crash the application. The list starts empty and is fixed on the next save.
            _entries = [];
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_entries, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Failing to save the list must never block a comparison.
        }
    }

    private static string MakeId(string key) =>
        Convert.ToHexString(XxHash128.Hash(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
}
