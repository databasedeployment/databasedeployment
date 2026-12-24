using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Indexes of a view are written after CREATE VIEW and again after ALTER VIEW, because SQL Server
/// drops them when the view is altered.
/// </summary>
public class IndexedViewScriptTests
{
    private const string Definition = "CREATE VIEW [dbo].[V] WITH SCHEMABINDING AS SELECT [G] FROM [dbo].[T]";

    private static ObjectSnapshot IndexedView(int hash)
    {
        var view = Obj(View("V"), (UInt128)hash, Definition);
        view.IndexDefinitions =
        [
            new IndexDefinition("A_Second", false, false, false, "NONCLUSTERED", false, [new IndexKeyColumn("N", false)], [], null),
            new IndexDefinition("IX_V", false, false, true, "CLUSTERED", false, [new IndexKeyColumn("G", false)], [], null),
        ];
        return view;
    }

    [Theory]
    [InlineData(true, "CREATE VIEW [dbo].[V]")]
    [InlineData(false, "ALTER VIEW [dbo].[V]")]
    public void Indexes_follow_the_view_with_the_clustered_one_first(bool isNew, string statement)
    {
        var target = Database("prod", isNew ? [] : [Obj(View("V"), 2, Definition)]);

        var sql = DeploymentScriptBuilder.Build(SchemaComparer.Compare(Database("dev", [IndexedView(1)]), target)).Sql;

        var view = sql.IndexOf(statement, StringComparison.Ordinal);
        var clustered = sql.IndexOf("CREATE UNIQUE CLUSTERED INDEX [IX_V] ON [dbo].[V]", StringComparison.Ordinal);
        var second = sql.IndexOf("CREATE NONCLUSTERED INDEX [A_Second] ON [dbo].[V]", StringComparison.Ordinal);
        Assert.True(view >= 0 && view < clustered && clustered < second, sql);
    }

    [SkippableFact]
    public async Task An_indexed_view_deploys_changes_and_rolls_back()
    {
        const string table = "CREATE TABLE dbo.T (Id int NOT NULL CONSTRAINT PK_T PRIMARY KEY, G int NOT NULL);\nGO\n";
        const string view = "CREATE VIEW dbo.V WITH SCHEMABINDING AS SELECT G, COUNT_BIG(*) AS N FROM dbo.T GROUP BY G;\nGO\n";
        using var dev = LiveDatabase.Create("indexed_view_dev");
        using var prod = LiveDatabase.Create("indexed_view_prod");
        dev.Execute(table + view + """
            CREATE UNIQUE CLUSTERED INDEX IX_V ON dbo.V (G);
            CREATE INDEX IX_V_N ON dbo.V (N);
            EXEC sys.sp_addextendedproperty N'MS_Description', N'groups', N'SCHEMA', N'dbo', N'VIEW', N'V', N'INDEX', N'IX_V';
            """);
        var options = SnapshotOptions.Default with { KeepDisplayScripts = true };

        var empty = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
        var deployment = DeploymentScriptBuilder.Build(empty);
        var rollback = RollbackScriptBuilder.Build(empty, deployment).Sql;

        // To an empty database, then again after the target lost or changed an index, and after a new text.
        string[] changes =
        [
            "SELECT 1;",
            "DROP INDEX IX_V_N ON dbo.V;",
            "DROP INDEX IX_V_N ON dbo.V; CREATE INDEX IX_V_N ON dbo.V (N DESC);",
            "EXEC sys.sp_dropextendedproperty N'MS_Description', N'SCHEMA', N'dbo', N'VIEW', N'V', N'INDEX', N'IX_V';",
            // ALTER VIEW drops the indexes together with their descriptions.
            "ALTER VIEW dbo.V WITH SCHEMABINDING AS SELECT G, COUNT_BIG(*) AS N FROM dbo.T WHERE G > 1 GROUP BY G;",
        ];
        foreach (var change in changes)
        {
            prod.Execute(change);
            var before = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
            Assert.NotEmpty(before.Differences);
            var run = new ExecutionRun();
            await ScriptExecutor.RunAsync(prod.ConnectionString, DeploymentScriptBuilder.Build(before).Sql, run, CancellationToken.None);

            Assert.True(run.Success, string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => m.Text)));
            var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
            Assert.Empty(after.Differences);
        }

        // The view is bound to the table, so the rollback has to drop it first.
        var back = new ExecutionRun();
        await ScriptExecutor.RunAsync(prod.ConnectionString, rollback, back, CancellationToken.None);
        Assert.True(back.Success, string.Join(Environment.NewLine, back.MessagesFrom(0).Select(m => m.Text)));
        Assert.Equal(0, prod.Scalar<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0;"));
    }
}
