namespace SchemaDiff.Core.Extraction;

/// <summary>
/// Catalog queries. The rule is one query per object class and never one query per object.
/// All of them are read-only and independent of each other, so they can run in parallel.
/// </summary>
internal static class Sql
{
    public const string Preflight = """
        SELECT
            CONVERT(nvarchar(256), SERVERPROPERTY('ServerName')),
            DB_NAME(),
            SERVERPROPERTY('ProductVersion'),
            CONVERT(int, HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'));
        """;

    // schema_id 1..4 are built in (dbo, guest, INFORMATION_SCHEMA, sys),
    // 16384 and above belong to the fixed database roles.
    public const string Schemas = """
        SELECT s.schema_id, s.name
        FROM sys.schemas AS s
        WHERE s.schema_id > 4 AND s.schema_id < 16384;
        """;

    // Temporal history tables (temporal_type=1) are excluded. They belong to their system-versioned
    // table and are not compared as separate objects (their names are often generated).
    public const string Objects = """
        SELECT o.object_id, s.name, o.name, RTRIM(o.type), o.modify_date, o.parent_object_id
        FROM sys.objects AS o
        INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        WHERE o.is_ms_shipped = 0
          AND o.type IN ('U','V','P','FN','IF','TF','TR','SN','SO')
          AND o.object_id NOT IN (SELECT ht.object_id FROM sys.tables AS ht WHERE ht.temporal_type = 1)
          -- SSMS database diagram support objects (sysdiagrams, fn_diagramobjects, sp_*diagram)
          -- carry the microsoft_database_tools_support extended property. SSDT skips them and so do we.
          AND NOT EXISTS (
              SELECT 1 FROM sys.extended_properties AS dtp
              WHERE dtp.class = 1 AND dtp.major_id = o.object_id AND dtp.minor_id = 0
                AND dtp.name = N'microsoft_database_tools_support');
        """;

    // System-versioned temporal tables (temporal_type=2) with their history table and PERIOD columns.
    // sys.periods may be missing on old versions, so the query is optional.
    public const string Temporal = """
        SELECT t.object_id, SCHEMA_NAME(h.schema_id), h.name, sc.name, ec.name
        FROM sys.tables AS t
        LEFT JOIN sys.tables  AS h  ON h.object_id = t.history_table_id
        LEFT JOIN sys.periods AS p  ON p.object_id = t.object_id
        LEFT JOIN sys.columns AS sc ON sc.object_id = t.object_id AND sc.column_id = p.start_column_id
        LEFT JOIN sys.columns AS ec ON ec.object_id = t.object_id AND ec.column_id = p.end_column_id
        WHERE t.is_ms_shipped = 0 AND t.temporal_type = 2;
        """;

    public const string Modules = """
        SELECT m.object_id, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier
        FROM sys.sql_modules AS m
        INNER JOIN sys.objects AS o ON o.object_id = m.object_id
        WHERE o.is_ms_shipped = 0;
        """;

    public const string Columns = """
        SELECT c.object_id, c.column_id, c.name,
               SCHEMA_NAME(tp.schema_id), tp.name,
               c.max_length, c.precision, c.scale,
               c.is_nullable, c.collation_name, c.is_identity, c.is_computed,
               dc.name, dc.definition, dc.is_system_named,
               cc.definition, cc.is_persisted,
               ic.seed_value, ic.increment_value,
               c.generated_always_type, c.is_hidden,
               c.is_sparse, c.is_filestream, c.is_rowguidcol, c.is_column_set,
               c.xml_collection_id, c.is_xml_document, ic.is_not_for_replication
        FROM sys.columns AS c
        INNER JOIN sys.objects AS o
            ON o.object_id = c.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        INNER JOIN sys.types AS tp ON tp.user_type_id = c.user_type_id
        LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
        LEFT JOIN sys.computed_columns AS cc
            ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.identity_columns AS ic
            ON ic.object_id = c.object_id AND ic.column_id = c.column_id;
        """;

