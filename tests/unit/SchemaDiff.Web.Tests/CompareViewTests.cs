using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Web.Tests;

/// <summary>
/// The data behind the compare view: the change tree in the result, rename candidates, objects that
/// could not be compared and the detail endpoint that returns both definitions of one object.
/// </summary>
public sealed class CompareViewTests : IClassFixture<WebAppFactory>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;

    public CompareViewTests(WebAppFactory factory) => _client = factory.CreateClient();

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

    private static JsonElement Change(JsonElement result, string name) =>
        result.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private Task<HttpResponseMessage> DetailAsync(string runId, string type, string schema, string name) =>
        _client.GetAsync($"/api/runs/{runId}/detail?type={Uri.EscapeDataString(type)}&schema={schema}&name={name}");

    [Fact]
    public async Task An_added_object_lists_what_it_contains()
    {
        var (_, result) = await CompareAsync();

        var client = Change(result, "Client");
        Assert.Equal("Add", client.GetProperty("action").GetString());
        Assert.Equal(["Id", "Code"], client.GetProperty("children").EnumerateArray()
            .Where(c => c.GetProperty("category").GetString() == "Columns")
            .Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Unreadable_objects_are_indeterminate_with_their_reason()
    {
        var (_, result) = await CompareAsync();

        var secret = Change(result, "Secret");
        Assert.Equal("Indeterminate", secret.GetProperty("action").GetString());
        Assert.Equal("the module is encrypted", secret.GetProperty("note").GetString());
        Assert.Empty(secret.GetProperty("children").EnumerateArray());
        Assert.Equal(1, result.GetProperty("indeterminateCount").GetInt32());
    }

    [Fact]
    public async Task Tables_with_the_same_columns_are_offered_as_a_rename()
    {
        var (_, result) = await CompareAsync();

        var rename = Assert.Single(result.GetProperty("renames").EnumerateArray());
        Assert.Equal("Table", rename.GetProperty("objectType").GetString());
        Assert.Equal("Account", rename.GetProperty("removedName").GetString());
        Assert.Equal("Client", rename.GetProperty("addedName").GetString());
        Assert.Equal("identical column structure", rename.GetProperty("basis").GetString());
    }

    [Fact]
    public async Task A_plain_result_has_no_renames()
    {
        var (_, result) = await CompareAsync("dev01");

        Assert.Empty(result.GetProperty("renames").EnumerateArray());
    }

    [Fact]
    public async Task Detail_returns_both_definitions_of_a_changed_object()
    {
        var (runId, _) = await CompareAsync();

        var response = await DetailAsync(runId, "Table", "dbo", "Customer");

        response.EnsureSuccessStatusCode();
        var detail = await response.Content.ReadFromJsonAsync<ObjectDetailDto>();
        Assert.Equal("Table", detail!.ObjectType);
        Assert.Contains("[Phone] varchar(32)", detail.SourceScript);
        Assert.DoesNotContain("Phone", detail.TargetScript);
        Assert.Contains("Phone varchar(32)", detail.SourceText);
        Assert.Null(detail.SourceUnreadable);
        Assert.Null(detail.TargetUnreadable);
    }

    [Fact]
    public async Task Detail_of_an_added_object_has_no_target_side()
    {
        var (runId, _) = await CompareAsync();

        var detail = await (await DetailAsync(runId, "View", "dbo", "NewView")).Content.ReadFromJsonAsync<ObjectDetailDto>();

        Assert.Equal("CREATE VIEW dbo.NewView AS SELECT 1 AS One", detail!.SourceScript);
        Assert.Null(detail.TargetScript);
        Assert.Null(detail.TargetText);
    }

    [Fact]
    public async Task Detail_of_an_unreadable_object_says_why()
    {
        var (runId, _) = await CompareAsync();

        var detail = await (await DetailAsync(runId, "Procedure", "dbo", "Secret")).Content.ReadFromJsonAsync<ObjectDetailDto>();

        Assert.Equal("the module is encrypted", detail!.SourceUnreadable);
        Assert.Equal("the module is encrypted", detail.TargetUnreadable);
    }

    [Theory]
    [InlineData("Table", "dbo", "Nowhere")]
    [InlineData("No Such Type", "dbo", "Customer")]
    [InlineData("View", "dbo", "Customer")]
    public async Task Detail_of_an_object_that_is_on_neither_side_is_not_found(string type, string schema, string name)
    {
        var (runId, _) = await CompareAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await DetailAsync(runId, type, schema, name)).StatusCode);
    }

    [Fact]
    public async Task Detail_needs_a_type_and_a_name()
    {
        var (runId, _) = await CompareAsync();

        var response = await _client.GetAsync($"/api/runs/{runId}/detail?schema=dbo&name=Customer");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Detail_of_an_unknown_or_unfinished_run_is_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await DetailAsync("nope", "Table", "dbo", "Customer")).StatusCode);

        var response = await _client.PostAsJsonAsync("/api/compare", new CompareRequest(
            new ConnectionDto("slow-detail", "Sales"), new ConnectionDto("prod01", "Sales"), null));
        var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;

        Assert.Equal(HttpStatusCode.NotFound, (await DetailAsync(runId, "Table", "dbo", "Customer")).StatusCode);
        await _client.PostAsync($"/api/runs/{runId}/cancel", null);
    }

    [Fact]
    public async Task Detail_is_gone_once_the_tab_released_its_session()
    {
        var (runId, _) = await CompareAsync();
        await _client.PostAsync($"/api/runs/{runId}/dispose", null);

        Assert.Equal(HttpStatusCode.NotFound, (await DetailAsync(runId, "Table", "dbo", "Customer")).StatusCode);
    }

    [Fact]
    public void Every_object_type_label_resolves_back_to_its_kind()
    {
        foreach (var kind in Enum.GetValues<ObjectKind>().Where(k => k != ObjectKind.Unknown))
            Assert.Equal(kind, ObjectKindLabels.Resolve(ObjectKindLabels.Display(kind)));
    }
}
