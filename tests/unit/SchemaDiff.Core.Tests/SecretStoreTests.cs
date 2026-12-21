using System.Text.RegularExpressions;
using SchemaDiff.Core.Connections;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The macOS and Linux secret stores run against a fake command runner that keeps the items in
/// memory, so these tests run on every platform. The real keychain is tested on macOS only.
/// </summary>
public sealed partial class SecretStoreTests
{
    private const string Password = "Pä55 \"w0rd\" $HOME\\ş\nend";

    /// <summary>Records every call and answers like <c>security</c> and <c>secret-tool</c> would.</summary>
    private sealed partial class FakeTools : ICommandRunner
    {
        public List<(string File, string[] Arguments, string? Input)> Calls { get; } = [];

        public Dictionary<string, string> Items { get; } = [];

        public bool Fail { get; set; }

        public CommandResult Run(string fileName, IReadOnlyList<string> arguments, string? input = null)
        {
            Calls.Add((fileName, [.. arguments], input));
            if (Fail) return new CommandResult(1, string.Empty, "store is locked");

            return fileName == KeychainSecretProtector.Tool ? Keychain(arguments, input) : SecretTool(arguments, input);
        }

        private CommandResult Keychain(IReadOnlyList<string> arguments, string? input)
        {
            if (arguments is ["-i"])
            {
                var add = KeychainAdd().Match(input ?? string.Empty);
                if (!add.Success) return new CommandResult(1, string.Empty, "unknown command");
                Items[add.Groups["account"].Value] = add.Groups["secret"].Value;
                return new CommandResult(0, string.Empty, string.Empty);
            }

            var account = arguments[arguments.ToList().IndexOf("-a") + 1];
            return arguments[0] switch
            {
                "find-generic-password" when Items.TryGetValue(account, out var secret) => new(0, secret + "\n", string.Empty),
                "delete-generic-password" when Items.Remove(account) => new(0, string.Empty, string.Empty),
                _ => new(44, string.Empty, "The specified item could not be found in the keychain."),
            };
        }

        private CommandResult SecretTool(IReadOnlyList<string> arguments, string? input)
        {
            var account = arguments[^1];
            switch (arguments[0])
            {
                case "store":
                    Items[account] = input ?? string.Empty;
                    return new(0, string.Empty, string.Empty);
                case "lookup" when Items.TryGetValue(account, out var secret):
                    return new(0, secret, string.Empty);
                case "clear":
                    Items.Remove(account);
                    return new(0, string.Empty, string.Empty);
                default:
                    return new(1, string.Empty, string.Empty);
            }
        }

        [GeneratedRegex("""^add-generic-password -U -s "SchemaDiff" -a "(?<account>[^"]+)" -l "[^"]+" -w "(?<secret>[^"]+)"\n$""")]
        private static partial Regex KeychainAdd();
    }

    public static TheoryData<string> Stores => ["keychain", "secret-service"];

    private static ISecretProtector Create(string store, ICommandRunner runner) =>
        store == "keychain" ? new KeychainSecretProtector(runner) : new SecretServiceProtector(runner);

