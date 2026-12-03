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

    [Fact]
    public void AServerThatNeverPurges_NeverWarns() =>
        Assert.Null(MySqlWriteback.LagOf(TimeSpan.FromDays(400), retention: null).Warning);
}
