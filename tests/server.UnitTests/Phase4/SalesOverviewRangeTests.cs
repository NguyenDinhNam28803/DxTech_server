using server.Infrastructure.Persistence.Conversions;
using server.Modules.Sales.Domain;
using server.Modules.Sales.Features.Admin;
using server.Shared.Text;

namespace server.UnitTests.Phase4;

public class SalesOverviewRangeTests
{
    [Fact]
    public void Day_boundaries_follow_vietnam_time_not_utc()
    {
        // 17:30 UTC ngày 30/11 = 00:30 ngày 01/12 ở Việt Nam ⇒ "hôm nay" là 01/12.
        var (fromDate, toDate, from, to) = SalesOverviewHandler.Range(new DateTimeOffset(2026, 11, 30, 17, 30, 0, TimeSpan.Zero), 7);

        Assert.Equal(new DateOnly(2026, 12, 1), toDate);
        Assert.Equal(new DateOnly(2026, 11, 25), fromDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 17, 0, 0, TimeSpan.Zero), from);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 17, 0, 0, TimeSpan.Zero), to);
        Assert.Equal(TimeSpan.Zero, from.Offset);
    }

    [Fact]
    public void One_day_range_is_exactly_today_in_vietnam()
    {
        var (fromDate, toDate, from, to) = SalesOverviewHandler.Range(new DateTimeOffset(2026, 11, 30, 16, 59, 59, TimeSpan.Zero), 1);

        Assert.Equal(new DateOnly(2026, 11, 30), fromDate);
        Assert.Equal(fromDate, toDate);
        Assert.Equal(TimeSpan.FromDays(1), to - from);
    }

    [Theory]
    [InlineData("50%", "50\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("c:\\x", "c:\\\\x")]
    [InlineData("bình thường", "bình thường")]
    public void Like_escape_neutralises_wildcards(string input, string expected) => Assert.Equal(expected, Like.Escape(input));

    [Fact]
    public void Status_query_parameter_parses_without_throwing()
    {
        Assert.True(SnakeCaseEnumConverter<OrderStatus>.TryFromProvider("pending_payment", out OrderStatus s));
        Assert.Equal(OrderStatus.PendingPayment, s);
        Assert.False(SnakeCaseEnumConverter<OrderStatus>.TryFromProvider("PendingPayment", out _));
    }
}
