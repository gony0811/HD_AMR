using HD.AMR.App.Data.Entities;
using HD.AMR.App.Service.Inspection;
using HD.AMR.App.Service.Sequence.Steps;

namespace HD.AMR.Tests;

/// <summary>
/// 묶음 실측 피치 배율 — 실기 2026-11-28 PU L4-R02C22: 점1→점2 1262.5mm / 5피치 = 252.5mm (도면 254.6mm).
/// 도면 피치로 옮기면 팔로워 원점이 마루에서 job 마다 밀려 5번째에 +5.8mm, 티칭 끝 마루도 +2mm 넘어갔다.
/// </summary>
public class BundlePitchScaleTests
{
    [Fact]
    public void 실측_간격으로_피치_배율을_계산한다()
    {
        var (scale, measured, reason) = BundleTeach.ComputePitchScale(1262.5, 5, 254.6);
        Assert.Null(reason);
        Assert.Equal(252.5, measured, 3);
        Assert.Equal(252.5 / 254.6, scale!.Value, 6);
    }

    [Theory]
    [InlineData(1262.5 + 254.6, 5)]   // 마루 한 칸 더 간 점2 — +20%
    [InlineData(1200.0, 5)]           // −5.7%
    public void 허용_범위를_넘으면_배율을_쓰지_않는다(double span, int count)
    {
        var (scale, _, reason) = BundleTeach.ComputePitchScale(span, count, 254.6);
        Assert.Null(scale);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData(0.0, 5, 254.6)]
    [InlineData(1262.5, 0, 254.6)]
    [InlineData(1262.5, 5, 0.0)]
    [InlineData(double.NaN, 5, 254.6)]
    public void 입력이_비정상이면_배율_없음(double span, int count, double pitch)
        => Assert.Null(BundleTeach.ComputePitchScale(span, count, pitch).Scale);

    [Fact]
    public void 팔로워_이동량은_도면_진행에_배율을_곱한다()
    {
        var k = 252.5 / 254.6;
        // ACS 이동량(AMR 오차 포함) 252.2mm, 도면 진행 255mm → 255 × k
        Assert.Equal(255 * k, InternalWorkpieceFrame.ScaledAlongMm(252.2, 255, k), 6);
        // 프레임 X 가 진행 반대면 ACS 부호를 따른다
        Assert.Equal(-255 * k, InternalWorkpieceFrame.ScaledAlongMm(-252.2, 255, k), 6);
        // 도면 좌표가 없으면 ACS 이동량에 배율
        Assert.Equal(1015.9 * k, InternalWorkpieceFrame.ScaledAlongMm(1015.9, null, k), 6);
        // 이동이 거의 없으면 그대로
        Assert.Equal(0.4, InternalWorkpieceFrame.ScaledAlongMm(0.4, 255, k), 6);
    }

    [Fact]
    public void 다섯번째_팔로워_원점이_실측_마루에_온다()
    {
        var k = 252.5 / 254.6;
        // 도면 진행 1019mm(v 2005→3024) — 실측 마루 4칸 = 1010mm. 종전 ACS 이동은 1015.9mm(+5.9mm).
        Assert.Equal(1010.6, InternalWorkpieceFrame.ScaledAlongMm(1015.9, 1019, k), 1);
    }

    [Fact]
    public void 프레임_X_방향으로_원점을_옮기고_거리를_되읽는다()
    {
        // 로그의 묶음 프레임(점1 원점, RPY) — X 축 = 점1→점2 방향.
        var frame = new[] { -1746.4, -333.7, 131.4, -179.95, -44.23, 3.73 };
        var moved = InternalWorkpieceFrame.TranslateAlongXBy(frame, 252.5);
        Assert.Equal(252.5, InternalWorkpieceFrame.AlongXOf(frame, moved), 6);
        Assert.Equal(frame[3..], moved[3..]);
        var d = Math.Sqrt(Enumerable.Range(0, 3).Sum(i => Math.Pow(moved[i] - frame[i], 2)));
        Assert.Equal(252.5, d, 6);
    }

    [Fact]
    public void 티칭_경유점은_X만_배율로_줄인다()
    {
        var k = 252.5 / 254.56;
        var w = new List<InspectionWaypoint>
        {
            new(0, 33.8, 0, true, 1, true),
            new(27.54, 11.88, 45, true, 1, true, Y: 1.5, RzDeg: 2, RxDeg: 3),
            new(254.56, 33.86, 0, true, 1, true),
        };
        var s = InspectionRunStep.ScaleWaypointsX(w, k);
        Assert.Equal(0, s[0].X, 6);
        Assert.Equal(252.5, s[2].X, 6);
        Assert.Equal(27.54 * k, s[1].X, 6);
        Assert.Equal(w[1] with { X = s[1].X }, s[1]);   // Z·θ·Y·Rz·Rx 그대로
    }
}
