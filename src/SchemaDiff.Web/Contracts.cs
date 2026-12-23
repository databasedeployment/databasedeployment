namespace SchemaDiff.Web;

// Types exchanged with the browser. A password only ever travels from the client to the server
// and is never part of any response.

public sealed record ConnectionDto(
    string Server,
    string? Database = null,
    string Authentication = "Windows",
    string? UserName = null,
    string? Password = null,
    bool RememberPassword = false,
    bool Encrypt = false,
    bool TrustServerCertificate = true,
    string? Id = null);

public sealed record RecentConnectionDto(
    string Id,
    string Server,
    string? Database,
    string Authentication,
    string? UserName,
    bool Encrypt,
    bool TrustServerCertificate,
    bool HasStoredPassword,
    string Label,
    DateTimeOffset LastUsed);

/// <summary>
/// Authentication methods the dialog offers, and the store that keeps saved passwords. Without a
/// store (null) the dialog does not offer to remember the password.
/// </summary>
public sealed record CapabilitiesDto(string[] AuthenticationMethods, string? SecretStore);

/// <summary>
/// Comparison options, aligned with the Schema Compare options of SSDT. Only options that the
/// comparison really applies are listed, a checkbox that does nothing would be misleading.
/// </summary>
public sealed record CompareOptionsDto(
    bool IgnoreWhitespace = true,
    bool IgnoreComments = true,
    bool IgnoreKeywordCasing = false,
    bool IgnoreSemicolons = false,
    bool IgnoreColumnOrder = false,
    bool IgnoreCollation = false,
    bool IgnoreIdentitySeed = false,
    bool IgnoreIdentityIncrement = false,
    bool IgnoreIndexPhysical = false,
    bool IgnoreFillFactor = true,
    bool IgnoreIndexPadding = false,
    bool IgnoreDataCompression = false,
    bool IgnoreAnsiNulls = true,
    bool IgnoreQuotedIdentifiers = true,
    bool IgnoreDmlTriggerState = false,
    bool IgnoreSystemNamedConstraints = true,
    bool CaseSensitiveNames = false,
    bool CaseSensitiveColumnNames = false,
    int MaxQueries = 16);

public sealed record CompareRequest(
    ConnectionDto Source,
    ConnectionDto Target,
    CompareOptionsDto? Options);

/// <summary>
/// One item inside a changed object, a node of the drill-down under an object in the result tree.
/// Category is the folder ("Columns", "Indexes" and so on), ItemType the kind of the item.
/// </summary>
public sealed record ChildChangeDto(
    string Action, string Category, string ItemType, string Name, string QualifiedName, string? Detail);

/// <summary>
/// One object that differs, seen from the target. Action is Add, Change, Delete or Indeterminate.
/// An indeterminate object could not be read on at least one side, Note says why.
/// </summary>
public sealed record ObjectChangeDto(
    string Action,
    string ObjectType,
    string Schema,
    string Name,
    ChildChangeDto[] Children,
    long? Rows,
    string? Note,
    string Risk = "Safe",
    bool WillBlock = false);

/// <summary>One finding of the risk analysis. Column is a column name or a marker such as "(table)".</summary>
public sealed record RiskFindingDto(string Column, string Risk, string Description, bool Conditional);

/// <summary>
/// Deployment risk of one table. WillBlock means the change loses data or stops the deployment
/// because the target table has rows (or its row count is unknown).
/// </summary>
public sealed record TableRiskDto(
    string Schema, string Name, string Risk, bool WillBlock, bool ConditionalOnly, long? Rows, RiskFindingDto[] Findings);

/// <summary>A removed and an added object with the same structure, most likely a rename.</summary>
public sealed record RenameDto(
    string ObjectType, string RemovedSchema, string RemovedName, string AddedSchema, string AddedName, string Basis);

public sealed record CompareResultDto(
    string RunId,
    string SourceLabel,
    string TargetLabel,
    int SourceObjects,
    int TargetObjects,
    int Equal,
    int AddCount,
    int ChangeCount,
    int DeleteCount,
    int IndeterminateCount,
    double DurationMs,
    string[] Warnings,
    ObjectChangeDto[] Changes,
    bool Truncated,
    RenameDto[] Renames,
    TableRiskDto[] Risks);

/// <summary>An object the user ticked in the tree. ObjectType is the display label of the tree.</summary>
public sealed record SelectionItemDto(string ObjectType, string Schema, string Name);

/// <summary>
/// Script generation. Safe mode is on unless AllowDataLoss is set. A null selection deploys every
/// difference, an empty one nothing.
/// </summary>
public sealed record ScriptRequest(bool AllowDataLoss = false, bool IncludeDrops = true, SelectionItemDto[]? Selection = null);

/// <summary>A step that loses data or fails on a table with rows, with the statement it belongs to.</summary>
public sealed record GatedActionDto(string Schema, string Table, string Column, string Description, string Sql);

public sealed record SkippedObjectDto(string ObjectType, string Schema, string Name, string Reason);

/// <summary>
/// The generated deployment script and its rollback, with what safe mode held back, the data loss
/// steps that remain and the objects no generator could script.
/// </summary>
public sealed record ScriptDto(
    string Sql,
    string RollbackSql,
    string FileName,
    int IncludedCount,
    GatedActionDto[] HeldBack,
    GatedActionDto[] DataLossSteps,
    SkippedObjectDto[] Skipped,
    string[] OutOfScope,
    int ExcludedCount,
    int BlockingCount,
    bool HadDependencyCycle,
    bool HasStepsOutsideTransaction,
    bool IsEmpty);

/// <summary>A script to run on the target of a comparison. The browser sends the text the user reviewed.</summary>
public sealed record ExecuteRequest(string Sql);

/// <summary>
/// Both sides of one object for the definitions panel. The script is the full text (the original
/// body of a module, the generated CREATE of a table), the text is the canonical form the
/// comparison used. A side where the object does not exist is null, and an object that could not
/// be read carries the reason instead of a definition.
/// </summary>
public sealed record ObjectDetailDto(
    string ObjectType,
    string Schema,
    string Name,
    string? SourceScript,
    string? TargetScript,
    string? SourceText,
    string? TargetText,
    string? SourceUnreadable,
    string? TargetUnreadable);
