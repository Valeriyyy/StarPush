using Database.Models;
using Database.Repositories;
using Database.Repositories.Interfaces;
using Database.Writeback;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Database.Targets;

public sealed class MySqlEngineProfile : TargetEngineProfile {
    /// <param name="positions">
    /// Where MySQL Writeback keeps its Writeback Position; MySQL keeps none for a reader (ADR 0008). Without one,
    /// the engine offers no Writeback.
    /// </param>
    public MySqlEngineProfile(ILoggerFactory loggerFactory, IWritebackPositionStore? positions = null, bool debugQuery = false)
        : base(loggerFactory, debugQuery) {
        Writeback = positions is null ? null : new MySqlWriteback(loggerFactory, positions, debugQuery: debugQuery);
    }

    public override IWritebackCapability? Writeback { get; }

    public override TargetDatabaseEngine Engine => TargetDatabaseEngine.MySql;

    public const string SslModeOption = "sslMode";

    public override IReadOnlyList<FieldDefinition> Fields { get; } = [
        new() { Name = FieldNames.Host, Label = "Host", Kind = FieldKind.String, Required = true },
        new() { Name = FieldNames.Port, Label = "Port", Kind = FieldKind.Int, Required = true, Default = "3306" },
        new() { Name = FieldNames.DatabaseName, Label = "Database", Kind = FieldKind.String, Required = true },
        new() { Name = FieldNames.Username, Label = "Username", Kind = FieldKind.String, Required = true },
        new() { Name = FieldNames.Password, Label = "Password", Kind = FieldKind.Secret, Required = true },
        new() {
            Name = SslModeOption, Label = "SSL mode", Kind = FieldKind.Choice, Default = nameof(MySqlSslMode.Preferred),
            Choices = Enum.GetNames<MySqlSslMode>()
        }
    ];

    public override string BuildConnectionString(TargetConnectionDetails details) =>
        new MySqlConnectionStringBuilder {
            Server = details.Host,
            Port = (uint)(details.Port ?? 3306),
            Database = details.DatabaseName,
            UserID = details.Username,
            Password = details.Password,
            SslMode = details.Options.TryGetValue(SslModeOption, out var sslMode)
                ? Enum.Parse<MySqlSslMode>(sslMode, ignoreCase: true)
                : MySqlSslMode.Preferred
        }.ConnectionString;

    public override IRepository CreateRepository(string connectionString) =>
        new MySqlRepository(LoggerFactory.CreateLogger<MySqlRepository>(), connectionString, DebugQuery);
}
