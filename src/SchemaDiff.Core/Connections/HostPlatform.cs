namespace SchemaDiff.Core.Connections;

public enum HostPlatform
{
    Windows,
    MacOS,
    Linux,
    Other,
}

/// <summary>The operating system SchemaDiff runs on. Platform specific parts are chosen from it once at start.</summary>
public static class CurrentHost
{
    public static HostPlatform Platform =>
        OperatingSystem.IsWindows() ? HostPlatform.Windows
        : OperatingSystem.IsMacOS() ? HostPlatform.MacOS
        : OperatingSystem.IsLinux() ? HostPlatform.Linux
        : HostPlatform.Other;
}

/// <summary>Authentication methods the connect dialog may offer on a platform.</summary>
public static class AuthenticationMethods
{
    /// <summary>
    /// Windows Authentication uses the Windows account of the user, so it is only offered on
    /// Windows. On macOS and Linux it would need a Kerberos setup that SchemaDiff does not manage.
    /// </summary>
    public static IReadOnlyList<SqlAuthentication> For(HostPlatform platform) =>
        platform == HostPlatform.Windows
            ? [SqlAuthentication.Windows, SqlAuthentication.SqlLogin]
            : [SqlAuthentication.SqlLogin];

    public static IReadOnlyList<SqlAuthentication> ForCurrentPlatform() => For(CurrentHost.Platform);
}
