using HD.AMR.App.Service;
using HD.AMR.App.Service.Sequence.Steps;

namespace HD.AMR.Tests;

/// <summary>택트 단축(2026-11-29) — ③ 응답 배율·③-1 측정 재사용, ⑧ 연속 피치, 틸트 기준 레이저 정착.</summary>
public class SequenceTactTests
{
    // ── ③ 깊이 응답 배율 학습 ──

    [Fact]
    public void UpdateScale_LearnsFieldRatio()
    {
        // 현장 09:39: 666.6→288.8mm, 지령 366.6mm → 비율 1.031
        var s = CameraAlignStep.UpdateScale(1.0, 666.6, 288.8, 366.6);
        Assert.InRange(s, 1.01, 1.02);   // 지수 평활 α=0.5
        s = CameraAlignStep.UpdateScale(s, 666.6, 288.8, 366.6);
        Assert.InRange(s, 1.02, 1.031);
    }

    [Theory]
    [InlineData(400.0, 390.0, 10.0)]   // 작은 이동은 학습하지 않음
    [InlineData(666.0, 200.0, 366.0)]  // 비율 1.27 — 이상치
    [InlineData(666.0, 400.0, 366.0)]  // 비율 0.73 — 이상치
    public void UpdateScale_IgnoresSmallOrOutlier(double before, double after, double moved)
        => Assert.Equal(1.0, CameraAlignStep.UpdateScale(1.0, before, after, moved));

    [Fact]
    public void UpdateScale_IsClamped()
    {
        var s = 1.0;
        for (var i = 0; i < 20; i++) s = CameraAlignStep.UpdateScale(s, 700, 295, 366);   // 비율 1.107
        Assert.Equal(CameraAlignStep.MaxScale, s);
        s = 1.0;
        for (var i = 0; i < 20; i++) s = CameraAlignStep.UpdateScale(s, 700, 368, 366);   // 비율 0.907
        Assert.Equal(CameraAlignStep.MinScale, s);
    }

    [Fact]
    public void SamePlace_ToleratesJitterOnly()
    {
        var a = new[] { -1338.8, 432.19, -178.21, -179.37, 89.6, -179.36 };
        Assert.True(CameraAlignRefineStep.SamePlace(a, new[] { -1338.79, 432.19, -178.2, -179.34, 89.6, -179.33 }));
        Assert.True(CameraAlignRefineStep.SamePlace(a, new[] { -1338.8, 432.19, -178.21, 180.6, 89.6, -179.36 }));   // ±180 감김
        Assert.False(CameraAlignRefineStep.SamePlace(a, new[] { -1327.8, 432.19, -178.21, -179.37, 89.6, -179.36 }));
        Assert.False(CameraAlignRefineStep.SamePlace(a, new[] { -1338.8, 432.19, -178.21, -179.37, 89.0, -179.36 }));
    }

    // ── ⑧ 연속 피치 ──

    [Fact]
    public void ContinuousOutward_FlatWall_NoRetreatBeyondMargin()
    {
        // 거리 그대로(280→280), 현재 280 → 끝 예상 280, 목표 300+10 까지 30mm 물러남
        var o = PeakApproachStep.PlanContinuousOutward(280, 280, 280, 3, 300);
        Assert.Equal(30, o!.Value, 3);
    }

    [Fact]
    public void ContinuousOutward_ApproachingWall_RetreatsByTrend()
    {
        // 2026-11-20 F: 피치당 −21mm, 감시에서 300 으로 물러난 뒤 남은 3피치 → 끝 예상 237, 73mm 물러남
        var o = PeakApproachStep.PlanContinuousOutward(306, 285, 285, 3, 300);
        Assert.Equal(310 - (285 - 63), o!.Value, 3);
    }

    [Fact]
    public void ContinuousOutward_RecedingWall_NeverApproaches()
    {
        // 멀어지는 면(피치당 +13mm) — 벽 쪽으로 외삽하지 않는다
        Assert.Equal(0, PeakApproachStep.PlanContinuousOutward(342, 355, 355, 2, 300)!.Value);
    }

    [Theory]
    [InlineData(300, 200, 270, 3)]   // 피치당 −100mm — 추정 불신
    [InlineData(300, 230, 300, 3)]   // 피치당 −70 × 3 = −210 → 물러남 220mm > 한계 200
    [InlineData(300, 290, 290, 0)]   // 남은 피치 없음
    public void ContinuousOutward_FallsBackToStepping(double d0, double d1, double now, int remaining)
        => Assert.Null(PeakApproachStep.PlanContinuousOutward(d0, d1, now, remaining, 300));

    // ── 틸트 기준 레이저 정착 ──

    private static List<LaserNoiseSample> Window(Func<int, double[]> values, int n = 20)
        => Enumerable.Range(0, n)
            .Select(i => new LaserNoiseSample(i * 0.05, values(i), new[] { true, true, true }, new[] { false, false, false }, 0, 0))
            .ToList();

    [Fact]
    public void CommonModeDrift_IsSettledForTilt_ButNotPerChannel()
    {
        // 현장: 세 채널이 함께 +0.3mm/s 로 흐름(상관 0.98) — 틸트는 그대로
        var w = Window(i => { var z = 345 + 0.3 * i * 0.05; return new[] { z + 0.2, z - 1.1, z + 0.4 }; });
        Assert.False(LaserSettleAnalyzer.Assess(w, 0.05, 2.0).Settled);
        Assert.True(LaserSettleAnalyzer.Assess(w, 0.05, 2.0, differentialOnly: true).Settled);
    }

    [Fact]
    public void DifferentialDrift_IsNotSettled()
    {
        // CH1 만 흐름 → 틸트가 변하는 중
        var w = Window(i => new[] { 345 + 0.3 * i * 0.05, 345.0, 345.0 });
        Assert.False(LaserSettleAnalyzer.Assess(w, 0.05, 2.0, differentialOnly: true).Settled);
    }
}
