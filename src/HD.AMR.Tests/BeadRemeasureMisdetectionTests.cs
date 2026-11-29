using HD.AMR.App.Models;
using HD.AMR.App.Service;
using HD.AMR.App.Service.Sequence.Steps;

namespace HD.AMR.Tests;

/// <summary>
/// Bead 센터링 재측정 오검출 — 실기 2026-11-29 10:32 SM L3-R02C10-4: d=+41.1 → +41.1 이동 → 재측정 −111.5mm.
/// 축 부호가 반대면 재측정이 ≈ +82(같은 부호 2배)여야 하므로 부호 문제가 아니라 재측정이 옆 선을 잡은 것이다.
/// </summary>
public class BeadRemeasureMisdetectionTests
{
    [Fact]
    public void 실기_사례는_재측정_오검출이다()
        => Assert.True(BeadCenteringStep.IsRemeasureMisdetection(41.1, 41.1, -111.5));

    [Theory]
    [InlineData(41.1, 41.1, 82.2)]    // 축 부호 반대 — 그대로 2배
    [InlineData(41.1, 41.1, 70.0)]    // 2배에서 ±30mm 안
    [InlineData(-50.0, -50.0, -95.0)]
    public void 축_부호_반대_모양이면_오검출이_아니다(double d, double moved, double residual)
        => Assert.False(BeadCenteringStep.IsRemeasureMisdetection(d, moved, residual));

    [Theory]
    [InlineData(41.1, 41.1, 3.7)]     // 정상 잔차
    [InlineData(41.1, 41.1, -25.0)]   // 기대 0 에서 ±30mm 안
    public void 기대_잔차_근처면_오검출이_아니다(double d, double moved, double residual)
        => Assert.False(BeadCenteringStep.IsRemeasureMisdetection(d, moved, residual));

    [Fact]
    public void 숫자가_아니면_오검출로_보지_않는다()
        => Assert.False(BeadCenteringStep.IsRemeasureMisdetection(41.1, 41.1, double.NaN));

    [Fact]
    public void 파일_이름에_못_쓰는_문자는_바꾼다()
    {
        Assert.Equal("JOB-CT1-L3-SM-L3-R02C10-4", BeadCenteringStep.SafeFileToken("JOB-CT1-L3-SM-L3-R02C10-4"));
        Assert.Equal("a_b", BeadCenteringStep.SafeFileToken("a/b"));
        Assert.Equal("manual", BeadCenteringStep.SafeFileToken(null));
    }

    [Fact]
    public void 이동_전_측정을_이동량만큼_옮기면_잔차는_d_빼기_이동량()
    {
        var before = new PeakMeasurement { PeakId = 1, DPixel = 62.5, DepthZ = 293, OverlayJpeg = new byte[] { 1 } };
        var moved = WeldTrackingService.ShiftedMeasurement(before, 62.5);
        Assert.Equal(0, moved.DPixel, 6);
        Assert.Same(before.OverlayJpeg, moved.OverlayJpeg);
    }
}

/// <summary>
/// 재측정 팝업에서 조그 후 수동 입력 — 실기 2026-11-29 15:17: d=+15.0 → +15.0 이동 → 재검출 0건 → 조그(cross 순 +200mm) 후
/// 수동 −61.3mm. 조그한 자리의 새 측정이라 이동 전 d 와 비교(이격 증가 판정)하지 않고 다시 센터링해야 한다.
/// </summary>
public class BeadManualAfterJogTests
{
    [Fact]
    public void 조그_후_수동_입력은_새_측정이다()
        => Assert.True(BeadCenteringStep.IsManualAfterJog(
            new BeadAssistOutcome(BeadAssistKind.Manual, null, "") { Jogs = 3, PeakOffsetMm = -154.7 }));

    [Fact]
    public void 조그_없는_수동_입력은_종전대로_비교한다()
        => Assert.False(BeadCenteringStep.IsManualAfterJog(new BeadAssistOutcome(BeadAssistKind.Manual, null, "")));

    [Theory]
    [InlineData(BeadAssistKind.AutoAccepted)]
    [InlineData(BeadAssistKind.NotAsked)]
    public void 자동_결과는_조그_후_수동이_아니다(BeadAssistKind kind)
        => Assert.False(BeadCenteringStep.IsManualAfterJog(new BeadAssistOutcome(kind, null, "") { Jogs = 1 }));
}
