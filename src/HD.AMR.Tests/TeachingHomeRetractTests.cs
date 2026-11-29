using HD.AMR.App.Service;

namespace HD.AMR.Tests;

/// <summary>Teaching 홈 이동의 벽면 후퇴 — 거리 파라미터(기본 100mm)와 TCP–벽 400mm 이하에서만 후퇴하는 판정.</summary>
public class TeachingHomeRetractTests
{
    [Theory]
    [InlineData(null, 100)]
    [InlineData(150.0, 150)]
    [InlineData(300.0, 300)]
    [InlineData(5.0, 100)]      // 범위 밖 → 기본
    [InlineData(700.0, 100)]
    [InlineData(double.NaN, 100)]
    public void 후퇴_거리는_범위_밖이나_빈_값이면_기본_100mm(double? value, double expected)
        => Assert.Equal(expected, TeachingMove.ResolveHomeRetractDistance(value));

    [Theory]
    [InlineData(null, 400)]
    [InlineData(500.0, 500)]
    [InlineData(10.0, 400)]
    public void 판정_거리는_범위_밖이나_빈_값이면_기본_400mm(double? value, double expected)
        => Assert.Equal(expected, TeachingMove.ResolveHomeRetractTrigger(value));

    [Theory]
    [InlineData(250.0, true)]
    [InlineData(400.0, true)]    // 경계 포함(이하)
    [InlineData(401.0, false)]
    [InlineData(1200.0, false)]
    [InlineData(null, true)]     // 거리를 모르면 안전하게 후퇴
    public void TCP가_벽에서_판정_거리_이하일_때만_후퇴(double? tcpWallMm, bool retract)
        => Assert.Equal(retract, TeachingMove.HomeRetractSkipReason(tcpWallMm, 400) is null);

    [Fact]
    public void depth_거리를_핸드아이_광축_성분만큼_TCP_기준으로_바꾼다()
    {
        // 광축 −Z: 카메라가 TCP 보다 툴 +Z 쪽(벽에서 먼 쪽)으로 120mm 뒤 → TCP 는 벽에 120mm 더 가깝다.
        var he = new[] { 30.0, -10.0, 120.0, 0, 0, 0 };
        Assert.Equal(380, TeachingMove.TcpWallDistanceMm(500, he, ToolAxisDir.MinusZ), 6);
        // 광축 +Z: 같은 오프셋이면 카메라가 TCP 보다 벽 쪽 → TCP 가 더 멀다.
        Assert.Equal(620, TeachingMove.TcpWallDistanceMm(500, he, ToolAxisDir.PlusZ), 6);
        // 핸드아이 없음 → depth 그대로.
        Assert.Equal(500, TeachingMove.TcpWallDistanceMm(500, null, ToolAxisDir.MinusZ), 6);
    }
}
