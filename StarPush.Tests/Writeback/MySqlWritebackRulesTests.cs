using Database.Writeback;

namespace StarPush.Tests.Writeback;

/// <summary>MySQL Writeback's rules that need no server: which servers can do it, positions, and lag.</summary>
public class MySqlWritebackRulesTests {
    [Theory]
    [InlineData("8.4.3", true)]
    [InlineData("8.4.0-commercial", true)]
    [InlineData("9.1.0", true)]
    [InlineData("8.0.39", false)]
    [InlineData("8.3.0", false)]
    [InlineData("10.11.6-MariaDB-0+deb12u1", false)]
    public void TwoWayNeedsMySql84OrLater_AndNotMariaDb(string version, bool available) {
        Assert.Equal(available, MySqlWriteback.Unavailable(version) is null);
    }

    [Fact]
    public void MariaDb_IsToldWhy() =>
        Assert.Contains("tagged GTIDs", MySqlWriteback.Unavailable("11.4.2-MariaDB"));

    [Fact]
    public void Positions_RoundTrip_AndOrderByFileThenOffset() {
        var position = BinlogPosition.Parse("binlog.000002:2104");
        Assert.Equal(new BinlogPosition("binlog.000002", 2104), position);
        Assert.Equal("binlog.000002:2104", position.ToWritebackPosition().Value);

        Assert.True(BinlogPosition.Parse("binlog.000002:9999") < BinlogPosition.Parse("binlog.000010:4"));
        Assert.True(BinlogPosition.Parse("binlog.000010:5") > BinlogPosition.Parse("binlog.000010:4"));
    }

    [Theory]
    [InlineData("binlog.000002")]
    [InlineData("binlog.000002:x")]
    [InlineData(":12")]
    public void AnythingElse_IsNotAPosition(string text) =>
        Assert.Throws<FormatException>(() => BinlogPosition.Parse(text));

    [Fact]
    public void ALagUnderHalfTheRetention_NeedsNoLook() {
        var lag = MySqlWriteback.LagOf(TimeSpan.FromDays(14), TimeSpan.FromDays(30));

        Assert.Equal(TimeSpan.FromDays(14), lag.Age);
        Assert.Null(lag.Warning);
    }

    [Fact]
    public void ALagPastHalfTheRetention_Warns_BeforeTheServerPurgesThePosition() {
        var lag = MySqlWriteback.LagOf(TimeSpan.FromDays(16), TimeSpan.FromDays(30));

        Assert.NotNull(lag.Warning);
        Assert.Equal("16 days behind the Target Database", lag.Warning.Summary);
        Assert.Contains("30 days", lag.Warning.Why);
        Assert.Contains("binlog_expire_logs_seconds", lag.Warning.Fix);
    }

    private static readonly MySqlWriteback.MySqlServerSettings Ready = new() {
        LogBin = "1", GtidMode = "ON", EnforceGtidConsistency = "ON",
        BinlogFormat = "ROW", BinlogRowImage = "FULL", BinlogRowMetadata = "FULL"
    };

    [Fact]
    public void AReadyServer_LacksNoSetting() => Assert.Empty(MySqlWriteback.UnmetSettings(Ready));

    [Fact]
    public void AMySql8ServerOutOfTheBox_LacksGtidModeAndRowMetadata_AndIsToldHowToSetEach() {
        var unmet = MySqlWriteback.UnmetSettings(Ready with { GtidMode = "OFF", EnforceGtidConsistency = "OFF", BinlogRowMetadata = "MINIMAL" });

        Assert.Equal(2, unmet.Count);
        Assert.Contains("SET PERSIST gtid_mode = ON_PERMISSIVE;", unmet[0].FixSql);
        Assert.Equal("SET PERSIST binlog_row_metadata = 'FULL';", unmet[1].FixSql);
    }

    [Theory]
    [InlineData("LogBin", "log_bin")]
    [InlineData("BinlogFormat", "binlog_format")]
    [InlineData("BinlogRowImage", "binlog_row_image")]
    public void EachOtherMissingSetting_IsAnUnmetPrerequisite(string property, string fixes) {
        var server = property switch {
            "LogBin" => Ready with { LogBin = "0" },
            "BinlogFormat" => Ready with { BinlogFormat = "MIXED" },
            _ => Ready with { BinlogRowImage = "MINIMAL" }
        };

        Assert.Contains(fixes, Assert.Single(MySqlWriteback.UnmetSettings(server)).FixSql);
    }

    [Fact]
    public void AServerThatNeverPurges_NeverWarns() =>
        Assert.Null(MySqlWriteback.LagOf(TimeSpan.FromDays(400), retention: null).Warning);
}
