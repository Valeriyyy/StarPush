namespace StarPush.Tests;

/// <summary>Tests that read the MySQL test server's binary log run one class at a time: a reader's server id is unique.</summary>
[CollectionDefinition(Name)]
public sealed class MySqlTargetDatabase {
    public const string Name = "MySQL target database";
}
