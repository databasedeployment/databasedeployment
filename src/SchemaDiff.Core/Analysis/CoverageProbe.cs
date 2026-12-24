using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace SchemaDiff.Core.Analysis;

/// <param name="Covered">Whether the comparison extracts this class today.</param>
/// <param name="Count">How many the database has, or null when the probe query failed.</param>
/// <param name="Error">First line of the error when the probe query failed.</param>
public sealed record CoverageItem(
    string Category, string Item, bool Covered, long? Count, string? Error);

/// <param name="HasViewDefinition">
/// Whether the user holds VIEW DEFINITION on the database. Without it the catalog views only show
/// objects the user has some other permission on, so every count can be too low and the gap list
/// can look shorter than it is.
/// </param>
public sealed record CoverageReport(
    string Server, string Database, string ProductVersion,
    IReadOnlyList<CoverageItem> Items, TimeSpan Elapsed, bool HasViewDefinition = true)
{
    /// <summary>Classes the comparison does not cover but the database really contains. This is the to-do list.</summary>
    public IReadOnlyList<CoverageItem> Gaps =>
        [.. Items.Where(i => !i.Covered && i.Count > 0).OrderByDescending(i => i.Count)];

    /// <summary>Probes that could not run. Their class is unknown on this server, not empty.</summary>
    public IReadOnlyList<CoverageItem> Failed => [.. Items.Where(i => i.Error is not null)];

    /// <summary>
    /// Modules whose definition is NULL (encrypted or hidden by missing permissions). The comparison
    /// reports them as uncertain, so a high number means a large part of the result is not decided.
    /// </summary>
    public long UnreadableModules =>
        Items.FirstOrDefault(i => i.Item == CoverageProbe.UnreadableModulesItem)?.Count ?? 0;

    /// <summary>True when the counts can be trusted: VIEW DEFINITION is held and every probe ran.</summary>
    public bool IsComplete => HasViewDefinition && Failed.Count == 0;
}

/// <summary>
/// Answers "what are we missing in this database?".
///
/// The comparison silently skips object classes it does not cover. That is one of the most dangerous
/// wrong answers the tool can give: the report looks clean but is incomplete. The probe counts how
/// many objects of each class the database contains, so a coverage gap is known by number and not by guess.
///
/// Every probe runs on its own and a failure does not stop the others. When a catalog view does not
/// exist on that SQL Server version or the permission is not enough, the report is still completed.
/// </summary>
public static class CoverageProbe
{
    internal const string UnreadableModulesItem = "Encrypted or unreadable modules";