    // Resolves the collection name of typed XML columns (xml(CONTENT [schema].[collection])).
    // The column only stores an id. Without the name the script would write plain "xml" and create the column wrongly.
    public const string XmlSchemaCollections = """
        SELECT xsc.xml_collection_id, SCHEMA_NAME(xsc.schema_id), xsc.name
        FROM sys.xml_schema_collections AS xsc;
        """;

    // type = 0 is a heap and has no definition to compare.
    // allow_row_locks and allow_page_locks exist since SQL 2005. optimize_for_sequential_key (2019+)
    // is deliberately not read here. This query is required and failing on an old server would end the comparison.
    public const string Indexes = """
        SELECT i.object_id, i.index_id, i.name, i.type_desc,
               i.is_unique, i.is_primary_key, i.is_unique_constraint,
               i.fill_factor, i.is_padded, i.ignore_dup_key, i.filter_definition,
               p.data_compression_desc,
               i.allow_row_locks, i.allow_page_locks, i.data_space_id
        FROM sys.indexes AS i
        INNER JOIN sys.objects AS o
            ON o.object_id = i.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        LEFT JOIN sys.partitions AS p
            ON p.object_id = i.object_id AND p.index_id = i.index_id AND p.partition_number = 1
        WHERE i.type NOT IN (0, 3, 4);
        """;

    // Extra index options live in a separate, optional query:
    //   - optimize_for_sequential_key, added in SQL Server 2019
    //   - no_recompute (STATISTICS_NORECOMPUTE), read from the statistics behind the index
    // In the required Indexes query they would make it fail on 2016 or 2017 and stop the whole
    // comparison. Here a failure only leaves these two settings out of the comparison.
    public const string IndexExtras = """
        SELECT i.object_id, i.index_id, i.optimize_for_sequential_key, st.no_recompute
        FROM sys.indexes AS i
        INNER JOIN sys.objects AS o
            ON o.object_id = i.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        LEFT JOIN sys.stats AS st
            ON st.object_id = i.object_id AND st.stats_id = i.index_id
        WHERE i.type NOT IN (0, 3, 4);
        """;

    public const string IndexColumns = """
        SELECT ic.object_id, ic.index_id, ic.index_column_id, ic.column_id,
               ic.key_ordinal, ic.is_descending_key, ic.is_included_column
        FROM sys.index_columns AS ic
        INNER JOIN sys.objects AS o
            ON o.object_id = ic.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V');
        """;

    // Names of PK and UQ constraints. System generated names (PK__Tbl__A1B2C3) differ
    // between environments and must stay out of the comparison.
    public const string KeyConstraints = """
        SELECT kc.parent_object_id, kc.unique_index_id, kc.name, RTRIM(kc.type), kc.is_system_named
        FROM sys.key_constraints AS kc
        INNER JOIN sys.objects AS o ON o.object_id = kc.parent_object_id AND o.is_ms_shipped = 0;
        """;

    public const string ForeignKeys = """
        SELECT fk.object_id, fk.parent_object_id, fk.name, fk.is_system_named,
               fk.referenced_object_id,
               fk.delete_referential_action, fk.update_referential_action,
               fk.is_disabled, fk.is_not_trusted, fk.is_not_for_replication
        FROM sys.foreign_keys AS fk
        INNER JOIN sys.objects AS o ON o.object_id = fk.parent_object_id AND o.is_ms_shipped = 0;
        """;

    public const string ForeignKeyColumns = """
        SELECT fkc.constraint_object_id, fkc.constraint_column_id,
               fkc.parent_object_id, fkc.parent_column_id,
               fkc.referenced_object_id, fkc.referenced_column_id
        FROM sys.foreign_key_columns AS fkc
        INNER JOIN sys.objects AS o ON o.object_id = fkc.parent_object_id AND o.is_ms_shipped = 0;
        """;

