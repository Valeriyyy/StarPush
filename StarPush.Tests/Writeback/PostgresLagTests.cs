using Database.Writeback;

namespace StarPush.Tests.Writeback;

public class PostgresLagTests {
    [Fact]
    public void ASmallLag_IsMeasured_ButNeedsNoLook() {
        var lag = PostgresWriteback.LagOf(1024);

        Assert.Equal(1024, lag.Bytes);
        Assert.Null(lag.Warning);
    }

    [Fact]
    public void ALagPastOneGigabyte_Warns_BecauseTheServerIsKeepingItAll() {
        var lag = PostgresWriteback.LagOf(PostgresWriteback.LagAttentionBytes + 1);

        Assert.NotNull(lag.Warning);
        Assert.Equal("1024 MB behind the Target Database", lag.Warning.Summary);
        Assert.Contains("max_slot_wal_keep_size", lag.Warning.Fix);
    }
}
