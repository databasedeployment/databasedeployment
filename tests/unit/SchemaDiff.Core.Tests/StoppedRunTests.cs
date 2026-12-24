using SchemaDiff.Core.Execution;

namespace SchemaDiff.Core.Tests;

/// <summary>A run that the user stops says so. It is not reported as an error of the script.</summary>
public class StoppedRunTests
{
    [SkippableFact]
    public async Task Stopping_a_statement_rolls_back_and_is_not_a_failure_of_the_script()
    {
        using var database = LiveDatabase.Create("stopped_run");
        using var stop = new CancellationTokenSource();
        var run = new ExecutionRun();
        const string sql = "BEGIN TRANSACTION;\nCREATE TABLE dbo.T (Id int);\nGO\nWAITFOR DELAY '00:00:30';\nGO\nCOMMIT;\n";

        var running = ScriptExecutor.RunAsync(database.ConnectionString, sql, run, stop.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(1.5));
        await running;

        var messages = run.MessagesFrom(0);
        Assert.False(run.Success);
        Assert.DoesNotContain(messages, m => m.Kind == "error");
        Assert.Contains(messages, m => m.TranslationKey == "execCancelledRollback");
        Assert.Equal(0, database.Scalar<int>("SELECT COUNT(*) FROM sys.tables;"));
    }
}
