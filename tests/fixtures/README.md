# Fixture databases

Scripted databases used by the integration and end-to-end tests. Every difference between a pair
of fixtures is intentional and documented, so a test can assert the exact comparison result.

| Script | Creates | Purpose |
|---|---|---|
| `dev.sql` | `SchemaDiff_Dev` | Source side of the basic pair |
| `prod.sql` | `SchemaDiff_Prod` | Target side of the basic pair |
| `layers.sql` | one database per run (`DbName`, `Variant`) | Layered warehouse (staging, core, mart) with risky table changes |
| `expected.md` | | Expected result of `dev.sql` against `prod.sql` |

## Running

The scripts need SQL Server 2016 or later. Each script drops and recreates its database, so it can
be run again at any time. The integration tests read the connection string from the environment
variable `SCHEMADIFF_TEST_SQL` and are skipped when it is not set.

### Windows (LocalDB)

```powershell
sqllocaldb start MSSQLLocalDB
sqlcmd -S "(localdb)\MSSQLLocalDB" -E -C -b -i tests/fixtures/dev.sql
sqlcmd -S "(localdb)\MSSQLLocalDB" -E -C -b -i tests/fixtures/prod.sql
sqlcmd -S "(localdb)\MSSQLLocalDB" -E -C -b -i tests/fixtures/layers.sql -v DbName=SchemaDiff_LayersDev Variant=DEV
sqlcmd -S "(localdb)\MSSQLLocalDB" -E -C -b -i tests/fixtures/layers.sql -v DbName=SchemaDiff_LayersProd Variant=PROD
$env:SCHEMADIFF_TEST_SQL = "Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True"
dotnet test SchemaDiff.sln
```

### Linux and macOS (SQL Server container)

LocalDB and Windows Authentication do not exist here. Run SQL Server 2022 in Docker and use a SQL
login. The image is built for x64 and runs on Apple Silicon through emulation. Choose your own
password, it must have upper and lower case letters, digits and a symbol.

```bash
export SA_PASSWORD='<your password>'
docker run -d --name schemadiff-sql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$SA_PASSWORD" \
  -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest

# sqlcmd ships inside the image, so nothing has to be installed on the host.
sql() { docker exec schemadiff-sql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$SA_PASSWORD" -b "$@"; }
until sql -Q "SELECT 1" > /dev/null 2>&1; do sleep 2; done
docker cp tests/fixtures schemadiff-sql:/tmp/fixtures
sql -i /tmp/fixtures/dev.sql
sql -i /tmp/fixtures/prod.sql
sql -i /tmp/fixtures/layers.sql -v DbName=SchemaDiff_LayersDev Variant=DEV
sql -i /tmp/fixtures/layers.sql -v DbName=SchemaDiff_LayersProd Variant=PROD

export SCHEMADIFF_TEST_SQL="Server=localhost,1433;User ID=sa;Password=$SA_PASSWORD;TrustServerCertificate=True"
dotnet test SchemaDiff.sln
```

### CI

`.github/workflows/ci.yml` does the same on every push and pull request: LocalDB on
`windows-latest` and the SQL Server 2022 service container on `ubuntu-latest`. Both legs load the
fixtures above and set `SCHEMADIFF_TEST_SQL` before the tests run.

### Platform specific tests

Saved passwords go to the secret store of the platform: DPAPI on Windows, the login keychain on
macOS (through `security`) and the Secret Service on Linux (through `secret-tool` from libsecret).
The unit tests drive the macOS and Linux stores through a fake command runner on every platform.
The round trip against the real store runs only where that store exists: the DPAPI test on
Windows, the keychain test on macOS and the Secret Service test on Linux with a desktop session.
In CI the last two are skipped.