    public const string CheckConstraints = """
        SELECT cc.parent_object_id, cc.name, cc.is_system_named,
               cc.definition, cc.is_disabled, cc.is_not_trusted, cc.is_not_for_replication
        FROM sys.check_constraints AS cc
        INNER JOIN sys.objects AS o ON o.object_id = cc.parent_object_id AND o.is_ms_shipped = 0;
        """;

    // Approximate row count read from metadata without scanning the table (milliseconds).
    // Used to warn before deployment that a table has rows and a change will be blocked.
    // Needs VIEW DATABASE STATE. Without it extraction continues without this query.
    public const string RowCounts = """
        SELECT ps.object_id, SUM(ps.row_count)
        FROM sys.dm_db_partition_stats AS ps
        INNER JOIN sys.objects AS o
            ON o.object_id = ps.object_id AND o.is_ms_shipped = 0 AND o.type = 'U'
        WHERE ps.index_id IN (0, 1)
        GROUP BY ps.object_id;
        """;

    // References between modules. Script generation needs them to create new objects in the
    // right order. Rows with a NULL referenced_id (unresolved or outside the database) do not
    // help the ordering and are left out. A CHECK or DEFAULT constraint is written with its table, so
    // what it references counts as a reference of the table.
    public const string Dependencies = """
        SELECT DISTINCT r.referencing_id, d.referenced_id
        FROM sys.sql_expression_dependencies AS d
        INNER JOIN sys.objects AS o
            ON o.object_id = d.referencing_id AND o.is_ms_shipped = 0
        CROSS APPLY (SELECT CASE WHEN o.type IN ('C', 'D') AND o.parent_object_id <> 0
                                 THEN o.parent_object_id ELSE o.object_id END AS referencing_id) AS r
        WHERE d.referenced_id IS NOT NULL
          AND d.referenced_id <> r.referencing_id;
        """;

    // External references (cross-database or linked server). Such objects can only be deployed
    // when the external source exists on the target too, so they are reported before deployment.
    public const string ExternalReferences = """
        SELECT DISTINCT SCHEMA_NAME(o.schema_id), o.name,
               ISNULL(d.referenced_server_name, N''), ISNULL(d.referenced_database_name, N''),
               ISNULL(d.referenced_schema_name, N''), ISNULL(d.referenced_entity_name, N'')
        FROM sys.sql_expression_dependencies AS d
        INNER JOIN sys.objects AS o ON o.object_id = d.referencing_id AND o.is_ms_shipped = 0
        WHERE d.referenced_database_name IS NOT NULL OR d.referenced_server_name IS NOT NULL;
        """;

    // parent_class = 1 means DML triggers on tables and views. DDL triggers are not part of this query.
    public const string Triggers = """
        SELECT tr.object_id, tr.is_disabled, tr.is_instead_of_trigger
        FROM sys.triggers AS tr
        INNER JOIN sys.objects AS o ON o.object_id = tr.object_id AND o.is_ms_shipped = 0
        WHERE tr.parent_class = 1;
        """;

    // Storage placement, the "ON [filegroup]" or "ON [scheme]([column])" clause of CREATE TABLE and INDEX.
    // data_space covers both filegroups and partition schemes. Type 'PS' is a partition scheme.
    public const string DataSpaces = """
        SELECT data_space_id, name, type FROM sys.data_spaces;
        """;

    // Base placement of a table, meaning the data_space of the heap (index_id 0) or the clustered
    // index (index_id 1). The trailing "ON [...]" of CREATE TABLE comes from here.
    public const string TablePlacement = """
        SELECT i.object_id, i.index_id, i.data_space_id
        FROM sys.indexes AS i
        INNER JOIN sys.objects AS o
            ON o.object_id = i.object_id AND o.is_ms_shipped = 0 AND o.type = 'U'
        WHERE i.index_id IN (0, 1);
        """;

    // Partitioning column of a partitioned object or index (partition_ordinal = 1). Needed for
    // "ON [scheme]([column])" placements.
    public const string PartitionColumns = """
        SELECT ic.object_id, ic.index_id, c.name
        FROM sys.index_columns AS ic
        INNER JOIN sys.columns AS c
            ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        INNER JOIN sys.objects AS o
            ON o.object_id = ic.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        WHERE ic.partition_ordinal = 1;
        """;

