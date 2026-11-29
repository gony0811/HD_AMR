using HD.AMR.App.Service;
using HD.AMR.App.Service.Sequence.Steps;
using Xunit;

namespace HD.AMR.Tests;

public class LaserWdOutlierFilterTests
{
    [Theory]
    [InlineData(300.0, 300.5, 299.8, -1)]   // 평행 면 — 튐 없음
    [InlineData(312.0, 300.0, 300.5, 0)]    // CH1 +11.75
    [InlineData(300.0, 295.0, 300.4, 1)]    // CH2 −5.2
    [InlineData(300.0, 300.4, 304.3, 2)]    // CH3 +4.1
    [InlineData(300.0, 303.0, 300.5, -1)]   // 3mm 차 — 기준(4mm) 미만
    [InlineData(300.0, 310.0, 303.0, -1)]   // 나머지 둘이 3mm 갈라짐 — 단일 튐 아님
    public void Find_detects_single_channel(double a, double b, double c, int expected)
        => Assert.Equal(expected, LaserWdOutlierFilter.Find(new[] { a, b, c }).Channel);

    [Fact]
    public void Apply_replaces_outlier_with_peer_mean_so_average_is_two_channel_mean()
    {
        var (v, ch, dev) = LaserWdOutlierFilter.Apply(new[] { 300.0, 315.0, 301.0 });
        Assert.Equal(1, ch);
        Assert.Equal(14.5, dev, 6);
        Assert.Equal(300.5, v.Average(), 6);
    }

    [Fact]
    public void Apply_keeps_values_when_no_outlier()
    {
        var input = new[] { 300.0, 300.6, 299.9 };
        var (v, ch, _) = LaserWdOutlierFilter.Apply(input);
        Assert.Equal(-1, ch);
        Assert.Equal(input, v);
    }

    [Fact]
    public void Tilt_of_five_degrees_is_not_flagged()
    {
        // CH2 는 CH1·CH3 중점에서 ~33mm — 5° 기울기면 ~2.9mm 차, 튐으로 보면 안 된다.
        var d2 = 300 + 33 * Math.Tan(5 * Math.PI / 180);
        Assert.Equal(-1, LaserWdOutlierFilter.Find(new[] { 300.0, d2, 300.0 }).Channel);
    }

    [Fact]
    public void DescribeExcluded_reports_channel_and_count()
    {
        var w = new[]
        {
            (-1, 0.0, new[] { 300.0, 300.2, 300.1 }),
            (1, 12.3, new[] { 301.2, 313.5, 301.4 }),
            (1, 12.1, new[] { 301.2, 313.3, 301.2 }),
        };
        var s = LaserWorkingDistanceStep.DescribeExcluded(w);
        Assert.NotNull(s);
        Assert.Contains("CH2", s);
        Assert.Contains("3샘플 중 2개", s);
        Assert.Contains("CH1·CH3", s);
        Assert.Null(LaserWorkingDistanceStep.DescribeExcluded(new[] { w[0] }));
    }
}