    // Covered reflects what the catalog extraction reads and compares. Classes that are not covered
    // are probed as well, and a count above zero puts them on the gap list.
    internal static readonly (string Category, string Item, bool Covered, string Sql)[] Probes =
    [
        // Covered
        ("Schema", "Schemas", true, "SELECT COUNT(*) FROM sys.schemas WHERE schema_id > 4 AND schema_id < 16384"),
        ("Table", "Tables", true, "SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0"),
        ("Table", "Columns", true, "SELECT COUNT(*) FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id WHERE o.is_ms_shipped = 0"),
        ("Table", "Indexes", true, "SELECT COUNT(*) FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id WHERE o.is_ms_shipped = 0 AND i.type NOT IN (0, 3, 4)"),
        ("Table", "Foreign keys", true, "SELECT COUNT(*) FROM sys.foreign_keys WHERE is_ms_shipped = 0"),
        ("Table", "Check constraints", true, "SELECT COUNT(*) FROM sys.check_constraints WHERE is_ms_shipped = 0"),
        ("Table", "Default constraints", true, "SELECT COUNT(*) FROM sys.default_constraints WHERE is_ms_shipped = 0"),
        ("Table", "Temporal (system-versioned) tables", true, "SELECT COUNT(*) FROM sys.tables WHERE temporal_type = 2"),
        ("Table", "Sparse, column set, FILESTREAM and ROWGUIDCOL columns", true, "SELECT COUNT(*) FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id WHERE o.is_ms_shipped = 0 AND (c.is_sparse = 1 OR c.is_column_set = 1 OR c.is_filestream = 1 OR c.is_rowguidcol = 1)"),
        ("Storage", "Compressed partitions (DATA_COMPRESSION)", true, "SELECT COUNT(*) FROM sys.partitions p JOIN sys.objects o ON o.object_id = p.object_id WHERE o.is_ms_shipped = 0 AND p.data_compression <> 0"),
        ("Module", "Views", true, "SELECT COUNT(*) FROM sys.views WHERE is_ms_shipped = 0"),
        ("Module", "Procedures", true, "SELECT COUNT(*) FROM sys.procedures WHERE is_ms_shipped = 0"),
        ("Module", "Functions", true, "SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('FN','IF','TF')"),
        ("Module", "DML triggers", true, "SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 1 AND is_ms_shipped = 0"),
        ("Other", "Sequences", true, "SELECT COUNT(*) FROM sys.sequences WHERE is_ms_shipped = 0"),
        ("Other", "Synonyms", true, "SELECT COUNT(*) FROM sys.synonyms WHERE is_ms_shipped = 0"),
        ("Trigger", "DDL triggers", true, "SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0"),
        ("Type", "User-defined alias types", true, "SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1 AND is_table_type = 0 AND is_assembly_type = 0"),
        ("Type", "User-defined table types", true, "SELECT COUNT(*) FROM sys.table_types WHERE is_user_defined = 1"),
        ("Storage", "Partition functions", true, "SELECT COUNT(*) FROM sys.partition_functions"),
        ("Storage", "Partition schemes", true, "SELECT COUNT(*) FROM sys.partition_schemes"),
        ("Index", "XML indexes", true, "SELECT COUNT(*) FROM sys.xml_indexes"),
        ("Index", "Spatial indexes", true, "SELECT COUNT(*) FROM sys.spatial_indexes"),
        ("Index", "User-created statistics", true, "SELECT COUNT(*) FROM sys.stats WHERE user_created = 1"),
        ("Full-text", "Full-text catalogs", true, "SELECT COUNT(*) FROM sys.fulltext_catalogs"),
        ("Full-text", "Full-text stoplists", true, "SELECT COUNT(*) FROM sys.fulltext_stoplists"),
        ("Full-text", "Full-text indexes", true, "SELECT COUNT(*) FROM sys.fulltext_indexes"),
        ("Security", "Object and schema permissions (GRANT and DENY)", true, "SELECT COUNT(*) FROM sys.database_permissions WHERE class IN (1, 3)"),
        ("Security", "Database level permissions", true, "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 0"),
        ("Security", "User-defined roles", true, "SELECT COUNT(*) FROM sys.database_principals WHERE type = 'R' AND is_fixed_role = 0 AND principal_id > 4 AND name <> 'public'"),
        ("Security", "Role memberships", true, "SELECT COUNT(*) FROM sys.database_role_members"),
        ("Security", "Database users", true, "SELECT COUNT(*) FROM sys.database_principals WHERE principal_id > 4 AND type IN ('S','U','G','E','X')"),
        ("Metadata", "Extended properties (database, object, column, schema)", true, "SELECT COUNT(*) FROM sys.extended_properties WHERE class IN (0, 1, 3)"),
        ("Metadata", "Extended properties (parameter, principal, index)", true, "SELECT COUNT(*) FROM sys.extended_properties WHERE class IN (2, 4, 7)"),
        ("Programmability", "XML schema collections", true, "SELECT COUNT(*) FROM sys.xml_schema_collections WHERE schema_id <> 4"),
        ("Programmability", "Plan guides", true, "SELECT COUNT(*) FROM sys.plan_guides"),
        ("Settings", "Database scoped configurations", true, "SELECT COUNT(*) FROM sys.database_scoped_configurations WHERE is_value_default = 0"),
        ("Legacy", "CREATE RULE and CREATE DEFAULT objects", true, "SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('R', 'D') AND parent_object_id = 0"),

        // Not covered. A count above zero is a gap. Built-in Service Broker objects are not counted, and
        // auto-created statistics are left out because the server creates them by itself in every database.
        ("Module", UnreadableModulesItem, false, "SELECT COUNT(*) FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id WHERE o.is_ms_shipped = 0 AND m.definition IS NULL"),
        ("Type", "CLR (assembly) types", false, "SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1 AND is_assembly_type = 1"),
        ("Storage", "Filegroups other than PRIMARY", false, "SELECT COUNT(*) FROM sys.filegroups WHERE data_space_id > 1"),
        ("Security", "Application roles", false, "SELECT COUNT(*) FROM sys.database_principals WHERE type = 'A'"),
        ("Security", "Row-Level Security (security policies)", false, "SELECT COUNT(*) FROM sys.security_policies"),
        ("Security", "Dynamic Data Masking columns", false, "SELECT COUNT(*) FROM sys.masked_columns"),
        ("Security", "Always Encrypted columns", false, "SELECT COUNT(*) FROM sys.columns WHERE encryption_type IS NOT NULL"),
        ("Security", "Always Encrypted keys (column master and encryption keys)", false, "SELECT (SELECT COUNT(*) FROM sys.column_master_keys) + (SELECT COUNT(*) FROM sys.column_encryption_keys)"),
        ("Security", "Certificates", false, "SELECT COUNT(*) FROM sys.certificates"),
        ("Security", "Symmetric keys", false, "SELECT COUNT(*) FROM sys.symmetric_keys WHERE name NOT LIKE '##%'"),
        ("Security", "Asymmetric keys", false, "SELECT COUNT(*) FROM sys.asymmetric_keys"),
        ("Security", "Database scoped credentials", false, "SELECT COUNT(*) FROM sys.database_scoped_credentials"),
        ("Metadata", "Extended properties (other classes)", false, "SELECT COUNT(*) FROM sys.extended_properties WHERE class NOT IN (0, 1, 2, 3, 4, 7)"),
        ("CLR", "Assemblies", false, "SELECT COUNT(*) FROM sys.assemblies WHERE is_user_defined = 1"),
        ("CLR", "CLR procedures and functions", false, "SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('PC','FS','FT','AF')"),
        ("Table", "In-memory OLTP tables", false, "SELECT COUNT(*) FROM sys.tables WHERE is_memory_optimized = 1"),
        ("Table", "Graph node and edge tables", false, "SELECT COUNT(*) FROM sys.tables WHERE is_node = 1 OR is_edge = 1"),
        ("Programmability", "Service Broker (queues, services, contracts)", false, "SELECT (SELECT COUNT(*) FROM sys.service_queues WHERE is_ms_shipped = 0) + (SELECT COUNT(*) FROM sys.services WHERE service_id > 5) + (SELECT COUNT(*) FROM sys.service_contracts WHERE service_contract_id > 6)"),
        ("Integration", "External data sources and tables (PolyBase)", false, "SELECT (SELECT COUNT(*) FROM sys.external_data_sources) + (SELECT COUNT(*) FROM sys.external_tables)"),
    ];