    // Sequences and synonyms are schema bound objects. Their name and schema come from the Objects query,
    // these two queries add the definition.
    public const string Synonyms = """
        SELECT sn.object_id, sn.base_object_name
        FROM sys.synonyms AS sn
        INNER JOIN sys.objects AS o ON o.object_id = sn.object_id AND o.is_ms_shipped = 0;
        """;

    // current_value is left out on purpose. It changes with every use and is not a schema difference.
    public const string Sequences = """
        SELECT sq.object_id, TYPE_NAME(sq.user_type_id), sq.precision, sq.scale,
               sq.start_value, sq.increment, sq.minimum_value, sq.maximum_value,
               sq.is_cycling, sq.is_cached, sq.cache_size
        FROM sys.sequences AS sq
        INNER JOIN sys.objects AS o ON o.object_id = sq.object_id AND o.is_ms_shipped = 0;
        """;

    // Database level DDL triggers (parent_class = 0). They are not in sys.objects and have no schema,
    // their definition is in sys.sql_modules.
    public const string DdlTriggers = """
        SELECT tr.name, tr.is_disabled, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier
        FROM sys.triggers AS tr
        LEFT JOIN sys.sql_modules AS m ON m.object_id = tr.object_id
        WHERE tr.parent_class = 0 AND tr.is_ms_shipped = 0;
        """;

    // User-defined alias types (CREATE TYPE dbo.Amount FROM decimal(19,4)). CLR types and table types
    // are left out. The base type is kept by name.
    public const string UserDefinedTypes = """
        SELECT t.user_type_id, SCHEMA_NAME(t.schema_id), t.name,
               TYPE_NAME(t.system_type_id), t.max_length, t.precision, t.scale,
               t.is_nullable, t.collation_name
        FROM sys.types AS t
        WHERE t.is_user_defined = 1 AND t.is_table_type = 0 AND t.is_assembly_type = 0;
        """;

    // Table types (CREATE TYPE dbo.IdList AS TABLE (...)). type_table_object_id points to the inner
    // object the columns, indexes and checks of the type belong to.
    public const string TableTypes = """
        SELECT tt.user_type_id, SCHEMA_NAME(tt.schema_id), tt.name, tt.type_table_object_id
        FROM sys.table_types AS tt
        WHERE tt.is_user_defined = 1;
        """;

    public const string TableTypeColumns = """
        SELECT c.object_id, c.column_id, c.name,
               SCHEMA_NAME(tp.schema_id), tp.name,
               c.max_length, c.precision, c.scale,
               c.is_nullable, c.collation_name, c.is_identity, c.is_computed,
               dc.definition
        FROM sys.columns AS c
        INNER JOIN sys.table_types AS tt ON tt.type_table_object_id = c.object_id
        INNER JOIN sys.types AS tp ON tp.user_type_id = c.user_type_id
        LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id;
        """;

    // Modules that take a table type as a parameter. A table type cannot be altered, so these modules
    // have to be dropped before the type is rebuilt. sys.sql_expression_dependencies does not list a
    // parameter type, which is why this needs its own query.
    public const string TableTypeDependents = """
        SELECT pr.user_type_id, pr.object_id
        FROM sys.parameters AS pr
        INNER JOIN sys.table_types AS tt ON tt.user_type_id = pr.user_type_id
        INNER JOIN sys.objects AS o ON o.object_id = pr.object_id AND o.is_ms_shipped = 0;
        """;

    // PRIMARY KEY, UNIQUE and (SQL Server 2014 and later) inline indexes of a table type. They are part
    // of the type definition, a type that only differs here would otherwise look equal.
    public const string TableTypeIndexes = """
        SELECT i.object_id, i.index_id, i.name, i.type_desc,
               i.is_unique, i.is_primary_key, i.is_unique_constraint,
               kc.name, kc.is_system_named
        FROM sys.indexes AS i
        INNER JOIN sys.table_types AS tt ON tt.type_table_object_id = i.object_id
        LEFT JOIN sys.key_constraints AS kc
            ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
        WHERE i.type <> 0;
        """;

