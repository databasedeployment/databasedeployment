using SchemaDiff.Core.Connections;

namespace SchemaDiff.Web;

/// <summary>
/// What the connect dialog may offer on the machine the backend runs on. The dialog asks for it
/// at start, and the endpoints check every connection against it as well.
/// </summary>
public sealed record ConnectionCapabilities(IReadOnlyList<SqlAuthentication> Methods)
{
    public const string UnsupportedMethod =
        "Windows Authentication is only available when SchemaDiff runs on Windows. Use SQL Server Authentication.";

    public static ConnectionCapabilities ForCurrentPlatform() => new(AuthenticationMethods.ForCurrentPlatform());

    public bool Supports(SqlAuthentication method) => Methods.Contains(method);

    public CapabilitiesDto ToDto(RecentConnections recent) =>
        new([.. Methods.Select(m => m.ToString())], recent.SecretStore);
}
