namespace SchemaDiff.Web.Tests;

/// <summary>
/// The compare view shows each definition on its own side and never a result that does not belong
/// to the pair on screen. The page has no build step, so this is checked in the served file.
/// </summary>
public sealed class CompareStatePageTests : IClassFixture<WebAppFactory>
{
    private readonly HttpClient _client;

    public CompareStatePageTests(WebAppFactory factory) => _client = factory.CreateClient();

    private async Task<string> Function(string name)
    {
        var script = await _client.GetStringAsync("/app.js");
        var start = script.IndexOf($"function {name}(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} is missing");
        return script[start..script.IndexOf("\n}", start, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task An_added_object_is_shown_on_the_source_side_and_a_removed_one_on_the_target_side()
    {
        var render = await Function("renderDetail");

        Assert.Contains("const leftExists = change.action !== 'Delete';", render);
        Assert.Contains("const rightExists = change.action !== 'Add';", render);
    }
}
