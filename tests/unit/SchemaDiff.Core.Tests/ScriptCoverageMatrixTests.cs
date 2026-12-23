using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Coverage matrix: every object kind the comparison can report as a difference must either reach
/// the deployment script or be named, with a reason, as skipped, held back or out of scope. It may
/// never be dropped silently, because the user would believe the script applies the change.
///
/// The test runs over the whole <see cref="ObjectKind"/> enum instead of a hand kept list, so a new
/// kind is covered automatically and turns the test red until the script builder handles it.
/// </summary>
public class ScriptCoverageMatrixTests
{
    private static readonly DeploymentOptions Everything = new()
    {
        AllowDataLoss = true,
        DropRemovedTypes = true,
        RecreateChangedTableTypes = true,
        GeneratedAt = "2026-12-22 00:00:00",
    };

    /// <summary>Every kind that can show up as a row of the comparison result.</summary>
    // Unknown never reaches a snapshot. Database is synthetic and covered by its own tests.
    private static IEnumerable<ObjectKind> Kinds() =>
        Enum.GetValues<ObjectKind>().Where(kind => kind is not (ObjectKind.Unknown or ObjectKind.Database));

    public static TheoryData<ObjectKind> ComparedKinds()
    {
        var data = new TheoryData<ObjectKind>();
        foreach (var kind in Kinds()) data.Add(kind);
        return data;
    }

    private static ObjectKey KeyFor(ObjectKind kind) => kind switch
    {
        ObjectKind.Schema => new ObjectKey("X_Schema", "X_Schema", kind),
        ObjectKind.Role or ObjectKind.User or ObjectKind.PartitionFunction or ObjectKind.PartitionScheme
            or ObjectKind.DdlTrigger or ObjectKind.FullTextCatalog or ObjectKind.FullTextStoplist or ObjectKind.PlanGuide
            => new ObjectKey(string.Empty, $"X_{kind}", kind),
        _ => new ObjectKey("dbo", $"X_{kind}", kind),
    };

    private static ObjectSnapshot SnapshotFor(ObjectKind kind, UInt128 hash, string body)
    {
        var snapshot = TestFactory.Obj(KeyFor(kind), hash, displayScript: body);
        snapshot.Columns = [new ColumnInfo("Id", "sys", "int", 4, 10, 0, false, null, false, false, null)];

        // Kinds whose generator reads a specific part get that part in the form extraction writes it.
        // A change of version 1 to 2 then changes what really changes on a server.
        var definition = kind switch
        {
            ObjectKind.User => $"user|type=S|schema={(hash == 1 ? "dbo" : "sales")}",
            ObjectKind.FullTextCatalog => $"ftcatalog|accent={(hash == 1 ? 1 : 0)}|default=0",
            _ => body,
        };
        Part(snapshot, "definition", definition, hash);
        if (kind == ObjectKind.Role) Part(snapshot, "owner", hash == 1 ? "owner|dbo" : "owner|app_admin", hash);
        return snapshot;
    }

    private static void Part(ObjectSnapshot snapshot, string name, string canonical, UInt128 hash)
    {
        snapshot.PartCanonical[name] = canonical;
        snapshot.Parts[name] = hash;
    }

    private static string Body(ObjectKind kind, int version) => $"CREATE {kind} [dbo].[X_{kind}] AS SELECT {version}";

    /// <summary>Where the script builder put an object: in the script, or named with a reason.</summary>
    private static string? Accounted(DeploymentScript script, ObjectKey key)
    {
        var comparer = ObjectKeyComparer.CaseInsensitive;
        if (script.Included.Contains(key, comparer)) return "included";
        if (script.Skipped.FirstOrDefault(s => comparer.Equals(s.Key, key)) is { } skipped)
            return skipped.Reason.Length > 0 ? "skipped: " + skipped.Reason : null;
        if (script.OutOfScope.Contains(key, comparer)) return "out of scope";
        if (script.HeldBack.Any(h => comparer.Equals(h.Table, key))) return "held back";
        return null;
    }

    private static void AssertAccounted(CompareResult result, ObjectKind kind, string action)
    {
        var script = DeploymentScriptBuilder.Build(result, Everything);
        var key = KeyFor(kind);
        var where = Accounted(script, key);

        Assert.True(where is not null,
            $"{kind} shows up as '{action}' in the comparison, but the script neither contains it nor names it with a reason.");
        if (where == "included")
            Assert.Contains(key.Name, script.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(ComparedKinds))]
    public void Added_object_of_every_kind_is_scripted_or_named(ObjectKind kind)
    {
        var result = SchemaComparer.Compare(
            TestFactory.Database("src", [SnapshotFor(kind, 1, Body(kind, 1))]),
            TestFactory.Database("tgt", []));

        AssertAccounted(result, kind, "Add");
    }

