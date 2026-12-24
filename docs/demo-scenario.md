# SchemaDiff Demo Scenario

A guided demo of SchemaDiff v1.0.0 on the fixture databases in `tests/fixtures`. It takes about
15 minutes and shows the whole path from comparison to deployment: compare, understand the
differences, see the risks, deploy safely, roll back, and the same with migrations and snapshots.
Every number below is what the fixtures produce. They are listed in
[tests/fixtures/expected.md](../tests/fixtures/expected.md).

## 0. Preparation (before the audience arrives)

1. Build or unpack SchemaDiff (see the [README](../README.md#install)) and check
   `schemadiff help`.
2. Start a SQL Server and load the fixtures, as described in
   [tests/fixtures/README.md](../tests/fixtures/README.md). On macOS and Linux:

   ```bash
   export SA_PASSWORD='<your password>'
   docker run -d --name schemadiff-sql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$SA_PASSWORD" \
     -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
   sql() { docker exec schemadiff-sql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$SA_PASSWORD" -b "$@"; }
   until sql -Q "SELECT 1" > /dev/null 2>&1; do sleep 2; done
   docker cp tests/fixtures schemadiff-sql:/tmp/fixtures
   sql -i /tmp/fixtures/dev.sql
   sql -i /tmp/fixtures/prod.sql
   sql -i /tmp/fixtures/layers.sql -v DbName=SchemaDiff_LayersDev Variant=DEV
   sql -i /tmp/fixtures/layers.sql -v DbName=SchemaDiff_LayersProd Variant=PROD
   ```

   On Windows use LocalDB with the `sqlcmd` lines of the fixtures README.
3. Keep a connection string at hand, for example:

   ```bash
   export CONN="Server=localhost,1433;User ID=sa;Password=$SA_PASSWORD;TrustServerCertificate=True"
   ```

4. Start the web interface in a second terminal (`web/SchemaDiff.Web` or
   `dotnet run --project src/SchemaDiff.Web -c Release`) and open <http://127.0.0.1:5290>.

The fixtures can be loaded again at any time, every script drops and recreates its database.

## 1. The problem (1 minute)

Two databases of the same application: `SchemaDiff_Dev` is what the schema should be,
`SchemaDiff_Prod` is live. Somebody has to find out what differs and deploy it without breaking
production. SSDT Schema Compare is slow on large databases and Windows only.

## 2. Compare from the command line (2 minutes)

```bash
schemadiff compare -s "$CONN;Database=SchemaDiff_Dev" -t "$CONN;Database=SchemaDiff_Prod"
echo $?
```

Expected output:

```
  Source objects : 23
  Target objects : 22
  Equal          : 19
  Added          : 2
  Removed        : 1
  Changed        : 2

  + SCHEMA [staging]
  + Procedure [dbo].[NewFeature]
  - Procedure [dbo].[LegacyProc]
  ~ Table [dbo].[Customer]   [columns, indexes]
  ~ Procedure [dbo].[GetOrderTotal]   [body]
```

The exit code is **1** (differences found). Points to make:

- `GetOrderTotal` differs in its body. `GetCustomer` has the same code with other formatting and
  comments and is **not** reported, ScriptDom normalization removes that noise.
- The system named default on `Customer.IsActive` has a different generated name in each database
  and is not reported either.

Write a report for the change request and open it in a browser:

```bash
schemadiff compare -s "$CONN;Database=SchemaDiff_Dev" -t "$CONN;Database=SchemaDiff_Prod" \
  --report html --out demo-report.html
```

The report is a single file without external resources.

## 3. The web interface (4 minutes)

1. Press **Source**, enter the server, choose **SQL Server Authentication**, enter the login.
   The database list loads by itself. Pick `SchemaDiff_Dev`. Do the same for **Target** with
   `SchemaDiff_Prod`. Point out the recent connections list and that Windows Authentication is only
   offered on Windows.
2. Press **Compare**. Show the progress bar, then the tree: Delete 1, Change 2, Add 2, 19 equal.
3. Click `dbo.Customer` and expand it. The drill-down shows the new column `Phone` and the changed
   index `IX_Customer_Email` (include changed). The definitions panel shows both CREATE statements
   side by side, ▼ jumps from the first difference to the second.
4. Click `dbo.GetOrderTotal` to show a body difference with highlighting.
5. Switch to **TR** and back to show the Turkish interface.

## 4. Risks and safe mode (3 minutes)

Now the layered fixture, where the same table changes are dangerous on one table and harmless on
the other: `FactSale` has 5,000 rows on the target, `DimEmpty` has none.

1. In the web interface set the source to `SchemaDiff_LayersDev` and the target to
   `SchemaDiff_LayersProd`, then **Compare**. Three objects changed.
2. Open the **Deployment risk** tab. `FactSale` is red: narrowing `Description` cuts values,
   `Amount` loses precision, `ObsoleteCode` is dropped with its data, `TenantId` is NOT NULL without
   a default and fails on a table with rows. `DimEmpty` has the same changes but deploys, it is
   empty.
3. With **Safe mode** on, the list below shows the 7 steps that are held back.

The same on the command line:

```bash
schemadiff script -s "$CONN;Database=SchemaDiff_LayersDev" -t "$CONN;Database=SchemaDiff_LayersProd" \
  --out layers.sql --rollback layers.rollback.sql
```

```
  Safe mode      : on
  Objects        : 3
  Held back      : 7 steps that lose data or fail on a table with rows
      Table [dbo].[DimEmpty] ObsoleteCode: Column is dropped (varchar(10)), its data is lost
      ...
      Table [dbo].[FactSale] TenantId: NOT NULL column without a default is added to a table with 5000 rows, it needs a backfill first
      ...
  Rollback       : layers.rollback.sql  (3 objects restored to the state before the script)
```

Open `layers.sql` and show the header with the held back steps, `SET XACT_ABORT ON` and the
single transaction.

## 5. Deploy, check, roll back (3 minutes)

Back to the basic pair. The deployment changes `SchemaDiff_Prod`, so reload it afterwards if the
demo is repeated.

1. Compare `SchemaDiff_Dev` with `SchemaDiff_Prod` in the web interface and press
   **Generate script**. Show the Deployment and Rollback tabs, **Copy** and **Download**.
2. Press **Run on target…** and confirm. The **Messages** tab shows the run like SSMS and ends with
   `Commands completed successfully.` and the completion time.
3. Press **Compare again**. Only `dbo.Customer` remains: `ALTER TABLE` adds `Phone` at the end of
   the table, while the source has it in the middle. Open ⚙ **Settings**, tick **Ignore column
   order**, save and compare again. The schemas are identical.

The same cycle from the command line, with the rollback:

```bash
schemadiff script -s "$CONN;Database=SchemaDiff_Dev" -t "$CONN;Database=SchemaDiff_Prod" \
  --out deploy.sql --rollback rollback.sql
sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -C -b -i deploy.sql
schemadiff compare -s "$CONN;Database=SchemaDiff_Dev" -t "$CONN;Database=SchemaDiff_Prod" --ignore-column-order
echo $?      # 0, no differences
sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -C -b -i rollback.sql
```

After the rollback `SchemaDiff_Prod` has its original schema again. Without `sqlcmd` on the host,
copy the files into the container and run them there as in step 0.

## 6. Migrations (2 minutes)

Reload the fixtures, then:

```bash
schemadiff migrate new --dir migrations -s "$CONN;Database=SchemaDiff_Dev" \
  -t "$CONN;Database=SchemaDiff_Prod" --name "customer phone"
ls migrations          # V001__customer_phone.sql and V001__customer_phone.rollback.sql
schemadiff migrate status --dir migrations -t "$CONN;Database=SchemaDiff_Prod"   # 1 pending, exit code 1
schemadiff migrate apply  --dir migrations -t "$CONN;Database=SchemaDiff_Prod"   # applied V001
schemadiff migrate status --dir migrations -t "$CONN;Database=SchemaDiff_Prod"   # 1 applied, exit code 0
schemadiff migrate drift  -t "$CONN;Database=SchemaDiff_Prod"                    # No drift
```

Change something by hand in `SchemaDiff_Prod` (for example `CREATE VIEW dbo.Hotfix AS SELECT 1 AS x`)
and run `migrate drift` again: it reports the drift and exits with 1.

## 7. Snapshots and coverage (1 minute)

```bash
schemadiff snapshot export -s "$CONN;Database=SchemaDiff_Prod" --out prod.sdsnap
schemadiff compare -s "$CONN;Database=SchemaDiff_Dev" --target-snapshot prod.sdsnap
schemadiff probe -s "$CONN;Database=SchemaDiff_Dev"
```

The snapshot comparison works without a connection to production. `probe` lists which object
classes exist in the database and that every one of them is compared.

## 8. Performance (1 minute)

Show the benchmark table from the [user guide](user-guide.md#measured-result): about 1.6 s for a
full comparison of two databases with 10,000 objects each, against 16.6 s for DacFx on the same
machine, with the same 225 differences found.

## Reset after the demo

Reload the fixtures (step 0) and delete `migrations/`, `prod.sdsnap`, the scripts and the report.
