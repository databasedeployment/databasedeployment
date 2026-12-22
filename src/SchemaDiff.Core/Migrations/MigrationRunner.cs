using SchemaDiff.Core.Execution;

namespace SchemaDiff.Core.Migrations;

/// <summary>An applied migration whose file changed afterwards.</summary>
public sealed record ChecksumMismatch(MigrationFile File, string Recorded, string Current);

/// <summary>What the folder and the history say together.</summary>
/// <param name="Pending">Migrations to run, in version order: never applied, or applied and failed.</param>
/// <param name="Applied">Migrations that ran successfully and whose file is unchanged.</param>
/// <param name="Mismatches">Applied migrations whose file no longer has the recorded checksum.</param>
/// <param name="MissingFiles">Versions in the history whose file is gone from the folder.</param>
public sealed record MigrationPlan(
    IReadOnlyList<MigrationFile> Pending,
    IReadOnlyList<MigrationFile> Applied,
    IReadOnlyList<ChecksumMismatch> Mismatches,
    IReadOnlyList<AppliedMigration> MissingFiles)
{
    /// <summary>Pending migrations may only run when every applied file is still what ran.</summary>
    public bool CanApply => Mismatches.Count == 0;
}

/// <param name="Applied">Migrations that ran successfully in this call, in order.</param>
/// <param name="Failed">The migration that failed. The ones after it were not started.</param>
/// <param name="Error">Server messages of the failure, or the reason nothing ran.</param>
public sealed record MigrationRunResult(
    IReadOnlyList<MigrationFile> Applied,
    MigrationFile? Failed,
    string? Error,
    IReadOnlyList<ChecksumMismatch> Mismatches)
{
    public bool Success => Failed is null && Error is null;
}

/// <param name="Version">Last successful migration, null when none ran yet.</param>
/// <param name="Recorded">Schema fingerprint recorded right after that migration.</param>
/// <param name="Current">Schema fingerprint of the database now.</param>
public sealed record DriftReport(int? Version, string? Recorded, string Current)
{
    /// <summary>The schema changed outside the migrations since the last one ran.</summary>
    public bool HasDrift => Recorded is not null && !string.Equals(Recorded, Current, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Applies the migrations of a folder to a database. Pending migrations run one by one in version
/// order through <see cref="ScriptExecutor"/>, each is recorded in the history, and the first
/// failure stops the run. Nothing runs while an applied file has a different checksum than the
/// one recorded, because then the folder no longer describes what the database went through.
///
/// After each successful migration the schema fingerprint is recorded. Comparing it with the
/// current fingerprint shows drift: a change made by hand since the last migration.
/// </summary>
public static class MigrationRunner
{
    /// <summary>Compares the folder with the history. Pure, so it is tested without a database.</summary>
    public static MigrationPlan Plan(IReadOnlyList<MigrationFile> files, IReadOnlyList<AppliedMigration> history,
        Func<MigrationFile, string>? checksum = null)
    {
        checksum ??= f => f.Checksum();
        var byVersion = history.ToDictionary(h => h.Version);

        var pending = new List<MigrationFile>();
        var applied = new List<MigrationFile>();
        var mismatches = new List<ChecksumMismatch>();

        foreach (var file in files.OrderBy(f => f.Version))
        {
            if (!byVersion.TryGetValue(file.Version, out var record) || !record.Success)
            {
                pending.Add(file);
                continue;
            }

            var current = checksum(file);
            if (string.Equals(current, record.Checksum, StringComparison.OrdinalIgnoreCase)) applied.Add(file);
            else mismatches.Add(new ChecksumMismatch(file, record.Checksum, current));
        }

        var versions = files.Select(f => f.Version).ToHashSet();
        var missing = history.Where(h => h.Success && !versions.Contains(h.Version)).OrderBy(h => h.Version).ToList();

        return new MigrationPlan(pending, applied, mismatches, missing);
    }

    /// <summary>The plan for a folder against a live database.</summary>
    public static async Task<MigrationPlan> StatusAsync(string connectionString, string folder, CancellationToken ct = default) =>
        Plan(MigrationFile.Scan(folder), await MigrationHistory.ReadAsync(connectionString, ct));

    /// <summary>Applies every pending migration in version order and stops at the first failure.</summary>
    public static async Task<MigrationRunResult> ApplyPendingAsync(string connectionString, string folder, CancellationToken ct = default)
    {
        var plan = await StatusAsync(connectionString, folder, ct);
        if (!plan.CanApply)
        {
            var names = string.Join(", ", plan.Mismatches.Select(m => m.File.FileName));
            return new MigrationRunResult([], null,
                $"Applied migrations changed after they ran: {names}. Restore the files or add a new migration.", plan.Mismatches);
        }

        await MigrationHistory.EnsureAsync(connectionString, ct);

        var applied = new List<MigrationFile>();
        foreach (var migration in plan.Pending)
        {
            ct.ThrowIfCancellationRequested();

            // The checksum is taken from the bytes that run, so a file edited during the run cannot slip in.
            var bytes = await File.ReadAllBytesAsync(migration.Path, ct);
            var checksum = MigrationFile.ChecksumOf(bytes);
            var sql = new System.Text.UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF');

            var run = new ExecutionRun();
            await ScriptExecutor.RunAsync(connectionString, sql, run, ct);

            if (!run.Success)
            {
                await MigrationHistory.RecordAsync(connectionString, migration, checksum, success: false, schemaHash: null, ct);
                var error = string.Join(Environment.NewLine, run.MessagesFrom(0)
                    .Where(m => m.Kind is "error" or "fail")
                    .Select(m => m.Number is { } number ? $"Msg {number}, Line {m.Line}: {m.Text}" : m.Text));
                return new MigrationRunResult(applied, migration, error, []);
            }

            var fingerprint = await FingerprintAsync(connectionString, ct);
            await MigrationHistory.RecordAsync(connectionString, migration, checksum, success: true, fingerprint, ct);
            applied.Add(migration);
        }

        return new MigrationRunResult(applied, null, null, []);
    }

    /// <summary>Compares the fingerprint recorded after the last successful migration with the schema now.</summary>
    public static async Task<DriftReport> CheckDriftAsync(string connectionString, CancellationToken ct = default)
    {
        var last = (await MigrationHistory.ReadAsync(connectionString, ct))
            .Where(h => h.Success)
            .MaxBy(h => h.Version);
        return new DriftReport(last?.Version, last?.SchemaHash, await FingerprintAsync(connectionString, ct));
    }

    private static async Task<string> FingerprintAsync(string connectionString, CancellationToken ct) =>
        SchemaFingerprint.Of(await SchemaDiffService.CaptureAsync(connectionString, ct: ct));
}
