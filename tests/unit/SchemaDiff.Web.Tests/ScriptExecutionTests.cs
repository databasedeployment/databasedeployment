using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SchemaDiff.Web.Tests;

/// <summary>
/// The risk data of a result, the script endpoint with safe mode and selection, and running a script
/// on the target with its messages over SSE. Scripts run against the fake executor of
/// <see cref="FakeCompare"/>, never against a server.
/// </summary>
public sealed class ScriptExecutionTests : IClassFixture<WebAppFactory>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly WebAppFactory _factory;
    private readonly HttpClient _client;

    public ScriptExecutionTests(WebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<(string RunId, JsonElement Result)> CompareAsync(string sourceServer = "rich")
    {
        var response = await _client.PostAsJsonAsync("/api/compare", new CompareRequest(
            new ConnectionDto(sourceServer, "Sales"), new ConnectionDto("prod01", "Sales"), null));
        response.EnsureSuccessStatusCode();
        var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;

        using var timeout = new CancellationTokenSource(Wait);
        while (true)
        {
            var run = await _client.GetFromJsonAsync<JsonElement>($"/api/runs/{runId}", timeout.Token);
            if (run.GetProperty("finished").GetBoolean()) return (runId, run.GetProperty("result"));
            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task<ScriptDto> ScriptAsync(string runId, ScriptRequest request)
    {
        var response = await _client.PostAsJsonAsync($"/api/runs/{runId}/script", request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ScriptDto>())!;
    }

    /// <summary>Reads the execution stream to its end and returns the events in order.</summary>
    private async Task<List<(string Event, JsonElement Data)>> ExecutionEventsAsync(string runId)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var text = await _client.GetStringAsync($"/api/runs/{runId}/execute/events", timeout.Token);
        return [.. text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(block =>
        {
            var lines = block.Split('\n');
            var name = lines.First(l => l.StartsWith("event: ", StringComparison.Ordinal))[7..];
            var data = lines.First(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..];
            return (name, JsonDocument.Parse(data).RootElement.Clone());
        })];
    }

    private Task<HttpResponseMessage> ExecuteAsync(string runId, string sql) =>
        _client.PostAsJsonAsync($"/api/runs/{runId}/execute", new ExecuteRequest(sql));

    [Fact]
    public async Task A_dropped_table_with_unknown_rows_is_a_blocking_risk()
    {
        var (_, result) = await CompareAsync();

        var risk = result.GetProperty("risks").EnumerateArray().First();
        Assert.Equal("Account", risk.GetProperty("name").GetString());
        Assert.Equal("DataLoss", risk.GetProperty("risk").GetString());
        Assert.True(risk.GetProperty("willBlock").GetBoolean());
        Assert.Equal(JsonValueKind.Null, risk.GetProperty("rows").ValueKind);
        Assert.Contains(risk.GetProperty("findings").EnumerateArray(),
            f => f.GetProperty("description").GetString() == "Table is dropped");

        var change = result.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Account");
        Assert.True(change.GetProperty("willBlock").GetBoolean());
        Assert.Equal("DataLoss", change.GetProperty("risk").GetString());
    }

    [Fact]
    public async Task Safe_mode_holds_back_the_table_drop()
    {
        var (runId, _) = await CompareAsync();

        var script = await ScriptAsync(runId, new ScriptRequest());

        var held = Assert.Single(script.HeldBack);
        Assert.Equal("Account", held.Table);
        Assert.Equal("(table)", held.Column);
        Assert.Contains("DROP TABLE [dbo].[Account]", held.Sql);
        Assert.DoesNotContain("DROP TABLE [dbo].[Account]", script.Sql);
        Assert.Contains("SET XACT_ABORT ON", script.Sql);
        Assert.Empty(script.DataLossSteps);
        Assert.Equal("Sales-deploy.sql", script.FileName);
    }

    [Fact]
    public async Task Allowing_data_loss_puts_the_drop_in_the_script()
    {
        var (runId, _) = await CompareAsync();

        var script = await ScriptAsync(runId, new ScriptRequest(AllowDataLoss: true));

        Assert.Empty(script.HeldBack);
        Assert.Contains("DROP TABLE [dbo].[Account]", script.Sql);
        Assert.Contains(script.DataLossSteps, s => s.Table == "Account");
    }

    [Fact]
    public async Task The_rollback_restores_what_the_script_changes()
    {
        var (runId, _) = await CompareAsync("dev01");

        var script = await ScriptAsync(runId, new ScriptRequest());

        Assert.Contains("CREATE VIEW dbo.NewView", script.Sql);
        Assert.Contains("SchemaDiff rollback script", script.RollbackSql);
        Assert.Contains("[dbo].[NewView]", script.RollbackSql);
    }

    [Fact]
    public async Task Only_the_selected_objects_are_scripted()
    {
        var (runId, _) = await CompareAsync("dev01");

        var script = await ScriptAsync(runId, new ScriptRequest(Selection: [new SelectionItemDto("View", "dbo", "NewView")]));

        Assert.Equal(1, script.IncludedCount);
        Assert.Equal(2, script.ExcludedCount);
        Assert.Contains("NewView", script.Sql);
        Assert.DoesNotContain("ALTER TABLE [dbo].[Customer]", script.Sql);
    }

    [Fact]
    public async Task An_empty_selection_gives_an_empty_script()
    {
        var (runId, _) = await CompareAsync("dev01");

        var script = await ScriptAsync(runId, new ScriptRequest(Selection: []));

        Assert.True(script.IsEmpty);
        Assert.Equal(0, script.IncludedCount);
    }

    [Fact]
    public async Task A_script_needs_a_finished_comparison()
    {
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PostAsJsonAsync("/api/runs/nope/script", new ScriptRequest())).StatusCode);

        var response = await _client.PostAsJsonAsync("/api/compare", new CompareRequest(
            new ConnectionDto("slow-script", "Sales"), new ConnectionDto("prod01", "Sales"), null));
        var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;

        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"/api/runs/{runId}/script", new ScriptRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ExecuteAsync(runId, "SELECT 1")).StatusCode);
        await _client.PostAsync($"/api/runs/{runId}/cancel", null);
    }

    [Fact]
    public async Task A_script_runs_on_the_target_and_streams_its_messages()
    {
        var (runId, _) = await CompareAsync("dev01");

        var response = await ExecuteAsync(runId, "PRINT 'deploy'");
        response.EnsureSuccessStatusCode();
        var events = await ExecutionEventsAsync(runId);

        var (connection, sql) = _factory.Compare.Scripts.Last(s => s.Sql == "PRINT 'deploy'");
        Assert.Contains("prod01", connection);
        Assert.Equal("PRINT 'deploy'", sql);

        var messages = events.Where(e => e.Event == "message").Select(e => e.Data).ToList();
        Assert.Contains(messages, m => m.GetProperty("translationKey").GetString() == "execRowsAffected"
                                       && m.GetProperty("variables").GetProperty("n").GetString() == "3");
        Assert.Equal("execCompleted", messages[^1].GetProperty("translationKey").GetString());

        var progress = events.Last(e => e.Event == "progress").Data;
        Assert.Equal(2, progress.GetProperty("done").GetInt32());
        Assert.Equal(2, progress.GetProperty("total").GetInt32());

        var (name, finished) = events[^1];
        Assert.Equal("finished", name);
        Assert.True(finished.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task A_failing_script_reports_the_server_error_in_ssms_form()
    {
        var (runId, _) = await CompareAsync("dev01");

        (await ExecuteAsync(runId, "FAIL")).EnsureSuccessStatusCode();
        var events = await ExecutionEventsAsync(runId);

        var error = events.First(e => e.Event == "message" && e.Data.GetProperty("kind").GetString() == "error").Data;
        Assert.Equal(2714, error.GetProperty("number").GetInt32());
        Assert.Equal(16, error.GetProperty("level").GetInt32());
        Assert.Equal(3, error.GetProperty("line").GetInt32());
        Assert.False(events[^1].Data.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task Only_one_script_runs_at_a_time_and_a_run_can_be_stopped()
    {
        var (runId, _) = await CompareAsync("dev01");

        (await ExecuteAsync(runId, "SLOW")).EnsureSuccessStatusCode();
        var second = await ExecuteAsync(runId, "PRINT 'again'");
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        (await _client.PostAsync($"/api/runs/{runId}/execute/cancel", null)).EnsureSuccessStatusCode();
        var events = await ExecutionEventsAsync(runId);

        var finished = events[^1].Data;
        Assert.False(finished.GetProperty("success").GetBoolean());
        Assert.True(finished.GetProperty("cancelled").GetBoolean());
        Assert.Contains(events, e => e.Event == "message"
                                     && e.Data.GetProperty("translationKey").GetString() == "execCancelledRollback");

        // Once the first run has ended the next one may start.
        (await ExecuteAsync(runId, "PRINT 'again'")).EnsureSuccessStatusCode();
        await ExecutionEventsAsync(runId);
    }

    [Fact]
    public async Task An_empty_script_or_an_unknown_run_is_refused()
    {
        var (runId, _) = await CompareAsync("dev01");

        Assert.Equal(HttpStatusCode.BadRequest, (await ExecuteAsync(runId, "  ")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ExecuteAsync("nope", "SELECT 1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/nope/execute/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"/api/runs/{runId}/execute/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Comparison_options_from_the_settings_reach_the_comparison()
    {
        var options = new CompareOptionsDto(IgnoreWhitespace: false, IgnoreColumnOrder: true, CaseSensitiveNames: true, MaxQueries: 3);
        var response = await _client.PostAsJsonAsync("/api/compare", new CompareRequest(
            new ConnectionDto("settings01", "Sales"), new ConnectionDto("prod01", "Sales"), options));
        response.EnsureSuccessStatusCode();

        using var timeout = new CancellationTokenSource(Wait);
        while (!_factory.Compare.Calls.Any(c => c.Source.Contains("settings01")))
            await Task.Delay(10, timeout.Token);

        var call = _factory.Compare.Calls.Single(c => c.Source.Contains("settings01"));
        Assert.False(call.Options.Normalization.IgnoreWhitespace);
        Assert.True(call.Options.IgnoreColumnOrder);
        Assert.True(call.Options.CaseSensitiveNames);
        Assert.Equal(3, call.MaxQueries);
    }
}
