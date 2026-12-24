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

    [Fact]
    public async Task The_pair_is_locked_while_a_comparison_or_a_script_runs()
    {
        var render = await Function("renderEndpoints");

        Assert.Contains("const busy = Boolean(state.loading) || state.executing;", render);
        Assert.Contains("for (const id of ['sourceBtn', 'targetBtn', 'swapBtn']) $(id).disabled = busy;", render);
    }

    [Fact]
    public async Task A_comparison_that_does_not_start_leaves_no_old_result()
    {
        var compare = await Function("compare");

        var clear = compare.IndexOf("renderAll();", StringComparison.Ordinal);
        Assert.InRange(clear, 0, compare.IndexOf("fetch('/api/compare'", StringComparison.Ordinal));
        Assert.Contains("stopLoading();\n    setStatus({ text: error.message }, 'error');", compare.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Jumping_to_an_object_opens_what_hides_it()
    {
        var jump = await Function("goToObject");

        Assert.Contains("$('search').value = '';", jump);
        Assert.Contains("$('typeFilter').value = '';", jump);
        Assert.Contains("state.collapsed.delete(change.action);", jump);
    }
}