    public const string TableTypeIndexColumns = """
        SELECT ic.object_id, ic.index_id, ic.index_column_id, ic.column_id,
               ic.key_ordinal, ic.is_descending_key, ic.is_included_column
        FROM sys.index_columns AS ic
        INNER JOIN sys.table_types AS tt ON tt.type_table_object_id = ic.object_id;
        """;

    public const string TableTypeChecks = """
        SELECT cc.parent_object_id, cc.name, cc.is_system_named, cc.definition
        FROM sys.check_constraints AS cc
        INNER JOIN sys.table_types AS tt ON tt.type_table_object_id = cc.parent_object_id;
        """;

    // Partition functions with their range direction and input type. Boundary values come separately.
    public const string PartitionFunctions = """
        SELECT pf.function_id, pf.name, pf.boundary_value_on_right, TYPE_NAME(pp.system_type_id)
        FROM sys.partition_functions AS pf
        LEFT JOIN sys.partition_parameters AS pp ON pp.function_id = pf.function_id;
        """;

    // Boundary values in order. value is a sql_variant and is converted to text. Style 126 returns
    // datetime values in ISO 8601 (2010-01-01T00:00:00), other types ignore the style.
    public const string PartitionRangeValues = """
        SELECT prv.function_id, prv.boundary_id, CONVERT(nvarchar(4000), prv.value, 126)
        FROM sys.partition_range_values AS prv
        ORDER BY prv.function_id, prv.boundary_id;
        """;

    // Partition schemes and the function they are bound to.
    public const string PartitionSchemes = """
        SELECT ps.data_space_id, ps.name, pf.name
        FROM sys.partition_schemes AS ps
        INNER JOIN sys.partition_functions AS pf ON pf.function_id = ps.function_id;
        """;

    // Partition to filegroup mapping of each scheme, in partition order.
    public const string PartitionSchemeFiles = """
        SELECT dds.partition_scheme_id, dds.destination_id, fg.name
        FROM sys.destination_data_spaces AS dds
        INNER JOIN sys.filegroups AS fg ON fg.data_space_id = dds.data_space_id
        ORDER BY dds.partition_scheme_id, dds.destination_id;
        """;

    // Namespaces of each XML schema collection. They answer "did the collection change?" as a set,
    // even when the XSD content itself cannot be read.
    public const string XmlSchemaNamespaces = """
        SELECT xsn.xml_collection_id, xsn.name
        FROM sys.xml_schema_namespaces AS xsn;
        """;

    // XSD content of each collection. XML_SCHEMA_NAMESPACE is the only way to read it. When it fails
    // the comparison still has the names and namespaces, only the CREATE text is missing.
    public const string XmlSchemaCollectionContent = """
        SELECT xsc.xml_collection_id,
               CONVERT(nvarchar(max), XML_SCHEMA_NAMESPACE(SCHEMA_NAME(xsc.schema_id), xsc.name))
        FROM sys.xml_schema_collections AS xsc
        WHERE xsc.schema_id <> 4;
        """;

    // XML indexes (type 3). They are kept apart from regular indexes because the syntax is different
    // (PRIMARY XML INDEX, or USING XML INDEX ... FOR ...) and the column has no ASC or DESC.
    // A NULL using_xml_index_id marks a primary index, otherwise it is a secondary of that primary.
    public const string XmlIndexes = """
        SELECT xi.object_id, xi.index_id, xi.name, xi.using_xml_index_id,
               xi.secondary_type_desc, pi.name
        FROM sys.xml_indexes AS xi
        INNER JOIN sys.objects AS o
            ON o.object_id = xi.object_id AND o.is_ms_shipped = 0
        LEFT JOIN sys.xml_indexes AS pi
            ON pi.object_id = xi.object_id AND pi.index_id = xi.using_xml_index_id;
        """;