    // Same permission check as the extraction preflight, so the probe and the comparison agree.
    internal const string HeaderSql = """
        SELECT
            CONVERT(nvarchar(256), SERVERPROPERTY('ServerName')),
            DB_NAME(),
            CONVERT(nvarchar(64), SERVERPROPERTY('ProductVersion')),
            CONVERT(int, HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'));
        """;

    public static async Task<CoverageReport> RunAsync(string connectionString, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        string server = connection.DataSource, database = connection.Database, version = "?";
        var hasViewDefinition = false;
        await using (var header = new SqlCommand(HeaderSql, connection))
        await using (var reader = await header.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0)) server = reader.GetString(0);
                database = reader.GetString(1);
                if (!reader.IsDBNull(2)) version = reader.GetString(2);
                hasViewDefinition = !reader.IsDBNull(3) && reader.GetInt32(3) == 1;
            }
        }

        var items = await CountAsync(async (sql, token) =>
        {
            // A timeout can break the connection. The remaining probes then run on a new one.
            if (connection.State != ConnectionState.Open)
            {
                await connection.CloseAsync();
                await connection.OpenAsync(token);
            }
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
            return await command.ExecuteScalarAsync(token);
        }, ct);

        return new CoverageReport(server, database, version, items, stopwatch.Elapsed, hasViewDefinition);
    }

    /// <summary>
    /// Runs every probe through <paramref name="scalar"/> one after the other. A database error
    /// (a missing catalog view, a denied permission or a timeout) or a broken connection is kept on the
    /// item and the next probe runs.
    /// Anything else, cancellation included, stops the probe.
    /// </summary>
    internal static async Task<IReadOnlyList<CoverageItem>> CountAsync(
        Func<string, CancellationToken, Task<object?>> scalar, CancellationToken ct = default)
    {
        var items = new List<CoverageItem>(Probes.Length);
        foreach (var (category, item, covered, sql) in Probes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var value = await scalar(sql, ct);
                items.Add(new CoverageItem(category, item, covered, Convert.ToInt64(value), null));
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                items.Add(new CoverageItem(category, item, covered, null, ex.Message.Split('\n')[0].Trim()));
            }
        }
        return items;
    }
}
