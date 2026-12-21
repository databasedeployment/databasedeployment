namespace SchemaDiff.Core.Connections;

/// <summary>Chooses the secret store of the platform SchemaDiff runs on.</summary>
public static class SecretProtectorFactory
{
    public static ISecretProtector ForCurrentPlatform() =>
        Create(CurrentHost.Platform, new ProcessCommandRunner(), ProcessCommandRunner.ToolExists, HasSessionBus());

    /// <summary>
    /// Windows always has DPAPI. macOS uses the keychain through <c>security</c>. Linux needs
    /// <c>secret-tool</c> and a D-Bus session, which a server without a desktop usually lacks.
    /// Anything else gets <see cref="NullSecretProtector"/> and passwords are not saved.
    /// </summary>
    public static ISecretProtector Create(
        HostPlatform platform, ICommandRunner runner, Func<string, bool> toolExists, bool hasSessionBus) => platform switch
    {
        HostPlatform.Windows => new DpapiSecretProtector(),
        HostPlatform.MacOS when toolExists(KeychainSecretProtector.Tool) => new KeychainSecretProtector(runner),
        HostPlatform.Linux when hasSessionBus && toolExists(SecretServiceProtector.Tool) => new SecretServiceProtector(runner),
        _ => new NullSecretProtector(),
    };

    /// <summary>
    /// The Secret Service lives on the session bus. Its address is either in
    /// DBUS_SESSION_BUS_ADDRESS or, with systemd, the socket <c>$XDG_RUNTIME_DIR/bus</c>.
    /// </summary>
    private static bool HasSessionBus()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))) return true;

        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return !string.IsNullOrEmpty(runtime) && File.Exists(Path.Combine(runtime, "bus"));
    }
}