    // Spatial indexes (type 4) with their tessellation settings. GEOMETRY_GRID needs a bounding box,
    // GEOGRAPHY_GRID does not, and the AUTO_GRID variants have no GRIDS. The scheme comes from
    // tessellation_scheme. spatial_index_type_desc only says GEOMETRY or GEOGRAPHY, which is not
    // valid after USING.
    public const string SpatialIndexes = """
        SELECT si.object_id, si.index_id, si.name, ISNULL(t.tessellation_scheme, si.spatial_index_type_desc),
               t.bounding_box_xmin, t.bounding_box_ymin, t.bounding_box_xmax, t.bounding_box_ymax,
               t.level_1_grid_desc, t.level_2_grid_desc, t.level_3_grid_desc, t.level_4_grid_desc,
               t.cells_per_object
        FROM sys.spatial_indexes AS si
        INNER JOIN sys.objects AS o
            ON o.object_id = si.object_id AND o.is_ms_shipped = 0
        LEFT JOIN sys.spatial_index_tessellations AS t
            ON t.object_id = si.object_id AND t.index_id = si.index_id;
        """;

    // User statistics (CREATE STATISTICS). There are three kinds of statistics:
    //   - the ones behind an index (user_created = 0, auto_created = 0) belong to the index
    //   - auto created ones (auto_created = 1) are optimizer artifacts, not a schema difference
    //   - user created ones (user_created = 1) are real schema objects and the only ones read here
    // is_incremental needs SQL Server 2014 or later, so the query is optional.
    public const string Statistics = """
        SELECT st.object_id, st.stats_id, st.name, st.no_recompute, st.filter_definition, st.is_incremental
        FROM sys.stats AS st
        INNER JOIN sys.objects AS o
            ON o.object_id = st.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        WHERE st.user_created = 1;
        """;

    // Columns of each statistic. stats_column_id is the column order inside the statistic. The first
    // column carries the histogram, so the order matters and is kept.
    public const string StatisticColumns = """
        SELECT sc.object_id, sc.stats_id, sc.stats_column_id, sc.column_id
        FROM sys.stats_columns AS sc
        INNER JOIN sys.stats AS st ON st.object_id = sc.object_id AND st.stats_id = sc.stats_id
        INNER JOIN sys.objects AS o
            ON o.object_id = sc.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U','V')
        WHERE st.user_created = 1;
        """;

    // Full-text catalogs have no schema. The file path is environment specific and unused since
    // SQL Server 2008, so it is not read.
    public const string FullTextCatalogs = """
        SELECT ftc.fulltext_catalog_id, ftc.name, ftc.is_accent_sensitivity_on, ftc.is_default
        FROM sys.fulltext_catalogs AS ftc;
        """;

    // Full-text stoplists have no schema either. Full-text indexes refer to them by name.
    public const string FullTextStoplists = """
        SELECT sl.stoplist_id, sl.name
        FROM sys.fulltext_stoplists AS sl;
        """;

    public const string FullTextStopwords = """
        SELECT sw.stoplist_id, sw.stopword, sw.language_id
        FROM sys.fulltext_stopwords AS sw;
        """;

    // A table has at most one full-text index, so it is part of the table. KEY INDEX is required and
    // kept by name. stoplist_id: NULL means OFF, 0 means SYSTEM, anything else is a user stoplist.
    public const string FullTextIndexes = """
        SELECT fti.object_id, ki.name, ftc.name, fti.is_enabled,
               fti.change_tracking_state_desc, fti.stoplist_id, sl.name
        FROM sys.fulltext_indexes AS fti
        INNER JOIN sys.objects AS o
            ON o.object_id = fti.object_id AND o.is_ms_shipped = 0
        LEFT JOIN sys.indexes AS ki
            ON ki.object_id = fti.object_id AND ki.index_id = fti.unique_index_id
        LEFT JOIN sys.fulltext_catalogs AS ftc
            ON ftc.fulltext_catalog_id = fti.fulltext_catalog_id
        LEFT JOIN sys.fulltext_stoplists AS sl
            ON sl.stoplist_id = fti.stoplist_id;
        """;

