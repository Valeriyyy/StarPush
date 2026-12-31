namespace Database.Writeback;

/// <summary>What a SQL Server and a login on it are, as far as Writeback cares.</summary>
public sealed record SqlServerFacts {
    /// <summary>SERVERPROPERTY('EngineEdition'): 4 is Express, 5 Azure SQL Database, 8 Azure SQL Managed Instance.</summary>
    public int EngineEdition { get; init; }
    public string Edition { get; init; } = "";
    public int MajorVersion { get; init; }

    /// <summary>Azure SQL Database's size, e.g. S2 or GP_Gen5_2; null elsewhere.</summary>
    public string? ServiceObjective { get; init; }

    public string DatabaseName { get; init; } = "";
    public string UserName { get; init; } = "";
    public bool IsOwner { get; init; }
    public bool IsSysadmin { get; init; }
    public bool CaptureEnabled { get; init; }

    /// <summary>Amazon RDS and Google Cloud SQL refuse sysadmin, and offer a procedure of their own instead.</summary>
    public bool HasRdsProcedure { get; init; }
    public bool HasCloudSqlProcedure { get; init; }

    public bool IsAzureDatabase => EngineEdition == 5;
    public bool IsManagedInstance => EngineEdition == 8;

    /// <summary>Whether this login may turn SQL Server CDC on or off for the database.</summary>
    public bool CanEnableCapture => IsSysadmin || HasRdsProcedure || HasCloudSqlProcedure || (IsAzureDatabase && IsOwner);

    public string EnableCaptureSql => HasRdsProcedure
        ? $"EXEC msdb.dbo.rds_cdc_enable_db {Literal(DatabaseName)};"
        : HasCloudSqlProcedure
            ? $"EXEC msdb.dbo.gcloudsql_cdc_enable_db {Literal(DatabaseName)};"
            : "EXEC sys.sp_cdc_enable_db;";

    public string DisableCaptureSql => HasRdsProcedure
        ? $"EXEC msdb.dbo.rds_cdc_disable_db {Literal(DatabaseName)};"
        : HasCloudSqlProcedure
            ? $"EXEC msdb.dbo.gcloudsql_cdc_disable_db {Literal(DatabaseName)};"
            : "EXEC sys.sp_cdc_disable_db;";

    /// <summary>
    /// What lets a login read how capturing is going. SQL Server 2022 split a narrower permission out of the old one.
    /// </summary>
    public string MonitorPermission => MajorVersion >= 16 && !IsAzureDatabase && !IsManagedInstance
        ? "VIEW DATABASE PERFORMANCE STATE"
        : "VIEW DATABASE STATE";

    private static string Literal(string text) => $"N'{text.Replace("'", "''")}'";
}
