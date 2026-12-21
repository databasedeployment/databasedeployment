using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SchemaDiff.Core.Connections;

namespace SchemaDiff.Web.Tests;

/// <summary>
/// The dialog offers Windows Authentication only where the backend accepts it, and the endpoints
/// refuse it elsewhere. A host off Windows is simulated by replacing the capabilities.
/// </summary>
public sealed class CapabilitiesEndpointTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public CapabilitiesEndpointTests(WebAppFactory factory) => _factory = factory;

    private HttpClient Client(HostPlatform platform, ISecretProtector? protector = null) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(new ConnectionCapabilities(AuthenticationMethods.For(platform)));
            if (protector is not null) services.AddSingleton(new RecentConnections(_factory.StorePath, protector));
        })).CreateClient();

    private static async Task<CapabilitiesDto> CapabilitiesAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<CapabilitiesDto>("/api/connections/capabilities"))!;

    [Fact]
    public async Task Windows_offers_both_methods_and_names_the_secret_store()
    {
        var capabilities = await CapabilitiesAsync(Client(HostPlatform.Windows));

        Assert.Equal(["Windows", "SqlLogin"], capabilities.AuthenticationMethods);
        Assert.Equal("Test store", capabilities.SecretStore);
    }

    [Theory]
    [InlineData(HostPlatform.MacOS)]
    [InlineData(HostPlatform.Linux)]
    public async Task Other_platforms_offer_sql_authentication_only(HostPlatform platform)
    {
        var capabilities = await CapabilitiesAsync(Client(platform));

        Assert.Equal(["SqlLogin"], capabilities.AuthenticationMethods);
    }

    [Fact]
    public async Task Without_a_secret_store_the_dialog_is_told_that_passwords_are_not_saved()
    {
        var json = await Client(HostPlatform.Linux, new NullSecretProtector())
            .GetStringAsync("/api/connections/capabilities");

        Assert.Contains("\"secretStore\":null", json);
    }

    [Theory]
    [InlineData("/api/connections/test")]
    [InlineData("/api/connections/databases")]
    public async Task Windows_authentication_is_refused_where_it_is_not_offered(string url)
    {
        var response = await Client(HostPlatform.Linux).PostAsJsonAsync(url, new ConnectionDto(Server: "db01"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ConnectionCapabilities.UnsupportedMethod, body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_comparison_with_a_windows_login_side_is_refused_off_windows()
    {
        var request = new CompareRequest(
            new ConnectionDto("dev01", "Sales", "SqlLogin", "deployer", "Pa55word!"),
            new ConnectionDto("prod01", "Sales"),
            null);

        var response = await Client(HostPlatform.MacOS).PostAsJsonAsync("/api/compare", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("only available when SchemaDiff runs on Windows", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sql_authentication_still_reaches_the_server_off_windows()
    {
        var response = await Client(HostPlatform.Linux).PostAsJsonAsync("/api/connections/test",
            new ConnectionDto(Server: "tcp:127.0.0.1,1", Authentication: "SqlLogin", UserName: "x", Password: "y"));

        response.EnsureSuccessStatusCode();
        var probe = await response.Content.ReadFromJsonAsync<ServerProbe>();
        Assert.False(probe!.Ok);
    }

    [Fact]
    public void The_capabilities_follow_the_platform_of_the_backend()
    {
        var capabilities = ConnectionCapabilities.ForCurrentPlatform();

        Assert.Equal(OperatingSystem.IsWindows(), capabilities.Supports(SqlAuthentication.Windows));
        Assert.True(capabilities.Supports(SqlAuthentication.SqlLogin));
    }
}