    [Theory]
    [MemberData(nameof(ComparedKinds))]
    public void Removed_object_of_every_kind_is_scripted_or_named(ObjectKind kind)
    {
        var result = SchemaComparer.Compare(
            TestFactory.Database("src", []),
            TestFactory.Database("tgt", [SnapshotFor(kind, 1, Body(kind, 1))]));

        AssertAccounted(result, kind, "Delete");
    }

    /// <summary>
    /// Kinds that cannot be altered in place (sequences, synonyms, alias types, partitioning, XML
    /// schema collections and others) are expected to be skipped. What is tested is that the skip
    /// is reported with a reason.
    /// </summary>
    [Theory]
    [MemberData(nameof(ComparedKinds))]
    public void Changed_object_of_every_kind_is_scripted_or_named(ObjectKind kind)
    {
        // The definition part of a schema is derived from its name and cannot change.
        if (kind == ObjectKind.Schema) return;

        var result = SchemaComparer.Compare(
            TestFactory.Database("src", [SnapshotFor(kind, 1, Body(kind, 1))]),
            TestFactory.Database("tgt", [SnapshotFor(kind, 2, Body(kind, 2))]));

        AssertAccounted(result, kind, "Change");
    }

    [Fact]
    public void A_mix_of_every_kind_and_action_leaves_nothing_unaccounted()
    {
        var kinds = Kinds().ToList();
        ObjectSnapshot Renamed(ObjectKind kind, string suffix, UInt128 hash)
        {
            var snapshot = SnapshotFor(kind, hash, Body(kind, (int)hash));
            var key = KeyFor(kind);
            var renamed = new ObjectSnapshot
            {
                Key = key with { Name = key.Name + suffix, Schema = kind == ObjectKind.Schema ? key.Schema + suffix : key.Schema },
                Hash = snapshot.Hash,
                DisplayScript = snapshot.DisplayScript?.Replace(key.Name, key.Name + suffix),
                Canonical = snapshot.Canonical,
                Columns = snapshot.Columns,
                UsesAnsiNulls = true,
                UsesQuotedIdentifier = true,
            };
            foreach (var (name, canonical) in snapshot.PartCanonical) Part(renamed, name, canonical, snapshot.Parts[name]);
            return renamed;
        }

        var source = kinds.Select(k => Renamed(k, "_added", 1))
            .Concat(kinds.Where(k => k != ObjectKind.Schema).Select(k => Renamed(k, "_changed", 1)));
        var target = kinds.Select(k => Renamed(k, "_removed", 1))
            .Concat(kinds.Where(k => k != ObjectKind.Schema).Select(k => Renamed(k, "_changed", 2)));
        var result = SchemaComparer.Compare(TestFactory.Database("src", source), TestFactory.Database("tgt", target));

        var script = DeploymentScriptBuilder.Build(result, Everything);

        var silent = result.Differences.Where(d => Accounted(script, d.Key) is null).Select(d => $"{d.Kind} {d.Key}").ToList();
        Assert.True(silent.Count == 0, "Dropped silently: " + string.Join(", ", silent));
        Assert.True(result.Differences.Count >= 3 * kinds.Count - 1);
    }

    /// <summary>
    /// The only parts of a schema that change in practice are its extended properties and its
    /// permissions. Both reach their own sections of the script.
    /// </summary>
    [Theory]
    [InlineData("extendedProperties", "ep|obj|MS_Description=Reports")]
    [InlineData("permissions", "perm|obj|GRANT SELECT TO app_user")]
    public void A_changed_schema_reaches_the_script_through_its_parts(string part, string canonical)
    {
        var key = new ObjectKey("RPT", "RPT", ObjectKind.Schema);

        ObjectSnapshot Schema(string? value)
        {
            var snapshot = TestFactory.Obj(key, value is null ? 1u : 2u, displayScript: "CREATE SCHEMA [RPT];");
            snapshot.PartCanonical["definition"] = "schema|RPT";
            snapshot.Parts["definition"] = 1;
            if (value is not null)
            {
                snapshot.PartCanonical[part] = value;
                snapshot.Parts[part] = 2;
            }
            return snapshot;
        }

        var result = SchemaComparer.Compare(
            TestFactory.Database("src", [Schema(canonical)]), TestFactory.Database("tgt", [Schema(null)]));

        var script = DeploymentScriptBuilder.Build(result, Everything);

        Assert.NotNull(Accounted(script, key));
        Assert.Contains(part == "permissions" ? "GRANT SELECT" : "MS_Description", script.Sql);
    }
}
