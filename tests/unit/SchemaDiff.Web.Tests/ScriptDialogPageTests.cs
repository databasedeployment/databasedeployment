namespace SchemaDiff.Web.Tests;

/// <summary>
/// The script dialog must not act on a script that is not there and must not mix the runs or the
/// answers of two requests. The page has no build step, so the guards are checked in the served file.
/// </summary>
public sealed class ScriptDialogPageTests : IClassFixture<WebAppFactory>
{
    private readonly HttpClient _client;

    public ScriptDialogPageTests(WebAppFactory factory) => _client = factory.CreateClient();

    [Theory]
    [InlineData("$('runBtn').disabled = !state.script")]
    [InlineData("$('copyBtn').disabled = !state.script;")]
    [InlineData("$('downloadBtn').disabled = !state.script;")]
    [InlineData("if (!state.script || !state.result || state.executing) return;")]
    public async Task Buttons_wait_for_the_script(string guard)
    {
        Assert.Contains(guard, await _client.GetStringAsync("/app.js"));
    }

    [Theory]
    [InlineData("if (seq !== scriptSeq) return;")]
    [InlineData("if (seq !== gatedSeq) return;")]
    public async Task Only_the_last_answer_is_shown(string guard)
    {
        Assert.Contains(guard, await _client.GetStringAsync("/app.js"));
    }

    [Fact]
    public async Task A_new_result_clears_the_last_run()
    {
        var script = await _client.GetStringAsync("/app.js");
        var show = script[script.IndexOf("function showResult(", StringComparison.Ordinal)..];

        Assert.Contains("resetScript();", show[..show.IndexOf("\n}", StringComparison.Ordinal)]);
    }
}
