using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Web.Tests;

/// <summary>
/// Stands in for the real comparison. The source server name decides what happens:
/// "fails" throws, a name starting with "slow" reports some progress and then waits until it is
/// cancelled, "rich" adds a possible rename and an unreadable procedure to the result, anything else
/// returns a small result right away.
/// </summary>
public sealed class FakeCompare
{
    public ManualClock Clock { get; } = new();

    public ConcurrentQueue<(string Source, string Target, SnapshotOptions Options, int MaxQueries)> Calls { get; } = new();

    public ConcurrentQueue<(string ConnectionString, string Sql)> Scripts { get; } = new();

    /// <summary>
    /// Stands in for running a script. A script containing FAIL ends with a SQL Server error,
    /// one containing SLOW runs until it is cancelled, anything else completes in two batches.
    /// </summary>
    public async Task RunScriptAsync(string connectionString, string sql, ExecutionRun run, CancellationToken ct)
    {
        Scripts.Enqueue((connectionString, sql));
        run.SetTotal(2);

        if (sql.Contains("FAIL", StringComparison.Ordinal))
        {
            run.Push(new ExecutionMessage("error", "There is already an object named 'Customer' in the database.", 2714, 16, 6, 3));
            run.Push(ExecutionMessage.App("fail", "The run failed.", "execFailedRollback"));
            run.Complete(success: false);
            return;
        }

        if (sql.Contains("SLOW", StringComparison.Ordinal))
        {
            run.Push(ExecutionMessage.Info("first batch"));
            run.BatchDone();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                run.Push(ExecutionMessage.App("fail", "The run was stopped.", "execCancelledRollback"));
                run.Complete(success: false);
            }
            return;
        }

        run.Push(ExecutionMessage.App("rows", "(3 rows affected)", "execRowsAffected", new() { ["n"] = "3" }));
        run.BatchDone();
        run.BatchDone();
        run.Push(ExecutionMessage.App("done", "Commands completed successfully.", "execCompleted"));
        run.Complete(success: true);
    }

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _cancelled = new(StringComparer.Ordinal);

    /// <summary>Completes when the slow comparison of the given source server noticed that it was cancelled.</summary>
    public Task Cancelled(string server) => CancelSignal(server).Task;

    private TaskCompletionSource CancelSignal(string server) =>
        _cancelled.GetOrAdd(server, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public async Task<CompareResult> RunAsync(
        string source, string target, SnapshotOptions options, ExtractionGate gate, CompareProgress progress,
        CancellationToken ct)
    {
        Calls.Enqueue((source, target, options, gate.MaxConcurrent));

        var server = new SqlConnectionStringBuilder(source).DataSource;
        switch (server)
        {
            case "fails":
                throw new InvalidOperationException("Login failed for user 'deployer'.\nSecond line of the error.");

            case not null when server.StartsWith("slow", StringComparison.Ordinal):
                progress.EnterPhase(ComparePhase.Extracting);
                progress.AddQueries(4);
                progress.QueryCompleted();
                progress.QueryCompleted();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    CancelSignal(server).TrySetResult();
                    throw;
                }
                break;
        }

        progress.EnterPhase(ComparePhase.Done);
        return Result(rich: server == "rich");
    }

    private static ColumnInfo Column(string name, string type, short length = 4) =>
        new(name, "sys", type, length, 0, 0, IsNullable: true, null, false, false, null);

    private static CompareResult Result(bool rich)
    {
        static ObjectSnapshot Obj(string name, ObjectKind kind, UInt128 hash) =>
            new() { Key = new ObjectKey("dbo", name, kind), Hash = hash };

        static DatabaseSnapshot Db(string name, params ObjectSnapshot[] objects)
        {
            var dict = new Dictionary<ObjectKey, ObjectSnapshot>(ObjectKeyComparer.CaseInsensitive);
            foreach (var o in objects) dict[o.Key] = o;
            return new DatabaseSnapshot { Server = "srv", Database = name, Objects = dict };
        }

        // The source has an extra Phone column. Scripts and canonical texts feed the definitions panel.
        var changed = Obj("Customer", ObjectKind.Table, 2);
        changed.Parts["columns"] = 20;
        changed.PartCanonical["columns"] = "Id int|Name nvarchar|Phone varchar";
        changed.Columns = [Column("Id", "int"), Column("Name", "nvarchar", 100), Column("Phone", "varchar", 32)];
        changed.Canonical = "TABLE [dbo].[Customer] (Id int, Name nvarchar(50), Phone varchar(32))";
        changed.DisplayScript = "CREATE TABLE [dbo].[Customer] (\n  [Id] int,\n  [Name] nvarchar(50),\n  [Phone] varchar(32)\n);";
        var before = Obj("Customer", ObjectKind.Table, 1);
        before.Parts["columns"] = 10;
        before.PartCanonical["columns"] = "Id int|Name nvarchar";
        before.Columns = [Column("Id", "int"), Column("Name", "nvarchar", 100)];
        before.Canonical = "TABLE [dbo].[Customer] (Id int, Name nvarchar(50))";
        before.DisplayScript = "CREATE TABLE [dbo].[Customer] (\n  [Id] int,\n  [Name] nvarchar(50)\n);";

        var newView = Obj("NewView", ObjectKind.View, 3);
        newView.DisplayScript = "CREATE VIEW dbo.NewView AS SELECT 1 AS One";

        var source = Db("Sales", changed, newView, Obj("Same", ObjectKind.Procedure, 4));
        var target = Db("Sales", before, Obj("OldProc", ObjectKind.Procedure, 5), Obj("Same", ObjectKind.Procedure, 4));
        target.Report.Warnings.Add("row counts could not be read");

        if (rich)
        {
            // Client and Account share their column list, so they look like a rename.
            static ObjectSnapshot Renamed(string name)
            {
                var table = Obj(name, ObjectKind.Table, 9);
                table.PartCanonical["columns"] = "Id int|Code char";
                table.Columns = [Column("Id", "int"), Column("Code", "char", 3)];
                return table;
            }

            static ObjectSnapshot Encrypted(UInt128 hash) => new()
            {
                Key = new ObjectKey("dbo", "Secret", ObjectKind.Procedure),
                Hash = hash,
                Incomparable = true,
                IncomparableReason = "the module is encrypted",
            };

            source = Db("Sales", [.. source.Objects.Values, Renamed("Client"), Encrypted(7)]);
            target = Db("Sales", [.. target.Objects.Values, Renamed("Account"), Encrypted(8)]);
        }

        return SchemaComparer.Compare(source, target);
    }
}

/// <summary>A clock that only moves when a test moves it.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
