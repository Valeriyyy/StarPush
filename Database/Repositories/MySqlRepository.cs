using Dapper;
using Database.Models;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Database.Repositories;

public class MySqlRepository : RepositoryBase {
    /// <summary>
    /// MySQL has no schema separate from its database, so "no schema was specified" resolves to the database
    /// this connection already points at, parsed once from the connection string — not a shared literal like
    /// Postgres's "public", since it's specific to this one connection.
    /// </summary>
    private readonly string _defaultSchema;

    private readonly MySqlDataSource? _dataSource;

    public MySqlRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery)
        : this(logger, connectionString, debugQuery, dataSource: null) { }

    /// <param name="dataSource">
    /// Where connections come from instead of MySqlConnector's shared pool for the connection string. Writeback's
    /// tagged repository passes one whose connections carry its GTID tag (<see cref="Database.Writeback.TaggedMySqlRepository"/>).
    /// </param>
    protected MySqlRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery,
        MySqlDataSource? dataSource) : base(logger, connectionString, debugQuery) {
        _defaultSchema = new MySqlConnectionStringBuilder(connectionString).Database;
        _dataSource = dataSource;
    }

    private MySqlConnection CreateConnection() =>
        _dataSource?.CreateConnection() ?? new MySqlConnection(_connectionString);

    public override TargetDatabaseEngine Engine => TargetDatabaseEngine.MySql;

    #region Data Queries
    /// <inheritdoc />
    public override async Task<int> Upsert(string table, string keyColumn, Dictionary<string, object> data,
        CancellationToken cancellationToken = default) {
        var columns = string.Join(", ", data.Keys);
        var parameters = string.Join(", ", data.Keys.Select(k => $"@{k}"));
        // VALUES() rather than the 8.0.19 row alias, so MariaDB and older MySQL servers accept it too. With
        // nothing but the key to write, the key is set to itself: MySQL has no DO NOTHING.
        var updates = data.Keys.Where(k => !IsKey(k, keyColumn)).Select(k => $"{k} = VALUES({k})").ToList();
        var onDuplicate = updates.Count == 0 ? $"{keyColumn} = {keyColumn}" : string.Join(", ", updates);
        var sql = $"INSERT INTO {table} ({columns}) VALUES ({parameters}) ON DUPLICATE KEY UPDATE {onDuplicate}";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}", "UPSERT", sql, data);
        }

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(new CommandDefinition(sql, data, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public override async Task<int> Update(string table, string sfFieldMapping, List<string> recordIds, Dictionary<string, object> data) {
        var setClause = string.Join(", ", data.Keys.Select(k => $"{k} = @{k}"));
        var sql = $"UPDATE {table} SET {setClause} WHERE {sfFieldMapping} IN @RecordIds";
        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}, RecordIds: {@RecordIds}", "UPDATE", sql, data, recordIds);
        }

        var parameters = new DynamicParameters(data);
        parameters.Add("RecordIds", recordIds);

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
        var sql = $"SELECT * FROM {table} WHERE CAST({keyColumn} AS CHAR) = @KeyValue LIMIT 1";

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new MySqlCommand(sql, connection);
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

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(sql, new { RecordIds = recordIds }).ConfigureAwait(false);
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

        await using var connection = CreateConnection();
        return await connection.ExecuteAsync(sql, new { RecordIds = recordIds, Deleted = deleted }).ConfigureAwait(false);
    }
    #endregion

    #region Meta Queries
    public override async Task<TableMetadata?> GetTableMetadata(string tableName, string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= _defaultSchema;

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var columns = await GetTableColumns(connection, schemaName, tableName, cancellationToken).ConfigureAwait(false);
        var constraints = await GetTableConstraints(connection, schemaName, tableName, cancellationToken).ConfigureAwait(false);

        if (!columns.Any()) {
            return null; // Table doesn't exist
        }

        return new TableMetadata {
            SchemaName = schemaName,
            TableName = tableName,
            Columns = columns,
            Constraints = constraints
        };
    }

    public override async Task<List<TableMetadata>> GetSchemaMetadata(string? schemaName = null, CancellationToken cancellationToken = default) {
        schemaName ??= _defaultSchema;

        await using var connection = CreateConnection();

        const string sql = @"
            SELECT TABLE_NAME as TableName
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @SchemaName
            AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME";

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
    /// Only the database the Target Connection names. A MySQL schema is a database, and the connection was
    /// proved against that one; other databases on the server are not this Target Database.
    /// </summary>
    public override Task<List<string?>> GetSchemaNames(CancellationToken cancellationToken = default) =>
        Task.FromResult<List<string?>>([_defaultSchema]);

    private async Task<List<ColumnMetadata>> GetTableColumns(MySqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT
                COLUMN_NAME as ColumnName,
                DATA_TYPE as DataType,
                (IS_NULLABLE = 'YES') as IsNullable,
                COLUMN_DEFAULT as DefaultValue,
                ORDINAL_POSITION as OrdinalPosition,
                CHARACTER_MAXIMUM_LENGTH as MaxLength,
                NUMERIC_PRECISION as NumericPrecision,
                NUMERIC_SCALE as NumericScale,
                (EXTRA LIKE '%GENERATED%') as IsGenerated
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @SchemaName
            AND TABLE_NAME = @TableName
            ORDER BY ORDINAL_POSITION";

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

    /// <summary>
    /// Unlike Postgres/SQL Server, MySQL's key_column_usage already carries REFERENCED_TABLE_NAME and
    /// REFERENCED_COLUMN_NAME directly for foreign-key rows — there is no constraint_column_usage view to
    /// join against, because MySQL has nothing else that information could live in.
    /// </summary>
    private async Task<List<ConstraintMetadata>> GetTableConstraints(MySqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT
                tc.CONSTRAINT_NAME as ConstraintName,
                tc.CONSTRAINT_TYPE as ConstraintType,
                GROUP_CONCAT(DISTINCT kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION SEPARATOR ', ') as ColumnList,
                MAX(kcu.REFERENCED_TABLE_NAME) as ReferencedTableName,
                MAX(kcu.REFERENCED_COLUMN_NAME) as ReferencedColumnName
            FROM information_schema.TABLE_CONSTRAINTS tc
            JOIN information_schema.KEY_COLUMN_USAGE kcu
                ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
                AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA
                AND tc.TABLE_NAME = kcu.TABLE_NAME
            WHERE tc.TABLE_SCHEMA = @SchemaName
            AND tc.TABLE_NAME = @TableName
            GROUP BY tc.CONSTRAINT_NAME, tc.CONSTRAINT_TYPE
            ORDER BY tc.CONSTRAINT_TYPE, tc.CONSTRAINT_NAME";

        var constraintRows = (await connection.QueryAsync<dynamic>(
            sql,
            new { SchemaName = schemaName, TableName = tableName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();

        var constraints = new List<ConstraintMetadata>();
        foreach (var row in constraintRows) {
            var columns = ((string)row.ColumnList ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries).ToList();

            constraints.Add(new ConstraintMetadata {
                ConstraintName = row.ConstraintName,
                ConstraintType = row.ConstraintType,
                Columns = columns,
                ReferencedTableName = row.ReferencedTableName,
                ReferencedColumns = string.IsNullOrEmpty(row.ReferencedColumnName)
                    ? []
                    : [row.ReferencedColumnName]
            });
        }

        return constraints;
    }

    private async Task<List<ColumnConstraint>> GetColumnConstraints(MySqlConnection connection, string schemaName, string tableName, string columnName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT
                tc.CONSTRAINT_TYPE as ConstraintType,
                tc.CONSTRAINT_NAME as ConstraintName,
                kcu.REFERENCED_TABLE_NAME as ReferencedTable,
                kcu.REFERENCED_COLUMN_NAME as ReferencedColumn
            FROM information_schema.TABLE_CONSTRAINTS tc
            JOIN information_schema.KEY_COLUMN_USAGE kcu
                ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
                AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA
                AND tc.TABLE_NAME = kcu.TABLE_NAME
            WHERE tc.TABLE_SCHEMA = @SchemaName
            AND tc.TABLE_NAME = @TableName
            AND kcu.COLUMN_NAME = @ColumnName
            ORDER BY tc.CONSTRAINT_TYPE";

        return (await connection.QueryAsync<ColumnConstraint>(
            sql,
            new { SchemaName = schemaName, TableName = tableName, ColumnName = columnName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();
    }

    public override async Task<List<ConstraintMetadata>> GetForeignKeys(string tableName, string? schemaName = null) {
        schemaName ??= _defaultSchema;

        await using var connection = CreateConnection();

        const string sql = @"
            SELECT
                tc.CONSTRAINT_NAME as ConstraintName,
                'FOREIGN KEY' as ConstraintType,
                GROUP_CONCAT(DISTINCT kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION SEPARATOR ', ') as ColumnList,
                MAX(kcu.REFERENCED_TABLE_NAME) as ReferencedTableName,
                GROUP_CONCAT(DISTINCT kcu.REFERENCED_COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION SEPARATOR ', ') as ReferencedColumnList
            FROM information_schema.TABLE_CONSTRAINTS tc
            JOIN information_schema.KEY_COLUMN_USAGE kcu
                ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
                AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA
                AND tc.TABLE_NAME = kcu.TABLE_NAME
            WHERE tc.TABLE_SCHEMA = @SchemaName
            AND tc.TABLE_NAME = @TableName
            AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY'
            GROUP BY tc.CONSTRAINT_NAME
            ORDER BY tc.CONSTRAINT_NAME";

        var foreignKeyRows = (await connection.QueryAsync<dynamic>(
            sql,
            new { SchemaName = schemaName, TableName = tableName },
            commandTimeout: 30
        ).ConfigureAwait(false)).ToList();

        var foreignKeys = new List<ConstraintMetadata>();
        foreach (var row in foreignKeyRows) {
            var columns = ((string)row.ColumnList ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries).ToList();
            var refColumns = ((string)row.ReferencedColumnList ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries).ToList();

            foreignKeys.Add(new ConstraintMetadata {
                ConstraintName = row.ConstraintName,
                ConstraintType = "FOREIGN KEY",
                Columns = columns,
                ReferencedTableName = row.ReferencedTableName,
                ReferencedColumns = refColumns
            });
        }

        return foreignKeys;
    }
    #endregion
}
