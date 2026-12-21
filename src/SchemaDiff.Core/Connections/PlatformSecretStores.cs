using System.Text;

namespace SchemaDiff.Core.Connections;

/// <summary>
/// Shared part of the stores that keep the secret outside the file. Every saved password gets its
/// own item, named by a random account id, and the file only keeps <c>prefix:account</c>.
///
/// The secret is stored as base64 of its UTF-8 bytes. The command line tools quote, escape and in
/// some cases hex encode what they read and print, and base64 survives all of that unchanged.
/// </summary>
public abstract class ExternalSecretStore(ICommandRunner runner) : ISecretProtector
{
    /// <summary>Service name that groups the items of SchemaDiff in the store.</summary>
    public const string Service = "SchemaDiff";

    protected const string Label = "SchemaDiff saved connection password";

    protected ICommandRunner Runner { get; } = runner;

    public abstract string StoreName { get; }

    /// <summary>Marks values that belong to this store. A value written by another store is never passed to this one.</summary>
    protected abstract string Prefix { get; }

    protected abstract CommandResult Add(string account, string encodedSecret);

    protected abstract CommandResult Find(string account);

    protected abstract CommandResult Delete(string account);

    public string? Protect(string secret)
    {
        var account = "connection-" + Guid.NewGuid().ToString("N");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        return Add(account, encoded).Succeeded ? Prefix + account : null;
    }

    public string? Unprotect(string protectedValue)
    {
        var account = AccountOf(protectedValue);
        if (account is null) return null;

        var result = Find(account);
        if (!result.Succeeded) return null;

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(result.Output.Trim()));
        }
        catch (FormatException)
        {
            // The item was changed outside SchemaDiff. The user is asked for the password again.
            return null;
        }
    }

    public void Remove(string protectedValue)
    {
        var account = AccountOf(protectedValue);
        if (account is not null) Delete(account);
    }

    /// <summary>The account id of a value of this store, or null for anything else.</summary>
    private string? AccountOf(string protectedValue)
    {
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal)) return null;

        var account = protectedValue[Prefix.Length..];
        return account.Length > 0 && account.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? account : null;
    }
}

/// <summary>
/// The login keychain of macOS, reached through the <c>security</c> tool that ships with the
/// system. Items are generic passwords under the service name SchemaDiff.
/// </summary>
public sealed class KeychainSecretProtector(ICommandRunner runner) : ExternalSecretStore(runner)
{
    public const string Tool = "/usr/bin/security";

    public override string StoreName => "macOS Keychain";

    protected override string Prefix => "keychain:";

    /// <summary>
    /// <c>security add-generic-password</c> only takes the password as an argument. In interactive
    /// mode (<c>-i</c>) the whole command is read from standard input instead, so the password never
    /// shows up in the process list. <c>-U</c> updates an item that already exists.
    /// </summary>
    protected override CommandResult Add(string account, string encodedSecret) =>
        Runner.Run(Tool, ["-i"],
            $"add-generic-password -U -s \"{Service}\" -a \"{account}\" -l \"{Label}\" -w \"{encodedSecret}\"\n");

    protected override CommandResult Find(string account) =>
        Runner.Run(Tool, ["find-generic-password", "-s", Service, "-a", account, "-w"]);

    protected override CommandResult Delete(string account) =>
        Runner.Run(Tool, ["delete-generic-password", "-s", Service, "-a", account]);
}

/// <summary>
/// The Secret Service of Linux desktops (GNOME Keyring, KWallet), reached through
/// <c>secret-tool</c> from libsecret. Items carry the attributes <c>service</c> and <c>account</c>.
/// </summary>
public sealed class SecretServiceProtector(ICommandRunner runner) : ExternalSecretStore(runner)
{
    public const string Tool = "secret-tool";

    public override string StoreName => "Secret Service";

    protected override string Prefix => "secret-service:";

    /// <summary><c>secret-tool store</c> reads the secret from standard input.</summary>
    protected override CommandResult Add(string account, string encodedSecret) =>
        Runner.Run(Tool, ["store", "--label", Label, "service", Service, "account", account], encodedSecret);

    protected override CommandResult Find(string account) =>
        Runner.Run(Tool, ["lookup", "service", Service, "account", account]);

    protected override CommandResult Delete(string account) =>
        Runner.Run(Tool, ["clear", "service", Service, "account", account]);
}
