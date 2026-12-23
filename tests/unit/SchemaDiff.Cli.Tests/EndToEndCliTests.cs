using System.Text.Json;
using SchemaDiff.Core.Execution;

namespace SchemaDiff.Cli.Tests;

/// <summary>
/// The whole deployment cycle through the command line, on private copies of the fixtures:
/// compare, script in safe mode with a rollback, apply, compare again, roll back and compare with
/// an untouched copy of the target. Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public sealed class EndToEndCliTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"schemadiff-e2e-{Guid.NewGuid():N}");

    public EndToEndCliTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string File(string name) => Path.Combine(_directory, name);

    private string[] _options = [];

    private async Task<(int Code, string Out, string Error)> Cli(params string[] args)
    {
        var (console, output, error) = Fixtures.Console();
        var code = await new CliApp(console).RunAsync([.. args, .. _options]);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task ApplyAsync(string connectionString, string path)
    {
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(connectionString, await System.IO.File.ReadAllTextAsync(path), run, CancellationToken.None);
        Assert.True(run.Success, $"{Path.GetFileName(path)} failed: " +
            string.Join(Environment.NewLine, run.MessagesFrom(0).Where(m => m.Kind is "error" or "fail").Select(m => m.Text)));
    }

    /// <summary>schema.name of every difference in a JSON report.</summary>
    private static async Task<SortedSet<string>> DifferencesAsync(string reportPath)
    {
        using var json = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(reportPath));
        return new SortedSet<string>(
            json.RootElement.GetProperty("differences").EnumerateArray()
                .Select(d => $"{d.GetProperty("objectType").GetString()} {d.GetProperty("schema").GetString()}.{d.GetProperty("name").GetString()}"),
            StringComparer.OrdinalIgnoreCase);
    }

    private static (LiveDatabase Source, LiveDatabase Target, LiveDatabase Original) Copies(string pair) => pair switch
    {
        "layers" => (LiveDatabase.Layers("DEV", "e2e_layers_dev"), LiveDatabase.Layers("PROD", "e2e_layers_prod"),
            LiveDatabase.Layers("PROD", "e2e_layers_orig")),
        _ => (LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", "e2e_basic_dev"),
            LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "e2e_basic_prod"),
            LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "e2e_basic_orig")),
    };

    [SkippableTheory]
    [InlineData("basic")]
    [InlineData("layers")]
    public async Task Compare_script_apply_and_roll_back(string pair)
    {
        LiveDatabase.Server();
        // A column added by ALTER TABLE goes to the end. The basic pair adds one in the middle, so
        // it is compared without column order, as a deployment can only reach that.
        if (pair == "basic") _options = ["--ignore-column-order"];
        var (source, target, original) = Copies(pair);
        using var _ = source;
        using var __ = target;
        using var ___ = original;

        // 1. The pair differs.
        var before = await Cli("compare", "-s", source.ConnectionString, "-t", target.ConnectionString,
            "--report", "json", "--out", File("before.json"));
        Assert.True(before.Code == CliApp.DifferencesFound, before.Error);
        Assert.NotEmpty(await DifferencesAsync(File("before.json")));

        // 2. Safe mode script with its rollback.
        var script = await Cli("script", "-s", source.ConnectionString, "-t", target.ConnectionString,
            "-o", File("deploy.sql"), "--rollback", File("rollback.sql"));
        Assert.True(script.Code == CliApp.DifferencesFound, script.Error);
        Assert.Contains("Safe mode      : on", script.Out);

        // 3. Apply it. What is left over is exactly what safe mode held back.
        await ApplyAsync(target.ConnectionString, File("deploy.sql"));
        var after = await Cli("compare", "-s", source.ConnectionString, "-t", target.ConnectionString,
            "--report", "json", "--out", File("after.json"));
        Assert.NotEqual(CliApp.Failed, after.Code);
        var remaining = await DifferencesAsync(File("after.json"));
        var heldBack = HeldBackTables(script.Out);
        Assert.Equal(heldBack, remaining);

        // 4. Roll back. The target is the same as an untouched copy of it.
        await ApplyAsync(target.ConnectionString, File("rollback.sql"));
        var restored = await Cli("compare", "-s", original.ConnectionString, "-t", target.ConnectionString, "-d", "100");
        Assert.True(restored.Code == CliApp.Completed, restored.Out + restored.Error);
    }

    /// <summary>The tables named in the "Held back" block of the script summary, as "Table schema.name".</summary>
    private static SortedSet<string> HeldBackTables(string output)
    {
        var tables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var inBlock = false;
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("  Held back", StringComparison.Ordinal)) { inBlock = true; continue; }
            if (!inBlock) continue;
            if (!line.StartsWith("      Table [", StringComparison.Ordinal)) break;
            var name = line["      Table ".Length..line.IndexOf(' ', "      Table ".Length)];
            tables.Add("Table " + name.Replace("[", string.Empty).Replace("]", string.Empty));
        }
        return tables;
    }
}