    [Theory]
    [MemberData(nameof(Stores))]
    public void A_password_round_trips_with_every_character_intact(string store)
    {
        var tools = new FakeTools();
        var protector = Create(store, tools);

        var saved = protector.Protect(Password);

        Assert.NotNull(saved);
        Assert.StartsWith(store + ":connection-", saved);
        Assert.Equal(Password, protector.Unprotect(saved!));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void The_password_never_appears_in_the_arguments_or_the_saved_value(string store)
    {
        var tools = new FakeTools();
        var protector = Create(store, tools);

        var saved = protector.Protect("S3cret!pass")!;
        protector.Unprotect(saved);
        protector.Remove(saved);

        Assert.DoesNotContain("S3cret", saved);
        Assert.All(tools.Calls, call => Assert.DoesNotContain(call.Arguments, a => a.Contains("S3cret")));
        Assert.All(tools.Calls, call => Assert.DoesNotContain("S3cret", call.Input ?? string.Empty));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void Every_password_gets_its_own_item(string store)
    {
        var tools = new FakeTools();
        var protector = Create(store, tools);

        var first = protector.Protect("one");
        var second = protector.Protect("two");

        Assert.NotEqual(first, second);
        Assert.Equal(2, tools.Items.Count);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void Remove_deletes_the_item(string store)
    {
        var tools = new FakeTools();
        var protector = Create(store, tools);
        var saved = protector.Protect("S3cret!pass")!;

        protector.Remove(saved);

        Assert.Empty(tools.Items);
        Assert.Null(protector.Unprotect(saved));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void A_store_that_refuses_the_item_saves_nothing(string store)
    {
        var protector = Create(store, new FakeTools { Fail = true });

        Assert.Null(protector.Protect("S3cret!pass"));
    }

    [Theory]
    [InlineData("keychain", "secret-service:connection-1")]
    [InlineData("keychain", "AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA")]
    [InlineData("keychain", "keychain:")]
    [InlineData("keychain", "keychain:x\" -w \"other")]
    [InlineData("secret-service", "keychain:connection-1")]
    [InlineData("secret-service", "secret-service:a b")]
    public void Values_of_other_stores_or_broken_values_run_no_tool(string store, string value)
    {
        var tools = new FakeTools();
        var protector = Create(store, tools);

        Assert.Null(protector.Unprotect(value));
        protector.Remove(value);

        Assert.Empty(tools.Calls);
    }

    [Fact]
    public void An_item_changed_outside_schemadiff_is_not_returned()
    {
        var tools = new FakeTools();
        var protector = new SecretServiceProtector(tools);
        var saved = protector.Protect("S3cret!pass")!;
        tools.Items[tools.Items.Keys.Single()] = "not base64 !";

        Assert.Null(protector.Unprotect(saved));
    }

    [Fact]
    public void Keychain_reads_the_command_from_standard_input()
    {
        var tools = new FakeTools();

        new KeychainSecretProtector(tools).Protect("S3cret!pass");

        var call = Assert.Single(tools.Calls);
        Assert.Equal("/usr/bin/security", call.File);
        Assert.Equal(["-i"], call.Arguments);
        Assert.StartsWith("add-generic-password -U -s \"SchemaDiff\"", call.Input);
    }

    [Fact]
    public void Secret_tool_gets_the_service_and_account_attributes()
    {
        var tools = new FakeTools();

        var saved = new SecretServiceProtector(tools).Protect("S3cret!pass")!;

        var call = Assert.Single(tools.Calls);
        Assert.Equal("secret-tool", call.File);
        Assert.Equal(["store", "--label", "SchemaDiff saved connection password",
            "service", "SchemaDiff", "account", saved["secret-service:".Length..]], call.Arguments);
    }

    [Theory]
    [InlineData(HostPlatform.Windows, true, true, typeof(DpapiSecretProtector))]
    [InlineData(HostPlatform.MacOS, true, false, typeof(KeychainSecretProtector))]
    [InlineData(HostPlatform.MacOS, false, false, typeof(NullSecretProtector))]
    [InlineData(HostPlatform.Linux, true, true, typeof(SecretServiceProtector))]
    [InlineData(HostPlatform.Linux, false, true, typeof(NullSecretProtector))]
    [InlineData(HostPlatform.Linux, true, false, typeof(NullSecretProtector))]
    [InlineData(HostPlatform.Other, true, true, typeof(NullSecretProtector))]
    public void The_factory_picks_the_store_of_the_platform(
        HostPlatform platform, bool toolInstalled, bool sessionBus, Type expected)
    {
        var protector = SecretProtectorFactory.Create(platform, new FakeTools(), _ => toolInstalled, sessionBus);

        Assert.IsType(expected, protector);
    }

    [Fact]
    public void Null_protector_saves_nothing()
    {
        var protector = new NullSecretProtector();

        Assert.Null(protector.StoreName);
        Assert.Null(protector.Protect("S3cret!pass"));
        Assert.Null(protector.Unprotect("anything"));
    }

    [Fact]
    public void Windows_authentication_is_offered_on_windows_only()
    {
        Assert.Equal([SqlAuthentication.Windows, SqlAuthentication.SqlLogin], AuthenticationMethods.For(HostPlatform.Windows));
        Assert.Equal([SqlAuthentication.SqlLogin], AuthenticationMethods.For(HostPlatform.MacOS));
        Assert.Equal([SqlAuthentication.SqlLogin], AuthenticationMethods.For(HostPlatform.Linux));
        Assert.Equal(OperatingSystem.IsWindows(),
            AuthenticationMethods.ForCurrentPlatform().Contains(SqlAuthentication.Windows));
    }

    [Fact]
    public void A_missing_tool_is_reported_instead_of_thrown()
    {
        var result = new ProcessCommandRunner().Run("schemadiff-no-such-tool", ["--version"]);

        Assert.False(result.Succeeded);
        Assert.False(ProcessCommandRunner.ToolExists("schemadiff-no-such-tool"));
    }

    [SkippableFact]
    public void The_process_runner_passes_input_and_reads_output()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses the POSIX cat tool.");

        var result = new ProcessCommandRunner().Run("cat", [], "line one\nline two");

        Assert.True(result.Succeeded);
        Assert.Equal("line one\nline two", result.Output);
        Assert.True(ProcessCommandRunner.ToolExists("cat"));
    }

    [SkippableFact]
    public void Keychain_round_trips_for_real_on_macos()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The keychain only exists on macOS.");

        var protector = new KeychainSecretProtector(new ProcessCommandRunner());
        var saved = protector.Protect(Password);
        try
        {
            Assert.NotNull(saved);
            Assert.Equal(Password, protector.Unprotect(saved!));
        }
        finally
        {
            if (saved is not null) protector.Remove(saved);
        }

        Assert.Null(protector.Unprotect(saved!));
    }

    [SkippableFact]
    public void Secret_service_round_trips_for_real_on_a_linux_desktop()
    {
        var protector = SecretProtectorFactory.ForCurrentPlatform();
        Skip.IfNot(protector is SecretServiceProtector, "Needs secret-tool and a D-Bus session on Linux.");

        var saved = protector.Protect(Password);
        try
        {
            Assert.NotNull(saved);
            Assert.Equal(Password, protector.Unprotect(saved!));
        }
        finally
        {
            if (saved is not null) protector.Remove(saved);
        }

        Assert.Null(protector.Unprotect(saved!));
    }
}
