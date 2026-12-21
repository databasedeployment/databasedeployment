using System.Diagnostics;
using System.Runtime.CompilerServices;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Jobs;

/// <summary>Compares one job. The CLI passes the real comparison, tests a fake.</summary>
public delegate Task<CompareResult> CompareJobAsync(ComparisonJob job, CancellationToken ct);

/// <summary>
/// Runs the selected jobs in parallel and hands out each result as soon as its job finishes.
///
/// The results are streamed instead of collected with Task.WhenAll: when one of seven layers takes
/// thirty seconds, the other six should not wait for it. The number of jobs running at the same
/// time is limited, and how many catalog queries they open together is limited by the
/// <see cref="Extraction.ExtractionGate"/> the caller shares between them.
/// </summary>
public static class ComparisonRunner
{
    public const int DefaultParallelJobs = 4;

    /// <summary>Results in the order the jobs finish. A failed job is a result with an error, it does not stop the others.</summary>
    public static async IAsyncEnumerable<JobResult> RunAsync(
        IReadOnlyList<ComparisonJob> jobs,
        CompareJobAsync compare,
        int maxParallelJobs = DefaultParallelJobs,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelJobs, 1);
        if (jobs.Count == 0) yield break;

        // Cancelled when the caller stops reading early, so jobs that did not finish do not keep running.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var slots = new SemaphoreSlim(maxParallelJobs, maxParallelJobs);
        var tasks = jobs.Select(job => RunOneAsync(job, compare, slots, stop.Token)).ToList();

        try
        {
            var pending = new HashSet<Task<JobResult>>(tasks);
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(ct);
                pending.Remove(completed);
                yield return await completed;
            }
        }
        finally
        {
            // The slots must outlive every job that uses them.
            stop.Cancel();
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception)
            {
                // Only jobs that were stopped can end here, with a cancellation or with whatever error
                // the stop caused on the connection. Nobody reads their results any more.
            }
        }
    }

    /// <summary>The stream is in completion order. Reports list the jobs in the order they were selected.</summary>
    public static IReadOnlyList<JobResult> Order(IReadOnlyList<ComparisonJob> jobs, IEnumerable<JobResult> results)
    {
        var position = new Dictionary<ComparisonJob, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < jobs.Count; i++) position.TryAdd(jobs[i], i);

        return [.. results.OrderBy(r => position.GetValueOrDefault(r.Job, int.MaxValue))];
    }

    private static async Task<JobResult> RunOneAsync(
        ComparisonJob job, CompareJobAsync compare, SemaphoreSlim slots, CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        try
        {
            // The duration starts when the job gets a slot, waiting for one is not part of it.
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var comparison = await compare(job, ct);
                return new JobResult(job, comparison, null, stopwatch.Elapsed);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One unreachable layer must not cost the results of all the others.
                return new JobResult(job, null, ex.Message.Split('\n')[0].Trim(), stopwatch.Elapsed) { Exception = ex };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A cancelled query may surface as a SQL error. It is still a cancellation.
                throw new OperationCanceledException("The comparison was cancelled.", ex, ct);
            }
        }
        finally
        {
            slots.Release();
        }
    }
}
