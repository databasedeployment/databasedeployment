using System.Text.RegularExpressions;

namespace SchemaDiff.Web.Tests;

/// <summary>
/// The connect dialog is a static page. These tests check that it is served, that it has the fields
/// of the dialog and that every string it uses exists in English and in Turkish.
/// </summary>
public sealed partial class ConnectDialogPageTests : IClassFixture<WebAppFactory>
{
    private readonly HttpClient _client;

    public ConnectDialogPageTests(WebAppFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task The_root_serves_the_page_with_the_connect_dialog()
    {
        var html = await _client.GetStringAsync("/");

        Assert.Contains("id=\"connDialog\"", html);
        Assert.Contains("<script src=\"localization.js\"></script>", html);
        Assert.Contains("<script src=\"app.js\"></script>", html);
    }

    [Theory]
    [InlineData("/app.js", "text/javascript")]
    [InlineData("/localization.js", "text/javascript")]
    [InlineData("/styles.css", "text/css")]
    public async Task Static_files_are_served_and_always_revalidated(string url, string mediaType)
    {
        var response = await _client.GetAsync(url);

        response.EnsureSuccessStatusCode();
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-cache", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("cServer")]
    [InlineData("cAuth")]
    [InlineData("cUser")]
    [InlineData("cPass")]
    [InlineData("cRemember")]
    [InlineData("cDatabase")]
    [InlineData("cEncrypt")]
    [InlineData("cTrust")]
    [InlineData("connTest")]
    [InlineData("recentList")]
    public async Task The_dialog_has_every_connection_field(string id)
    {
        var html = await _client.GetStringAsync("/");

        Assert.Contains($"id=\"{id}\"", html);
    }

    [Fact]
    public async Task The_dialog_offers_both_authentication_modes()
    {
        var html = await _client.GetStringAsync("/");

        Assert.Contains("<option value=\"Windows\"", html);
        Assert.Contains("<option value=\"SqlLogin\"", html);
    }

    [Fact]
    public async Task The_dialog_asks_the_backend_which_methods_it_may_offer()
    {
        var script = await _client.GetStringAsync("/app.js");

        Assert.Contains("fetch('/api/connections/capabilities')", script);
        Assert.Contains("supportedAuth(existing?.authentication)", script);
        Assert.Contains("supportedAuth(item.authentication)", script);
    }

    [Fact]
    public async Task A_database_list_for_outdated_details_is_dropped()
    {
        var script = await _client.GetStringAsync("/app.js");

        Assert.Contains("const outdated = () => sig !== dbLoadingSig;", script);
        Assert.Contains("if (outdated()) return false;", script);
        Assert.Contains("if (sig === dbLoadingSig || sig === dbLoadedSig) return;", script);
    }

    [Fact]
    public async Task Escape_closes_the_dialog_wherever_the_focus_is()
    {
        var script = await _client.GetStringAsync("/app.js");

        // Safari does not focus a clicked button, so a handler on the dialog itself would miss the key.
        Assert.Contains("else if (!$('connDialog').hidden) closeConnect();", script);
    }

    [Fact]
    public async Task The_unsupported_method_message_of_the_backend_is_translated()
    {
        var localization = await _client.GetStringAsync("/localization.js");

        Assert.Contains($"'{ConnectionCapabilities.UnsupportedMethod}': 'windowsAuthOnly'", localization);
    }

    [Theory]
    [InlineData("compareBtn")]
    [InlineData("workspace")]
    [InlineData("tree")]
    [InlineData("typeFilter")]
    [InlineData("search")]
    [InlineData("renameWrap")]
    [InlineData("defBody")]
    [InlineData("prevDiff")]
    [InlineData("nextDiff")]
    [InlineData("showCanonical")]
    [InlineData("loadingBox")]
    [InlineData("cancelBtn")]
    public async Task The_page_has_the_compare_view(string id)
    {
        var html = await _client.GetStringAsync("/");

        Assert.Contains($"id=\"{id}\"", html);
    }

    [Fact]
    public async Task The_compare_view_uses_the_run_endpoints()
    {
        var html = await _client.GetStringAsync("/");
        var script = await _client.GetStringAsync("/app.js");

        Assert.Contains("<script src=\"diffview.js\"></script>", html);
        Assert.Contains("new EventSource(`/api/runs/${data.runId}/events`)", script);
        Assert.Contains("/api/runs/${state.runId}/detail?", script);
        Assert.Contains("navigator.sendBeacon(`/api/runs/${state.runId}/dispose`)", script);
        Assert.Contains("/api/runs/${state.runId}/touch", script);
        Assert.Contains("/api/runs/${state.runId}/cancel", script);
    }

    [Fact]
    public async Task The_diff_helpers_are_served()
    {
        var script = await _client.GetStringAsync("/diffview.js");

        Assert.Contains("function alignLines(", script);
        Assert.Contains("function hunkStarts(", script);
        Assert.Contains("function highlightLines(", script);
    }

    [Fact]
    public async Task Every_object_type_has_a_turkish_label()
    {
        var localization = await _client.GetStringAsync("/localization.js");

        foreach (var kind in Enum.GetValues<SchemaDiff.Core.Model.ObjectKind>())
        {
            var label = SchemaDiff.Core.Model.ObjectKindLabels.Display(kind);
            Assert.True(localization.Contains($"'{label}': '") || localization.Contains($" {label}: '"),
                $"No Turkish label for {label}");
        }
    }

    [Fact]
    public async Task Every_string_of_the_page_exists_in_english_and_turkish()
    {
        var html = await _client.GetStringAsync("/");
        var script = await _client.GetStringAsync("/app.js");
        var localization = await _client.GetStringAsync("/localization.js");

        var english = Keys(Block(localization, "en"));
        var turkish = Keys(Block(localization, "tr"));
        var used = UsedInHtml().Matches(html).Select(m => m.Groups[1].Value)
            .Concat(UsedInScript().Matches(script).Select(m => m.Groups[1].Value))
            .ToHashSet();

        Assert.NotEmpty(used);
        Assert.Empty(used.Except(english));
        Assert.Equal(english.Order(), turkish.Order());
    }

    [Fact]
    public async Task Only_the_language_and_the_comparison_settings_are_kept_in_browser_storage()
    {
        var script = await _client.GetStringAsync("/app.js");

        // Connections and passwords never go to browser storage, only these two preferences do.
        var written = WrittenSetting().Matches(script).Select(m => m.Groups[1].Value).Distinct().Order();
        Assert.Equal(["lang", "options"], written);
        Assert.Single(SetItem().Matches(script));
    }

    [Theory]
    [InlineData("execNoStatements")]
    [InlineData("execRowAffected")]
    [InlineData("execRowsAffected")]
    [InlineData("execCompleted")]
    [InlineData("execCompletionTime")]
    [InlineData("execFailedRollback")]
    [InlineData("execCancelledRollback")]
    public async Task Every_message_key_of_the_script_executor_is_translated(string key)
    {
        // The keys ScriptExecutor puts on its own messages. They must exist in both languages.
        var localization = await _client.GetStringAsync("/localization.js");

        Assert.Equal(2, Regex.Matches(localization, $@"\b{key}: '").Count);
    }

    [Theory]
    [InlineData("scriptBtn")]
    [InlineData("settingsBtn")]
    [InlineData("settingsDialog")]
    [InlineData("riskWrap")]
    [InlineData("safeMode")]
    [InlineData("scriptDialog")]
    [InlineData("scriptSafe")]
    [InlineData("execMessages")]
    [InlineData("runBtn")]
    [InlineData("confirmDialog")]
    [InlineData("execCancelBtn")]
    public async Task The_page_has_the_risk_settings_and_script_views(string id)
    {
        var html = await _client.GetStringAsync("/");

        Assert.Contains($"id=\"{id}\"", html);
    }

    [Fact]
    public async Task The_script_view_uses_the_script_and_execution_endpoints()
    {
        var script = await _client.GetStringAsync("/app.js");

        Assert.Contains("/api/runs/${state.runId}/script", script);
        Assert.Contains("/api/runs/${state.runId}/execute`", script);
        Assert.Contains("new EventSource(`/api/runs/${state.runId}/execute/events`)", script);
        Assert.Contains("/api/runs/${state.runId}/execute/cancel", script);
    }

    [Fact]
    public async Task Every_comparison_option_of_the_backend_is_in_the_settings_panel()
    {
        var script = await _client.GetStringAsync("/app.js");

        foreach (var property in typeof(CompareOptionsDto).GetProperties())
        {
            var name = char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
            Assert.Contains($"{name}: ", script);
        }
    }

    private static string Block(string localization, string language)
    {
        var start = localization.IndexOf($"  {language}: {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No '{language}' block in localization.js");
        var end = localization.IndexOf("\n  },", start, StringComparison.Ordinal);
        return localization[start..end];
    }

    private static HashSet<string> Keys(string block) =>
        [.. DictionaryKey().Matches(block).Select(m => m.Groups[1].Value)];

    [GeneratedRegex("""data-i18n(?:-title|-ph|-aria)?="(\w+)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex UsedInHtml();

    [GeneratedRegex(@"(?:\bt\(|key: )'(\w+)'")]
    private static partial Regex UsedInScript();

    [GeneratedRegex(@"(?<![\w.{])(\w+): '")]
    private static partial Regex DictionaryKey();

    [GeneratedRegex(@"writeSetting\('(\w+)'")]
    private static partial Regex WrittenSetting();

    [GeneratedRegex(@"localStorage\.setItem\(")]
    private static partial Regex SetItem();
}