    // Columns of a full-text index. type_column_id is the column that holds the file extension of a
    // binary column (TYPE COLUMN), NULL for a text column. language_id is the language LCID.
    public const string FullTextIndexColumns = """
        SELECT ftc.object_id, ftc.column_id, ISNULL(ftc.type_column_id, 0), ftc.language_id
        FROM sys.fulltext_index_columns AS ftc
        INNER JOIN sys.objects AS o
            ON o.object_id = ftc.object_id AND o.is_ms_shipped = 0;
        """;

    // User-defined roles and the fixed roles. A fixed role never changes its definition, but its
    // membership does (a user added to db_datareader), so it is read as well. public is the same in
    // every database and is left out. The owner is kept by name because ids are environment specific.
    public const string Roles = """
        SELECT dp.principal_id, dp.name, USER_NAME(dp.owning_principal_id), dp.is_fixed_role
        FROM sys.database_principals AS dp
        WHERE dp.type = 'R' AND dp.name <> N'public'
          AND (dp.is_fixed_role = 1 OR dp.principal_id > 4);
        """;

    // Role memberships, with the member (a user or another role) kept by name.
    public const string RoleMembers = """
        SELECT rm.role_principal_id, USER_NAME(rm.member_principal_id)
        FROM sys.database_role_members AS rm;
        """;

    // Database users: SQL (S), Windows user (U) or group (G) and external (E or X). The login and SID
    // mapping is environment specific and is not read, only the name, type and default schema.
    public const string Users = """
        SELECT dp.name, dp.type, dp.default_schema_name, dp.principal_id
        FROM sys.database_principals AS dp
        WHERE dp.type IN ('S','U','G','E','X') AND dp.principal_id > 4
          AND dp.name NOT IN (N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys');
        """;

    // Permissions on objects and columns (class 1), schemas (class 3) and the database (class 0).
    // The grantee is kept by name. state_desc is GRANT, GRANT_WITH_GRANT_OPTION or DENY.
    // Permissions on Microsoft shipped objects and built in schemas are left out.
    public const string Permissions = """
        SELECT CAST(1 AS tinyint) AS class, p.major_id, p.minor_id,
               p.permission_name, p.state_desc, USER_NAME(p.grantee_principal_id)
        FROM sys.database_permissions AS p
        INNER JOIN sys.objects AS o ON o.object_id = p.major_id AND o.is_ms_shipped = 0
        WHERE p.class = 1
        UNION ALL
        SELECT CAST(3 AS tinyint), p.major_id, p.minor_id,
               p.permission_name, p.state_desc, USER_NAME(p.grantee_principal_id)
        FROM sys.database_permissions AS p
        INNER JOIN sys.schemas AS s
            ON s.schema_id = p.major_id AND s.schema_id > 4 AND s.schema_id < 16384
        WHERE p.class = 3
        UNION ALL
        SELECT CAST(0 AS tinyint), 0, 0, p.permission_name, p.state_desc, USER_NAME(p.grantee_principal_id)
        FROM sys.database_permissions AS p
        WHERE p.class = 0;
        """;

    // Module parameters, only used to resolve the names in parameter level extended properties.
    public const string Parameters = """
        SELECT pr.object_id, pr.parameter_id, pr.name
        FROM sys.parameters AS pr
        INNER JOIN sys.objects AS o ON o.object_id = pr.object_id AND o.is_ms_shipped = 0;
        """;

