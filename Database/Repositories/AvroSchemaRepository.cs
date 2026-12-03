using Dapper;
using Database.Models;
using Database.Repositories.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Database.Repositories;

public class AvroSchemaRepository : IAvroSchemaRepository {
    private readonly ILogger<AvroSchemaRepository> _logger;
    private readonly string _connectionString;
    private readonly bool _debugQuery = false;

    public AvroSchemaRepository(ILogger<AvroSchemaRepository> logger, IConfiguration configuration) {
        _logger = logger;
        _debugQuery = configuration.GetValue<bool>("DebugQuery");
        if (configuration.GetConnectionString("appDatabase") is null) {
            throw new InvalidOperationException("Db connection string is not configured.");
        }
        _connectionString = configuration.GetConnectionString("appDatabase")!;
    }

    #region Create
    /// <summary>
    /// Inserts a new Avro schema into the database.
    /// </summary>
    public async Task<int> InsertSchemaAsync(DbAvroSchema avroSchema, CancellationToken cancellationToken = default) {
        if (avroSchema?.RecordName is null || avroSchema.SchemaJson is null || avroSchema.SchemaId is null) {
            throw new ArgumentNullException(nameof(avroSchema));
        }

        const string sql = @"
            INSERT INTO salesforce.avro_schemas 
            (schema_id, record_name, schema_json)
            VALUES 
            (@SchemaId, @RecordName, @SchemaJson::jsonb)
            RETURNING id";

        var parameters = new {
            SchemaId = avroSchema.SchemaId,
            RecordName = avroSchema.RecordName,
            SchemaJson = avroSchema.SchemaJson
        };

        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, Values: {@Values}", "INSERT", sql, parameters);
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        var id = await connection.QuerySingleAsync<int>(sql, parameters).ConfigureAwait(false);
        return id;
    }
    #endregion

    #region Read
    /// <summary>
    /// Retrieves an Avro schema by schema_id.
    /// </summary>
    public async Task<DbAvroSchema?> GetSchemaBySchemaIdAsync(string schemaId, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT 
                id AS Id,
                schema_id AS SchemaId,
                record_name AS RecordName,
                schema_json AS SchemaJson,
                date_created AS DateCreated,
                date_updated AS DateUpdated
            FROM salesforce.avro_schemas
            WHERE schema_id = @SchemaId";

        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, SchemaId: {SchemaId}", "SELECT", sql, schemaId);
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        var schema = await connection.QuerySingleOrDefaultAsync<DbAvroSchema>(sql, new { SchemaId = schemaId }).ConfigureAwait(false);
        return schema;
    }

    /// <summary>
    /// Retrieves Avro schemas by record name.
    /// </summary>
    public async Task<List<DbAvroSchema>> GetSchemaByRecordNameAsync(string recordName, CancellationToken cancellationToken = default) {
        const string sql = @"
            SELECT 
                id AS Id,
                schema_id AS SchemaId,
                record_name AS RecordName,
                schema_json AS SchemaJson,
                date_created AS DateCreated,
                date_updated AS DateUpdated
            FROM salesforce.avro_schemas
            WHERE record_name = @RecordName
            ORDER BY date_created DESC";

        if (_debugQuery) {
            _logger.LogInformation("QueryType: {QueryType}, SQL: {SQL}, RecordName: {RecordName}", "SELECT", sql, recordName);
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        var schemas = (await connection.QueryAsync<DbAvroSchema>(sql, new { RecordName = recordName }).ConfigureAwait(false)).ToList();
        return schemas;
    }
    #endregion
}