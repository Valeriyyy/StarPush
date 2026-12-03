using Dapper;
using Database.Models;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Database.Repositories;

public class PostgresRepository : RepositoryBase {
    private readonly NpgsqlDataSource? _dataSource;

    public PostgresRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery)
        : this(logger, connectionString, debugQuery, dataSource: null) { }

    /// <param name="dataSource">
    /// Where connections come from instead of Npgsql's shared pool for the connection string. Writeback's tagged
    /// repository passes one whose connections carry its replication origin (<see cref="Database.Writeback.TaggedPostgresRepository"/>).
    /// </param>
    protected PostgresRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery,
        NpgsqlDataSource? dataSource) : base(logger, connectionString, debugQuery) {
        _dataSource = dataSource;
    }

    private NpgsqlConnection CreateConnection() =>
        _dataSource?.CreateConnection() ?? new NpgsqlConnection(_connectionString);

    public override TargetDatabaseEngine Engine => TargetDatabaseEngine.Postgres;

    /// <summary>Postgres's own convention for "no schema was specified." Not shared with any other engine.</summary>
    private const string DefaultSchema = "public";

    #region Data Queries
    /// <inheritdoc />
    public override async Task<int> Upsert(string table, string keyColumn, Dictionary<string, object> data,
        CancellationToken cancellationToken = default) {
        var columns = string.Join(", ", data.Keys);
        var parameters = string.Join(", ", data.Keys.Select(k => $"@{k}"));
        var updates = data.Keys.Where(k => !IsKey(k, keyColumn)).Select(k => $"{k} = EXCLUDED.{k}").ToList();
        var onConflict = updates.Count == 0 ? "DO NOTHING" : $"DO UPDATE SET {string.Join(", ", updates)}";
        var sql = $"INSERT INTO {table} ({columns}) VALUES ({parameters}) ON CONFLICT ({keyColumn}) {onConflict}";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}", "UPSERT", sql, data);
        }

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(new CommandDefinition(sql, data, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }
    
    public override async Task<int> Update(string table, string sfFieldMapping, List<string> recordIds, Dictionary<string, object> data) {
        var setClause = string.Join(", ", data.Keys.Select(k => $"{k} = @{k}"));
        var sql = $"UPDATE {table} SET {setClause} WHERE {sfFieldMapping} = ANY(@RecordIds)";
        
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}, RecordIds: {@RecordIds}", "UPDATE", sql, data, recordIds);
        }

        var parameters = new DynamicParameters(data);
        parameters.Add("RecordIds", recordIds.ToArray());

        await using var connection = CreateConnection();
        var resultCount = await connection.ExecuteAsync(sql, parameters).ConfigureAwait(false);

        return resultCount;
    }

    public override async Task<int> Delete(string table, string sfIdColumnName, List<string> recordIds) {
        var sql = $"DELETE FROM {table} WHERE {sfIdColumnName} = ANY(@RecordIds)";
        // var sql = $"UPDATE {table} SET is_deleted = true WHERE sf_id = ANY(@RecordIds)";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, RecordIds: {@RecordIds}", "DELETE", sql, recordIds);
        }

        var parameters = new DynamicParameters();
        parameters.Add("RecordIds", recordIds.ToArray());

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(sql, parameters).ConfigureAwait(false);
    }

    public override async Task<int> SoftDelete(string table, string sfIdColumnName, string softDeleteColumnName, List<string> recordIds) {
        return await SetSoftDeleteFlag(table, sfIdColumnName, softDeleteColumnName, recordIds, true).ConfigureAwait(false);
    }

    public override async Task<int> UnDelete(string table, string sfIdColumnName, string softDeleteColumnName, List<string> recordIds) {
        return await SetSoftDeleteFlag(table, sfIdColumnName, softDeleteColumnName, recordIds, false).ConfigureAwait(false);
    }

    private async Task<int> SetSoftDeleteFlag(string table, string sfIdColumnName, string softDeleteColumnName,
        List<string> recordIds, bool deleted) {
        var sql = $"UPDATE {table} SET {softDeleteColumnName} = @Deleted WHERE {sfIdColumnName} = ANY(@RecordIds)";

        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, RecordIds: {@RecordIds}",
                deleted ? "SOFT DELETE" : "UNDELETE", sql, recordIds);
        }

        var parameters = new DynamicParameters();
        parameters.Add("RecordIds", recordIds.ToArray());
        parameters.Add("Deleted", deleted);

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(sql, parameters).ConfigureAwait(false);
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

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public override async Task<IReadOnlyDictionary<string, object?>?> GetRowByKey(string table, string keyColumn,
        string keyValue, CancellationToken cancellationToken = default) {
        // Compared as text: a Writeback Failure stores the key in its text form, whatever the column's type.
        var sql = $"SELECT * FROM {table} WHERE {keyColumn}::text = @KeyValue LIMIT 1";

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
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
    #endregion
    
    
    #region Meta Queries
    /// <summary>
    /// Retrieves complete metadata for a specific table including its columns.
    /// </summary>
    public override async Task<TableMetadata?> GetTableMetadata(string tableName, string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= DefaultSchema;

        await using var connection = CreateConnection();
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

    /// <summary>
    /// Retrieves metadata for all tables in a schema.
    /// </summary>
    public override async Task<List<TableMetadata>> GetSchemaMetadata(string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= DefaultSchema;

        await using var connection = CreateConnection();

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

    /// <summary>
    /// Every schema holding a base table, leaving out Postgres's own: pg_catalog, information_schema, and the
    /// pg_toast and pg_temp families.
    /// </summary>
    public override async Task<List<string?>> GetSchemaNames(CancellationToken cancellationToken = default) {
        await using var connection = CreateConnection();

        const string sql = @"
            SELECT DISTINCT table_schema
            FROM information_schema.tables
            WHERE table_type = 'BASE TABLE'
            AND table_schema <> 'information_schema'
            AND table_schema NOT LIKE 'pg\_%'
            ORDER BY table_schema";

        var schemas = await connection.QueryAsync<string>(
            new CommandDefinition(sql, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return schemas.Select(s => (string?)s).ToList();
    }

    /// <summary>
    /// Retrieves columns for a specific table with type and nullability information.
    /// </summary>
    private async Task<List<ColumnMetadata>> GetTableColumns(NpgsqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT 
                column_name as ColumnName,
                data_type as DataType,
                (is_nullable = 'YES') as IsNullable,
                column_default as DefaultValue,
                ordinal_position as OrdinalPosition,
                character_maximum_length as MaxLength,
                numeric_precision as NumericPrecision,
                numeric_scale as NumericScale,
                (is_generated = 'ALWAYS' OR coalesce(identity_generation = 'ALWAYS', false)) as IsGenerated,
                (data_type = 'USER-DEFINED' OR EXISTS (
                    SELECT 1 FROM pg_constraint con
                    JOIN pg_class rel ON rel.oid = con.conrelid
                    JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                    JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = ANY(con.conkey)
                    WHERE con.contype = 'c' AND nsp.nspname = c.table_schema AND rel.relname = c.table_name
                    AND att.attname = c.column_name)) as IsCheckConstrained
            FROM information_schema.columns c
            WHERE table_schema = @SchemaName
            AND table_name = @TableName
            ORDER BY ordinal_position";

        var columns = (await connection.QueryAsync<ColumnMetadata>(
            sql,
            new { SchemaName = schemaName, TableName = tableName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();

        // Enrich each column with its constraints
        foreach (var column in columns) {
            column.ColumnConstraints = await GetColumnConstraints(connection, schemaName, tableName, column.ColumnName, cancellationToken).ConfigureAwait(false);
        }

        return columns;
    }

    /// <summary>
    /// Retrieves constraints specific to a single column.
    /// </summary>
    private async Task<List<ColumnConstraint>> GetColumnConstraints(NpgsqlConnection connection, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default) {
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