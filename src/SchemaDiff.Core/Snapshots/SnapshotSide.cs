namespace SchemaDiff.Core.Snapshots;

/// <summary>Which side of an offline comparison the snapshot file stands for.</summary>
public enum SnapshotSide
{
    /// <summary>The snapshot is what the schema should be. The live database is what gets deployed to.</summary>
    Source,

    /// <summary>The snapshot is the state to deploy to, for example a production database that cannot be reached.</summary>
    Target,
}
