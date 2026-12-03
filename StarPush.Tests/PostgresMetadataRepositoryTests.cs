using Database.Models;
using Database.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

namespace StarPush.Tests;

/// <summary>
/// Integration tests for the Postgres metadata queries, against a real database.
/// </summary>
/// <remarks>
/// The connection string comes from the <c>STARPUSH_TEST_TARGET_DATABASE</c> environment variable — the
/// target database no longer lives in appsettings.json — and every test skips when it is unset. A failure here
/// says something about the database that was reachable, not about the code under test.
/// </remarks>
[Collection(PostgresTargetDatabase.Name)]
public class PostgresMetadataRepositoryTests {
    private const string ConnectionStringVariable = "STARPUSH_TEST_TARGET_DATABASE";

    private static PostgresRepository Repository() {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString),
            $"Set {ConnectionStringVariable} to a Postgres connection string to run this test.");

        return new PostgresRepository(NullLogger<PostgresRepository>.Instance, connectionString!, debugQuery: false);
    }

    [Fact(DisplayName = "Can retrieve table metadata for existing table")]
    public async Task GetTableMetadata_WithValidTable_ReturnsMetadata() {
        // This test requires the database to have at least one table
        // It demonstrates the usage of the metadata repository
        
        // Try to get metadata for a known system table
        var metadata = await Repository().GetTableMetadata("salesforce_mapped_fields", "public",
            cancellationToken: TestContext.Current.CancellationToken);
        
        // If the table exists, verify the structure
        if (metadata != null) {
            Assert.NotNull(metadata);
            Assert.NotEmpty(metadata.TableName);
            Assert.NotEmpty(metadata.Columns);
        }
    }

    [Fact(DisplayName = "Returns null for non-existent table")]
    public async Task GetTableMetadata_WithInvalidTable_ReturnsNull() {
        var metadata = await Repository().GetTableMetadata("nonexistent_table_xyz_123", "public",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(metadata);
    }

    [Fact(DisplayName = "Lists every schema holding a user table, and none of Postgres's own")]
    public async Task GetSchemaNames_ListsUserSchemasOnly() {
        var repository = Repository();

        var schemas = await repository.GetSchemaNames(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("pg_catalog", schemas);
        Assert.DoesNotContain("information_schema", schemas);
        Assert.DoesNotContain(schemas, s => s is null || s.StartsWith("pg_", StringComparison.Ordinal));
        foreach (var schema in schemas) {
            Assert.NotEmpty(await repository.GetSchemaMetadata(schema, TestContext.Current.CancellationToken));
        }
    }

    [Fact(DisplayName = "Can retrieve schema metadata")]
    public async Task GetSchemaMetadata_ReturnsAllTables() {
        var metadata = await Repository().GetSchemaMetadata("public",
            cancellationToken: TestContext.Current.CancellationToken);
        
        // Should return a list (may be empty if no tables exist)
        Assert.NotNull(metadata);
        Assert.IsType<List<TableMetadata>>(metadata);
    }

    [Fact(DisplayName = "Column metadata contains required fields")]
    public async Task GetTableMetadata_ColumnMetadataIsComplete() {
        var metadata = await Repository().GetTableMetadata("salesforce_mapped_fields", "public",
            cancellationToken: TestContext.Current.CancellationToken);

        if (metadata?.Columns.Any() == true) {
            var column = metadata.Columns.First();

            Assert.NotNull(column.ColumnName);
            Assert.NotNull(column.DataType);
            Assert.True(column.OrdinalPosition > 0);
        }
    }

    /// <summary>
    /// A caller that expresses "no schema" (null) must reach the same table Postgres's own default schema
    /// does — the shared IRepository interface no longer defaults to "public" itself; PostgresRepository does.
    /// </summary>
    [Fact(DisplayName = "Null schema defaults to public for table metadata")]
    public async Task GetTableMetadata_WithNullSchema_DefaultsToPublic() {
        var repository = Repository();

        var withNull = await repository.GetTableMetadata("salesforce_mapped_fields", null,
            cancellationToken: TestContext.Current.CancellationToken);
        var withPublic = await repository.GetTableMetadata("salesforce_mapped_fields", "public",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(withPublic?.TableName, withNull?.TableName);
        Assert.Equal(withPublic?.Columns.Count, withNull?.Columns.Count);
    }

    [Fact(DisplayName = "Null schema defaults to public for schema metadata")]
    public async Task GetSchemaMetadata_WithNullSchema_DefaultsToPublic() {
        var repository = Repository();

        var withNull = await repository.GetSchemaMetadata(null,
            cancellationToken: TestContext.Current.CancellationToken);
        var withPublic = await repository.GetSchemaMetadata("public",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(withPublic.Select(t => t.TableName).OrderBy(n => n),
            withNull.Select(t => t.TableName).OrderBy(n => n));
    }
}
