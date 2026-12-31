using Database.Writeback;

namespace StarPush.Tests;

/// <summary>What SQL Server Writeback decides without a server: which ones can do Two-way, and when to warn.</summary>
public class SqlServerWritebackRulesTests {
    [Theory]
    [InlineData(3, "Enterprise Developer Edition (64-bit)", 15, null, null)]
    [InlineData(2, "Standard Edition (64-bit)", 16, null, null)]
    [InlineData(2, "Standard Edition (64-bit)", 14, null, "too old")]
    [InlineData(4, "Express Edition (64-bit)", 17, null, "Express")]
    [InlineData(2, "Web Edition (64-bit)", 16, null, "Web")]
    [InlineData(5, "SQL Azure", 12, "S2", "S3")]
    [InlineData(5, "SQL Azure", 12, "S3", null)]
    [InlineData(5, "SQL Azure", 12, "GP_Gen5_2", null)]
    [InlineData(8, "SQL Azure", 12, null, null)]
    public void OnlyServersWithChangeDataCapture_CanDoTwoWay(int engineEdition, string edition, int version, string? size, string? reason) {
        var unavailable = SqlServerWriteback.Unavailable(new SqlServerFacts {
            EngineEdition = engineEdition, Edition = edition, MajorVersion = version, ServiceObjective = size
        });

        if (reason is null) {
            Assert.Null(unavailable);
        } else {
            Assert.Contains(reason, unavailable);
        }
    }

    [Fact]
    public void EachHost_TurnsCaptureOnItsOwnWay() {
        var rds = new SqlServerFacts { DatabaseName = "it's", HasRdsProcedure = true };
        Assert.True(rds.CanEnableCapture);
        Assert.Equal("EXEC msdb.dbo.rds_cdc_enable_db N'it''s';", rds.EnableCaptureSql);

        Assert.Contains("gcloudsql_cdc_disable_db", new SqlServerFacts { HasCloudSqlProcedure = true }.DisableCaptureSql);
        Assert.True(new SqlServerFacts { EngineEdition = 5, IsOwner = true }.CanEnableCapture);
        // Elsewhere db_owner is not enough: it takes a sysadmin.
        Assert.False(new SqlServerFacts { EngineEdition = 3, IsOwner = true }.CanEnableCapture);
    }

    private static readonly TimeSpan Retention = TimeSpan.FromDays(3);

    [Fact]
    public void Lag_WarnsPastHalfTheRetention() {
        var healthy = new SqlServerCaptureHealth { Quiet = TimeSpan.FromSeconds(5) };

        Assert.Null(SqlServerWriteback.LagOf(TimeSpan.FromHours(35), Retention, healthy).Warning);
        Assert.NotNull(SqlServerWriteback.LagOf(TimeSpan.FromHours(37), Retention, healthy).Warning);
    }

    [Fact]
    public void CapturingThatStoppedOrFails_IsWarnedAbout_ThoughNothingLooksBehind() {
        var stopped = SqlServerWriteback.LagOf(TimeSpan.Zero, Retention, new SqlServerCaptureHealth { Quiet = TimeSpan.FromMinutes(11) });
        Assert.Contains("stopped capturing", stopped.Warning!.Summary);
        Assert.Contains("sp_cdc_start_job", stopped.Warning.Fix);

        var failing = SqlServerWriteback.LagOf(TimeSpan.Zero, Retention,
            new SqlServerCaptureHealth { Quiet = TimeSpan.Zero, Error = "The transaction log is full (error 9002)" });
        Assert.Contains("error 9002", failing.Warning!.Why);

        // The login may not see how capturing is going: that alone is no reason to alarm.
        Assert.Null(SqlServerWriteback.LagOf(TimeSpan.Zero, Retention, null).Warning);
    }

    [Fact]
    public void CommitLsns_SortInLogOrder_AndSurviveBeingStored() {
        var early = CommitLsn.From([0, 0, 0, 0x2F, 0, 0, 3, 0xC0, 0, 0x0E]);
        var late = CommitLsn.From([0, 0, 0, 0x2F, 0, 0, 3, 0xD8, 0, 0x08]);

        Assert.True(CommitLsn.Zero < early && early < late);
        Assert.Equal(0, default(CommitLsn).CompareTo(CommitLsn.Zero));
        Assert.Equal(late, CommitLsn.From(late.ToWritebackPosition()));
        Assert.Throws<FormatException>(() => CommitLsn.From(new WritebackPosition("binlog.000002:4")));
    }
}
