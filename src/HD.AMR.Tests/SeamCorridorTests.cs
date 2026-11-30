using HD.AMR.App.Service.Sequence;
using HD.AMR.App.Service.Sequence.Steps;

namespace HD.AMR.Tests;

/// <summary>용접선 범위 제한(실기 2026-11-30 22:40 SL 묶음 점2 — 평탄면 탐색이 용접선 끝보다 SM 쪽으로 ~104mm 올라가 EMO).</summary>
public class SeamCorridorTests
{
    // 그날 SL 용접선 방향(BASE) — 피치 이동 [-179.4, +4.6, +180.6] / 254.6mm.
    private static readonly double[] Dir = { -179.4, 4.6, 180.6 };
    private static readonly double[] Point1 = { -1260.1, 523.5, -894.1, -0.6, 45.2, -1.5 };

    private static double[] Along(double mm)
    {
        var n = Math.Sqrt(Dir.Sum(v => v * v));
        return new[] { Point1[0] + Dir[0] / n * mm, Point1[1] + Dir[1] / n * mm, Point1[2] + Dir[2] / n * mm };
    }

    [Fact]
    public void BundlePoint2_FlatSearchPastSeamEnd_Rejected()
    {
        var c = SeamCorridor.Build(Dir, 509.2, Point1, null, pitchDir: 1, marginMm: 50, mapToleranceMm: 150)!;
        Assert.Equal("점1 실측", c.Basis);
        Assert.Null(c.Check(Along(509.2), "점2"));             // 점2 = 용접선 끝
        Assert.Null(c.Check(Along(509.2 * 1.02 + 49), "점2"));  // 피치 배율 허용 + 여유 안
        var why = c.Check(Along(509.2 + 104), "평탄면 후보");   // 그날 재시도 자리
        Assert.NotNull(why);
        Assert.Contains("용접선 범위 밖", why);
        Assert.Null(c.Check(Along(509.2 - 130), "평탄면 후보")); // 아래(점1 쪽) 후보는 허용
    }

    [Fact]
    public void BeforePoint1_MapBasis_AddsTolerance()
    {
        var c = SeamCorridor.Build(Dir, 254.6, null, Point1, 1, 50, 150)!;
        Assert.Equal("도면 용접선 점", c.Basis);
        Assert.Equal(-200, c.MinMm, 6);
        Assert.Null(c.Check(Along(-190), "Peak1"));
        Assert.NotNull(c.Check(Along(-210), "Peak1"));
    }

    [Fact]
    public void NegativePitchDir_RangeFlips()
    {
        var c = SeamCorridor.Build(Dir, 254.6, Point1, null, -1, 50, 150)!;
        Assert.Null(c.Check(Along(-254.6), "점2"));
        Assert.NotNull(c.Check(Along(+60), "점2"));
    }

    [Fact]
    public void CrossSeamOffset_Ignored()
    {
        var c = SeamCorridor.Build(new[] { 1.0, 0, 0 }, 300, new[] { 0.0, 0, 0 }, null, 1, 50, 150)!;
        Assert.Null(c.Check(new[] { 100.0, 400, -300 }, "횡이동"));   // 용접선 옆·면 법선 방향은 보지 않는다
    }

    // 실기 2026-12-01 02:42 SM L2-R01C05-2(가로 정렬 끔): depth 카메라 센터 평행이동으로 TCP 가 용접선 방향 −203mm 비켜 선 채
    // Peak1 센터링 목표 −272mm → 범위(−200) 밖으로 거부. 카메라가 보는 자리(−69mm)로 판정해야 한다.
    [Fact]
    public void CameraShift_MapBasis_ChecksCameraPoint()
    {
        var c = SeamCorridor.Build(new[] { 1.0, 0, 0 }, 360, null, new[] { 0.0, 0, 0 }, 1, 50, 150)!;
        Assert.NotNull(c.Check(new[] { -272.0, 0, 0 }, "Peak1"));
        var shifted = c with { ShiftBase = new[] { -203.0, 0, 0 } };
        Assert.Null(shifted.Check(new[] { -272.0, 0, 0 }, "Peak1"));
        Assert.NotNull(shifted.Check(new[] { -420.0, 0, 0 }, "Peak1"));   // 카메라 자리 −217 → 여전히 밖
    }

    [Fact]
    public void ShiftInBase_IdentityPose()
    {
        var v = SeamCorridor.ShiftInBase(new[] { 10.0, 20, 30, 0, 0, 0 }, new[] { -20.0, 203, 0, 0, 0, 0 });
        Assert.Equal(-20, v[0], 6);
        Assert.Equal(203, v[1], 6);
        Assert.Equal(0, v[2], 6);
    }

    [Fact]
    public void MissingInputs_NoLimit()
    {
        Assert.Null(SeamCorridor.Build(null, 300, Point1, null, 1, 50, 150));
        Assert.Null(SeamCorridor.Build(Dir, 0, Point1, null, 1, 50, 150));
        Assert.Null(SeamCorridor.Build(Dir, 300, null, null, 1, 50, 150));
    }

    [Fact]
    public void ToolOffset_UsesToolFrame()
    {
        // 툴 프레임이 BASE 와 같으면(자세 0) 툴 +X 100mm = BASE +X 100mm.
        var c = SeamCorridor.Build(new[] { 1.0, 0, 0 }, 100, new[] { 0.0, 0, 0 }, null, 1, 10, 0)!;
        var anchor = new[] { 50.0, 0, 0, 0, 0, 0 };
        Assert.Null(c.CheckToolOffset(anchor, new[] { 50.0, 0, 0, 0, 0, 0 }, "이동"));
        Assert.NotNull(c.CheckToolOffset(anchor, new[] { 80.0, 0, 0, 0, 0, 0 }, "이동"));
    }

    [Fact]
    public void Length_BundleLeaderUsesPoint2_ElseSeam()
    {
        var ctx = new SequenceContext
        {
            SeamStartW = new[] { 24.39, 17.165, 0.0 },
            SeamEndW = new[] { 24.39, 17.165, 0.2546 },
        };
        Assert.Equal(254.6, SeamCorridor.LengthOf(ctx), 3);

        ctx.Bag[BundleTeach.ActiveKey] = true;
        ctx.Bag[BundleTeach.DissolvedKey] = false;
        ctx.Bag[BundleTeach.FirstStartKey] = new[] { 24.39, 17.165, 0.0 };
        ctx.Bag[BundleTeach.Point2Key] = new[] { 24.39, 17.165, 0.5092 };
        Assert.Equal(509.2, SeamCorridor.LengthOf(ctx), 3);

        ctx.Bag[BundleTeach.DissolvedKey] = true;   // 묶음이 풀리면 이 용접선만
        Assert.Equal(254.6, SeamCorridor.LengthOf(ctx), 3);
    }
}
