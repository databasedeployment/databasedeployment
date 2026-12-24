using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Functions that a table calls in a computed column or a constraint are created before the table,
/// and the script sets the session options such tables and their indexes need.
/// </summary>
public class TableFunctionOrderTests
{
    private static ObjectKey Function(string name) => new("dbo", name, ObjectKind.ScalarFunction);

    private static ObjectSnapshot FunctionObj(string name, bool quotedIdentifier = true) =>
        Obj(Function(name), 1, $"CREATE FUNCTION [dbo].[{name}] () RETURNS int AS BEGIN RETURN 1 END",
            quotedIdentifier: quotedIdentifier);

    private static ObjectSnapshot TableObj(string name) =>
        Obj(Table(name), 2, $"CREATE TABLE [dbo].[{name}] ([Id] int NOT NULL);", columns: [Column("Id")]);

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    [Fact]
    public void A_function_used_by_a_new_table_is_created_before_it_and_only_once()
    {
        var source = Database("dev",
            [TableObj("Customer"), FunctionObj("Pad"), FunctionObj("Digits"), FunctionObj("Unrelated")],
            new() { [Table("Customer")] = [Function("Pad")], [Function("Pad")] = [Function("Digits")] });

        var script = DeploymentScriptBuilder.Build(SchemaComparer.Compare(source, Database("prod", [])));

        Assert.True(At(script.Sql, "CREATE FUNCTION [dbo].[Digits]") < At(script.Sql, "CREATE FUNCTION [dbo].[Pad]"));
        Assert.True(At(script.Sql, "CREATE FUNCTION [dbo].[Pad]") < At(script.Sql, "CREATE TABLE [dbo].[Customer]"));
        Assert.True(At(script.Sql, "CREATE TABLE [dbo].[Customer]") < At(script.Sql, "CREATE FUNCTION [dbo].[Unrelated]"));
        Assert.Equal(2, script.Sql.Split("CREATE FUNCTION [dbo].[Pad]").Length);
        Assert.Equal(4, script.Included.Count);
        Assert.Empty(script.OutOfScope);
    }

    [Fact]
    public void The_settings_of_such_a_function_do_not_reach_the_tables()
    {
        var source = Database("dev", [TableObj("Customer"), FunctionObj("Pad", quotedIdentifier: false)],
            new() { [Table("Customer")] = [Function("Pad")] });

        var sql = DeploymentScriptBuilder.Build(SchemaComparer.Compare(source, Database("prod", []))).Sql;

        var off = At(sql, "SET QUOTED_IDENTIFIER OFF;");
        var on = sql.IndexOf("SET QUOTED_IDENTIFIER ON;", off, StringComparison.Ordinal);
        Assert.InRange(on, off, At(sql, "CREATE TABLE [dbo].[Customer]"));
    }

    [Fact]
    public void The_script_sets_the_session_options_before_the_first_statement()
    {
        var sql = DeploymentScriptBuilder.Build(
            SchemaComparer.Compare(Database("dev", [TableObj("Customer")]), Database("prod", []))).Sql;

        Assert.True(At(sql, "USE [prod];") < At(sql, "SET QUOTED_IDENTIFIER ON;"));
        Assert.True(At(sql, "SET ANSI_NULLS ON;") < At(sql, "BEGIN TRANSACTION;"));
    }

    [SkippableFact]
    public async Task Tables_that_call_functions_deploy_to_an_empty_database()
    {
        using var dev = LiveDatabase.Create("function_order_dev");
        using var prod = LiveDatabase.Create("function_order_prod");
        dev.Execute("""
            CREATE TYPE dbo.PersonName FROM nvarchar(50) NOT NULL;
            GO
            CREATE FUNCTION dbo.PadNumber (@value int) RETURNS varchar(8) WITH SCHEMABINDING AS
            BEGIN RETURN RIGHT('00000000' + CONVERT(varchar(8), @value), 8) END;
            GO
            CREATE FUNCTION dbo.IsKnown (@value int) RETURNS bit AS BEGIN RETURN 1 END;
            GO
            CREATE FUNCTION dbo.DefaultRank () RETURNS int AS BEGIN RETURN 7 END;
            GO
            CREATE TABLE dbo.Account (
                Id int NOT NULL CONSTRAINT PK_Account PRIMARY KEY,
                Name dbo.PersonName NOT NULL,
                TableName sysname NOT NULL,
                Notes xml NULL,
                Number AS ('AC' + dbo.PadNumber(Id)),
                Doubled AS (Id * 2) PERSISTED,
                Rank int NOT NULL CONSTRAINT DF_Account_Rank DEFAULT (dbo.DefaultRank()),
                CONSTRAINT CK_Account_Known CHECK (dbo.IsKnown(Id) = 1));
            GO
            CREATE INDEX IX_Account_Doubled ON dbo.Account (Doubled);
            CREATE INDEX IX_Account_Filtered ON dbo.Account (Id) WHERE Id > 10;
            CREATE PRIMARY XML INDEX XIX_Account_Notes ON dbo.Account (Notes);
            """);
        var options = SnapshotOptions.Default with { KeepDisplayScripts = true };

        var before = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
        // sqlcmd connects with QUOTED_IDENTIFIER OFF, the script has to turn it on by itself.
        var sql = "SET QUOTED_IDENTIFIER OFF;\nGO\n" + DeploymentScriptBuilder.Build(before).Sql;
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(prod.ConnectionString, sql, run, CancellationToken.None);

        Assert.True(run.Success, string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => m.Text)));
        var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
        Assert.Empty(after.Differences);
    }
}
