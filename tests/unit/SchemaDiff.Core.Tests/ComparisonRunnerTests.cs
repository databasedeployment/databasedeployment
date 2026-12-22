using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

public sealed class ComparisonRunnerTests
{
    private const string Conn = "Server=srv;Database=Db;Integrated Security=true";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static ComparisonJob Job(string name) => new(name, Conn, Conn);

    private static CompareResult Result(string database) => new()
    {
        Source = Database(database, []),
        Target = Database(database, []),
        Differences = [],
    };

    [Fact]
    public async Task A_result_is_handed_out_while_slower_jobs_still_run()
    {
        var slow = new TaskCompletionSource<CompareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct) =>
            job.Name == "Slow" ? slow.Task.WaitAsync(ct) : Task.FromResult(Result(job.Name));

        await using var results = ComparisonRunner.RunAsync([Job("Slow"), Job("Fast")], Compare, 2)
            .GetAsyncEnumerator();

        Assert.True(await results.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.Equal("Fast", results.Current.Name);
        Assert.False(slow.Task.IsCompleted);

        slow.SetResult(Result("Slow"));
        Assert.True(await results.MoveNextAsync());
        Assert.Equal("Slow", results.Current.Name);
        Assert.False(await results.MoveNextAsync());
    }

    [Fact]
    public async Task Jobs_beyond_the_limit_wait_for_a_free_slot()
    {
        var started = new List<string>();
        var release = new TaskCompletionSource<CompareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct)
        {
            lock (started) started.Add(job.Name);
            return job.Name == "A" ? release.Task.WaitAsync(ct) : Task.FromResult(Result(job.Name));
        }

        await using var results = ComparisonRunner.RunAsync([Job("A"), Job("B"), Job("C")], Compare, 1)
            .GetAsyncEnumerator();
        var first = results.MoveNextAsync().AsTask();
        await Task.Delay(50);

        Assert.Equal(["A"], started);
        Assert.False(first.IsCompleted);

        release.SetResult(Result("A"));
        Assert.True(await first.WaitAsync(Limit));
        Assert.Equal("A", results.Current.Name);
        var names = new List<string>();
        while (await results.MoveNextAsync()) names.Add(results.Current.Name);
        Assert.Equal(["B", "C"], names);
        Assert.Equal(["A", "B", "C"], started);
    }

    [Fact]
    public async Task A_failed_job_becomes_a_result_and_the_others_still_run()
    {
        Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct) => job.Name == "Broken"
            ? throw new InvalidOperationException("Login failed for user 'x'.\nsecond line")
            : Task.FromResult(Result(job.Name));

        var results = new List<JobResult>();
        await foreach (var result in ComparisonRunner.RunAsync([Job("Broken"), Job("Sales")], Compare)) results.Add(result);

        var broken = Assert.Single(results, r => !r.Succeeded);
        Assert.Equal("Login failed for user 'x'.", broken.Error);
        Assert.IsType<InvalidOperationException>(broken.Exception);
        Assert.False(broken.HasDifferences);
        Assert.Single(results, r => r.Succeeded);
    }

    [Fact]
    public async Task A_timeout_inside_a_job_is_an_error_not_a_cancellation()
    {
        Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct) =>
            Task.FromException<CompareResult>(new TaskCanceledException("A query timed out."));

        var results = new List<JobResult>();
        await foreach (var result in ComparisonRunner.RunAsync([Job("Sales")], Compare)) results.Add(result);

        Assert.Equal("A query timed out.", Assert.Single(results).Error);
    }

    [Fact]
    public async Task Cancelling_the_run_stops_every_job()
    {
        using var cancel = new CancellationTokenSource();
        var cancelled = 0;
        async Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                // A cancelled SQL query surfaces as an error, it must still count as a cancellation.
                throw new InvalidOperationException("Operation cancelled by user.");
            }
            return Result(job.Name);
        }

        var run = Task.Run(async () =>
        {
            await foreach (var _ in ComparisonRunner.RunAsync([Job("A"), Job("B")], Compare, 2, cancel.Token)) { }
        });
        await Task.Delay(50);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit));
        Assert.Equal(2, cancelled);
    }

    [Fact]
    public async Task Leaving_the_loop_early_stops_the_jobs_that_did_not_finish()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct)
        {
            if (job.Name == "Fast") return Result(job.Name);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                stopped.TrySetResult();
            }
            return Result(job.Name);
        }

        await foreach (var _ in ComparisonRunner.RunAsync([Job("Hanging"), Job("Fast")], Compare)) break;

        Assert.True(stopped.Task.IsCompleted);
    }

    [Fact]
    public void Order_restores_the_selection_order()
    {
        ComparisonJob[] jobs = [Job("C"), Job("A"), Job("B")];
        JobResult[] finished = [.. new[] { 1, 2, 0 }.Select(i => new JobResult(jobs[i], Result(jobs[i].Name), null, TimeSpan.Zero))];

        Assert.Equal(["C", "A", "B"], ComparisonRunner.Order(jobs, finished).Select(r => r.Name));
    }

    [Fact]
    public async Task No_jobs_give_no_results_and_a_limit_below_one_is_refused()
    {
        Task<CompareResult> Compare(ComparisonJob job, CancellationToken ct) => Task.FromResult(Result(job.Name));

        await foreach (var _ in ComparisonRunner.RunAsync([], Compare)) Assert.Fail("No result expected.");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (var _ in ComparisonRunner.RunAsync([Job("A")], Compare, 0)) { }
        });
    }

    [Fact]
    public void A_job_with_differences_says_so()
    {
        var job = Job("Sales");
        var equal = new JobResult(job, Result("Sales"), null, TimeSpan.Zero);
        var changed = new JobResult(job, new CompareResult
        {
            Source = Database("Sales", []),
            Target = Database("Sales", []),
            Differences = [new ObjectDiff(Table("Invoice"), DiffKind.Added, [])],
        }, null, TimeSpan.Zero);

        Assert.False(equal.HasDifferences);
        Assert.True(changed.HasDifferences);
    }
}
