using Dapper;
using Database.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Database.Repositories;

public class SqlServerRepository : RepositoryBase {
    public SqlServerRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery) : base(logger, connectionString, debugQuery) { }

    public override TargetDatabaseEngine Engine => TargetDatabaseEngine.SqlServer;

    /// <summary>SQL Server's own convention for "no schema was specified." Not shared with any other engine.</summary>
    private const string DefaultSchema = "dbo";

    #region Data Queries

    /// <summary>
    /// Runs one statement that changes rows, and returns how many it changed. Every write goes through here, so
    /// Writeback's tagged repository can tag them all (<see cref="Database.Writeback.TaggedSqlServerRepository"/>).
    /// </summary>
    protected virtual async Task<int> WriteAsync(string sql, object parameters, CancellationToken cancellationToken = default) {
        await using var connection = new SqlConnection(_connectionString);
        return await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<int> Upsert(string table, string keyColumn, Dictionary<string, object> data,
        CancellationToken cancellationToken = default) {
        var columns = string.Join(", ", data.Keys);
        var source = string.Join(", ", data.Keys.Select(k => $"@{k} AS {k}"));
        var updates = data.Keys.Where(k => !IsKey(k, keyColumn)).Select(k => $"target.{k} = source.{k}").ToList();
        var whenMatched = updates.Count == 0 ? "" : $"WHEN MATCHED THEN UPDATE SET {string.Join(", ", updates)} ";
        // HOLDLOCK makes the match and the insert one serializable step, so two writers of the same new record
        // cannot both miss the match and both insert.
        var sql = $"MERGE {table} WITH (HOLDLOCK) AS target " +
                  $"USING (SELECT {source}) AS source ON target.{keyColumn} = source.{keyColumn} " +
                  whenMatched +
                  $"WHEN NOT MATCHED THEN INSERT ({columns}) VALUES ({string.Join(", ", data.Keys.Select(k => $"source.{k}"))});";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}", "UPSERT", sql, data);
        }

        return await WriteAsync(sql, data, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<int> Update(string table, string sfFieldMapping, List<string> recordIds, Dictionary<string, object> data) {
        var setClause = string.Join(", ", data.Keys.Select(k => $"{k} = @{k}"));
        var sql = $"UPDATE {table} SET {setClause} WHERE {sfFieldMapping} IN @RecordIds";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}, RecordIds: {@RecordIds}", "UPDATE", sql, data, recordIds);
        }

        var parameters = new DynamicParameters(data);
        parameters.Add("RecordIds", recordIds);

        return await WriteAsync(sql, parameters).ConfigureAwait(false);
    }

    public override async Task<int> UpdateByKey(string table, string keyColumn, object keyValue,
        Dictionary<string, object?> data, CancellationToken cancellationToken = default) {
        var setClause = string.Join(", ", data.Keys.Select((k, i) => $"{k} = @p{i}"));
        var sql = $"UPDATE {table} SET {setClause} WHERE {keyColumn} = @KeyValue";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}", "UPDATE BY KEY", sql, data);
        }

        var parameters = new DynamicParameters();
        foreach (var (value, i) in data.Values.Select((v, i) => (v, i))) {
            parameters.Add($"p{i}", value);
        }
        parameters.Add("KeyValue", keyValue);

        return await WriteAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<IReadOnlyDictionary<string, object?>?> GetRowByKey(string table, string keyColumn,
        string keyValue, CancellationToken cancellationToken = default) {
        // Compared as text: a Writeback Failure stores the key in its text form, whatever the column's type.
        var sql = $"SELECT TOP (1) * FROM {table} WHERE CONVERT(nvarchar(4000), {keyColumn}) = @KeyValue";

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("KeyValue", keyValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
            return null;
        }

        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++) {
            row[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false) ? null : reader.GetValue(i);
        }
        return row;
    }

    public override async Task<int> Delete(string table, string sfIdColumnName, List<string> recordIds) {
        var sql = $"DELETE FROM {table} WHERE {sfIdColumnName} IN @RecordIds";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, RecordIds: {@RecordIds}", "DELETE", sql, recordIds);
        }

        return await WriteAsync(sql, new { RecordIds = recordIds }).ConfigureAwait(false);
    }

    public override Task<int> SoftDelete(string table, string sfIdColumnName, string softDeleteColumnName, List<string> recordIds) =>
        SetSoftDeleteFlag(table, sfIdColumnName, softDeleteColumnName, recordIds, deleted: true);

    public override Task<int> UnDelete(string table, string sfIdColumnName, string softDeleteColumnName, List<string> recordIds) =>
        SetSoftDeleteFlag(table, sfIdColumnName, softDeleteColumnName, recordIds, deleted: false);

    private async Task<int> SetSoftDeleteFlag(string table, string sfIdColumnName, string softDeleteColumnName,
        List<string> recordIds, bool deleted) {
        var sql = $"UPDATE {table} SET {softDeleteColumnName} = @Deleted WHERE {sfIdColumnName} IN @RecordIds";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, RecordIds: {@RecordIds}",
                deleted ? "SOFT DELETE" : "UNDELETE", sql, recordIds);
        }

        return await WriteAsync(sql, new { RecordIds = recordIds, Deleted = deleted }).ConfigureAwait(false);
    }
    #endregion

    #region Meta Queries
    public override async Task<TableMetadata?> GetTableMetadata(string tableName, string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= DefaultSchema;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var columns = await GetTableColumns(connection, schemaName, tableName, cancellationToken).ConfigureAwait(false);

        if (!columns.Any()) {
            return null; // Table doesn't exist
        }

        return new TableMetadata {
            SchemaName = schemaName,
            TableName = tableName,
            Columns = columns
        };
    }

    public override async Task<List<TableMetadata>> GetSchemaMetadata(string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= DefaultSchema;

        await using var connection = new SqlConnection(_connectionString);

        const string sql = @"
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = @SchemaName
            AND table_type = 'BASE TABLE'
            ORDER BY table_name";

        var tableNames = await connection.QueryAsync<string>(sql, new { SchemaName = schemaName }).ConfigureAwait(false);
        var tableMetadataList = new List<TableMetadata>();

        foreach (var tableName in tableNames) {
            var metadata = await GetTableMetadata(tableName, schemaName, cancellationToken).ConfigureAwait(false);
            if (metadata != null) {
                tableMetadataList.Add(metadata);
            }
        }

        return tableMetadataList;
    }

    /// <summary>Every schema holding a base table, leaving out SQL Server's own sys and INFORMATION_SCHEMA.</summary>
    public override async Task<List<string?>> GetSchemaNames(CancellationToken cancellationToken = default) {
        await using var connection = new SqlConnection(_connectionString);

        const string sql = @"
            SELECT DISTINCT table_schema
            FROM information_schema.tables
            WHERE table_type = 'BASE TABLE'
            AND table_schema NOT IN ('sys', 'INFORMATION_SCHEMA')
            ORDER BY table_schema";

        var schemas = await connection.QueryAsync<string>(
            new CommandDefinition(sql, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return schemas.Select(s => (string?)s).ToList();
    }

    private async Task<List<ColumnMetadata>> GetTableColumns(SqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT
                c.column_name as ColumnName,
                c.data_type as DataType,
                (CASE WHEN c.is_nullable = 'YES' THEN 1 ELSE 0 END) as IsNullable,
                c.column_default as DefaultValue,
                c.ordinal_position as OrdinalPosition,
                NULLIF(c.character_maximum_length, -1) as MaxLength, -- -1 is (max): no limit
                c.numeric_precision as NumericPrecision,
                c.numeric_scale as NumericScale,
                CAST(CASE WHEN s.is_identity = 1 OR s.is_computed = 1 OR s.generated_always_type <> 0
                               OR c.data_type = 'timestamp' -- rowversion's reported name
                          THEN 1 ELSE 0 END AS bit) as IsGenerated
            FROM information_schema.columns c
            JOIN sys.columns s
                ON s.object_id = OBJECT_ID(QUOTENAME(c.table_schema) + '.' + QUOTENAME(c.table_name))
                AND s.name = c.column_name
            WHERE c.table_schema = @SchemaName
            AND c.table_name = @TableName
            ORDER BY c.ordinal_position";

        var columns = (await connection.QueryAsync<ColumnMetadata>(
            sql,
            new { SchemaName = schemaName, TableName = tableName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();

        foreach (var column in columns) {
            column.ColumnConstraints = await GetColumnConstraints(connection, schemaName, tableName, column.ColumnName, cancellationToken).ConfigureAwait(false);
        }

        return columns;
    }

    private async Task<List<ColumnConstraint>> GetColumnConstraints(SqlConnection connection, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT
                tc.constraint_type as ConstraintType,
                tc.constraint_name as ConstraintName,
                ccu.table_name as ReferencedTable,
                ccu.column_name as ReferencedColumn
            FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage kcu
                ON tc.constraint_name = kcu.constraint_name
                AND tc.table_schema = kcu.table_schema
            LEFT JOIN information_schema.constraint_column_usage ccu
                ON tc.constraint_name = ccu.constraint_name
                AND tc.table_schema = ccu.table_schema
            WHERE tc.table_schema = @SchemaName
            AND tc.table_name = @TableName
            AND kcu.column_name = @ColumnName
            ORDER BY tc.constraint_type";

        return (await connection.QueryAsync<ColumnConstraint>(
            sql,
            new { SchemaName = schemaName, TableName = tableName, ColumnName = columnName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();
    }

    #endregion
}