    // Extended properties such as MS_Description. The value is a sql_variant and is compared as text.
    //   class 0: the database
    //   class 1: object (minor_id 0) or column (minor_id = column_id)
    //   class 2: parameter (minor_id = parameter_id)
    //   class 3: schema (major_id = schema_id)
    //   class 4: database principal (major_id = principal_id)
    //   class 7: index (minor_id = index_id)
    // Properties of Microsoft shipped objects, built in schemas and built in principals are left out.
    public const string ExtendedProperties = """
        SELECT CAST(1 AS tinyint) AS class, ep.major_id, ep.minor_id, ep.name,
               CONVERT(nvarchar(4000), ep.value) AS value
        FROM sys.extended_properties AS ep
        INNER JOIN sys.objects AS o ON o.object_id = ep.major_id AND o.is_ms_shipped = 0
        WHERE ep.class = 1
        UNION ALL
        SELECT CAST(3 AS tinyint), ep.major_id, ep.minor_id, ep.name,
               CONVERT(nvarchar(4000), ep.value)
        FROM sys.extended_properties AS ep
        INNER JOIN sys.schemas AS s
            ON s.schema_id = ep.major_id AND s.schema_id > 4 AND s.schema_id < 16384
        WHERE ep.class = 3
        UNION ALL
        SELECT CAST(0 AS tinyint), 0, 0, ep.name, CONVERT(nvarchar(4000), ep.value)
        FROM sys.extended_properties AS ep
        WHERE ep.class = 0
        UNION ALL
        SELECT CAST(2 AS tinyint), ep.major_id, ep.minor_id, ep.name,
               CONVERT(nvarchar(4000), ep.value)
        FROM sys.extended_properties AS ep
        INNER JOIN sys.objects AS o ON o.object_id = ep.major_id AND o.is_ms_shipped = 0
        WHERE ep.class = 2
        UNION ALL
        SELECT CAST(4 AS tinyint), ep.major_id, ep.minor_id, ep.name,
               CONVERT(nvarchar(4000), ep.value)
        FROM sys.extended_properties AS ep
        INNER JOIN sys.database_principals AS dp ON dp.principal_id = ep.major_id
        WHERE ep.class = 4 AND dp.principal_id > 4
        UNION ALL
        SELECT CAST(7 AS tinyint), ep.major_id, ep.minor_id, ep.name,
               CONVERT(nvarchar(4000), ep.value)
        FROM sys.extended_properties AS ep
        INNER JOIN sys.objects AS o ON o.object_id = ep.major_id AND o.is_ms_shipped = 0
        WHERE ep.class = 7;
        """;

    // Plan guides force query plans. They are created with sp_create_plan_guide, not with DDL.
    // A module scoped guide refers to its module by name, because the object_id is environment specific.
    public const string PlanGuides = """
        SELECT pg.plan_guide_id, pg.name, pg.is_disabled,
               pg.scope_type_desc, OBJECT_SCHEMA_NAME(pg.scope_object_id), OBJECT_NAME(pg.scope_object_id),
               pg.scope_batch, pg.parameters, pg.hints, pg.query_text
        FROM sys.plan_guides AS pg;
        """;

    // Database scoped configurations (SQL Server 2016 and later). Only values that differ from the
    // default are read. Defaults change between versions, and comparing all of them would make a
    // version difference look like a schema difference.
    public const string DatabaseScopedConfigurations = """
        SELECT dsc.configuration_id, dsc.name,
               CONVERT(nvarchar(256), dsc.value), CONVERT(nvarchar(256), dsc.value_for_secondary)
        FROM sys.database_scoped_configurations AS dsc
        WHERE dsc.is_value_default = 0;
        """;

    // Legacy CREATE RULE and CREATE DEFAULT objects. They are deprecated but still found in older
    // databases. parent_object_id = 0 leaves out the DEFAULT constraints of table columns, which
    // have the same type code but belong to their table.
    public const string LegacyRuleDefaults = """
        SELECT o.object_id, s.name, o.name, RTRIM(o.type), m.definition
        FROM sys.objects AS o
        INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        LEFT JOIN sys.sql_modules AS m ON m.object_id = o.object_id
        WHERE o.is_ms_shipped = 0 AND o.type IN ('R', 'D') AND o.parent_object_id = 0;
        """;
}
