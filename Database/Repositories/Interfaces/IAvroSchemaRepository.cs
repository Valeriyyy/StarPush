using Database.Models;

namespace Database.Repositories.Interfaces;

public interface IAvroSchemaRepository {
    Task<int> InsertSchemaAsync(DbAvroSchema avroSchema, CancellationToken cancellationToken = default);
    Task<DbAvroSchema?> GetSchemaBySchemaIdAsync(string schemaId, CancellationToken cancellationToken = default);
    Task<List<DbAvroSchema>> GetSchemaByRecordNameAsync(string recordName, CancellationToken cancellationToken = default);
}