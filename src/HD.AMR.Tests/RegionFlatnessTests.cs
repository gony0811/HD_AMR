using HD.AMR.App.Communication;
using HD.AMR.App.Service.Inspection;

namespace HD.AMR.Tests;

public class RegionFlatnessTests
{
    private static readonly (double X, double Y)[] Heads = { (22.62, -152.79), (4.99, -119.05), (-14.91, -151.02) };

    /// <summary>면 함수와 채널 영점 차를 주고 5자리 측정점을 만든다(빔 = 툴 −Z, TCP 는 기준 평면 위).</summary>
    private static List<RegionFlatnessObs> Make(Func<double, double, double> depth, double[] bias, double half = 150)
    {
        var obs = new List<RegionFlatnessObs>();
        var offsets = RegionFlatnessRoutine.Offsets(RegionFlatnessRoutine.Corners(half, half));
        for (int k = 0; k < 5; k++)
        {
            var rel = new[] { offsets[k].X, offsets[k].Y, 0.0, 0, 0, 0 };
            var dist = new double?[3];
            for (int ch = 0; ch < 3; ch++)
                dist[ch] = depth(rel[0] + Heads[ch].X, rel[1] + Heads[ch].Y) + bias[ch];
            obs.AddRange(RegionFlatnessRoutine.ToObs(k, rel, Heads, dist, beamAlongPlusZ: false));
        }
        return obs;
    }

    [Fact]
    public void TiltedPlaneWithChannelBias_IsFlat()
    {
        // 기울어진 평면 + 채널마다 다른 영점 → 굴곡 없음.
        var r = RegionFlatnessAnalyzer.Analyze(Make((x, y) => 400 + 0.01 * x - 0.02 * y, new[] { 0.0, 0.8, -0.5 }));
        Assert.True(r.Valid);
        Assert.Equal(0.0, r.PvMm, 6);
        Assert.Equal(0.0, r.RmsMm, 6);
        Assert.Equal(Math.Atan(0.01) * 180 / Math.PI, r.TiltXDeg, 6);
        Assert.Equal(Math.Atan(-0.02) * 180 / Math.PI, r.TiltYDeg, 6);
        Assert.Equal(0.8, r.ChannelBiasMm[1], 6);
        Assert.Equal(-0.5, r.ChannelBiasMm[2], 6);
    }

    [Fact]
    public void BowlShape_ShowsCenterDeeperThanCorners()
    {
        // 가운데가 들어간 면(오목): 깊이 = 400 + 1mm·(1 − r²/R²) 꼴 — 중앙이 모서리보다 멀다.
        var r = RegionFlatnessAnalyzer.Analyze(Make((x, y) => 400 + 1.0 - (x * x + y * y) / (300.0 * 300.0), new double[3]));
        Assert.True(r.Valid);
        Assert.True(r.PvMm > 0.1);
        Assert.True(r.CenterMinusCornersMm > 0.05, $"가운데−모서리 {r.CenterMinusCornersMm}");
        Assert.Equal(5, r.PositionDeviationMm.Count);
        // 자리별 편차 가운데 중앙이 가장 크다(가장 들어감).
        Assert.Equal(r.PositionDeviationMm.Max(), r.PositionDeviationMm[0], 9);
    }

    [Fact]
    public void BumpAtOneCorner_ShowsUpThere()
    {
        // (+X,+Y) 모서리 근처만 0.6mm 튀어나옴(가까움 = 깊이 감소).
        var r = RegionFlatnessAnalyzer.Analyze(Make((x, y) => 400 - (x > 100 && y > -60 ? 0.6 : 0.0), new double[3]));
        Assert.True(r.Valid);
        Assert.True(r.PvMm > 0.3);
        Assert.Equal(r.PositionDeviationMm.Min(), r.PositionDeviationMm[1], 9);   // 자리 1 = +X+Y 가 가장 나옴
    }

    [Fact]
    public void ToObs_CompensatesTcpDepthAndSkipsInvalidChannels()
    {
        // 빔 −Z: TCP 가 툴 +Z 로 2mm 물러나면 거리가 2mm 늘어 보인다 → 깊이는 그만큼 빼서 같아야 한다.
        var atPlane = RegionFlatnessRoutine.ToObs(0, new[] { 0.0, 0, 0, 0, 0, 0 }, Heads, new double?[] { 400, null, 401 }, false).ToList();
        var backed = RegionFlatnessRoutine.ToObs(0, new[] { 0.0, 0, 2.0, 0, 0, 0 }, Heads, new double?[] { 402, null, 403 }, false).ToList();
        Assert.Equal(2, atPlane.Count);
        Assert.Equal(new[] { 1, 3 }, atPlane.Select(o => o.Channel));
        Assert.Equal(atPlane[0].Depth, backed[0].Depth, 9);
        Assert.Equal(atPlane[1].Depth, backed[1].Depth, 9);
        // 빔 +Z 면 부호가 반대.
        var plus = RegionFlatnessRoutine.ToObs(0, new[] { 0.0, 0, 2.0, 0, 0, 0 }, Heads, new double?[] { 398, null, 399 }, true).ToList();
        Assert.Equal(400.0, plus[0].Depth, 9);
        Assert.Equal(22.62, atPlane[0].X, 9);
        Assert.Equal(-152.79, atPlane[0].Y, 9);
    }

    [Fact]
    public void TooFewPositionsOrDegenerate_IsInvalid()
    {
        var three = Make((x, y) => 400, new double[3]).Where(o => o.Position < 3).ToList();
        Assert.False(RegionFlatnessAnalyzer.Analyze(three).Valid);
        Assert.False(RegionFlatnessAnalyzer.Analyze(Array.Empty<RegionFlatnessObs>()).Valid);
        var nan = Make((x, y) => 400, new double[3]);
        nan[0] = nan[0] with { Depth = double.NaN };
        Assert.False(RegionFlatnessAnalyzer.Analyze(nan).Valid);
    }

    [Fact]
    public void OneChannelMissing_StillWorks()
    {
        var obs = Make((x, y) => 400 + 0.005 * x, new[] { 0.0, 0.3, 0.0 }).Where(o => o.Channel != 3).ToList();
        var r = RegionFlatnessAnalyzer.Analyze(obs);
        Assert.True(r.Valid);
        Assert.Equal(0.0, r.PvMm, 6);
        Assert.Equal(2, r.ChannelBiasMm.Count);
    }

    [Fact]
    public void Offsets_AreStartPointsStart()
    {
        var o = RegionFlatnessRoutine.Offsets(RegionFlatnessRoutine.Corners(150, 100));
        Assert.Equal(6, o.Count);
        Assert.Equal((0.0, 0.0), o[0]);
        Assert.Equal((0.0, 0.0), o[5]);
        Assert.Equal(new[] { (150.0, 100.0), (150.0, -100.0), (-150.0, -100.0), (-150.0, 100.0) }, o.Skip(1).Take(4));
    }

    [Fact]
    public void CenterRepeat_IsLargestChannelDifference()
    {
        Assert.Equal(0.12, RegionFlatnessRoutine.CenterRepeat(new double?[] { 400, 401, null }, new double?[] { 400.05, 400.88, 399 })!.Value, 9);
        Assert.Null(RegionFlatnessRoutine.CenterRepeat(null, new double?[] { 1, 2, 3 }));
        Assert.Null(RegionFlatnessRoutine.CenterRepeat(new double?[] { null, null, null }, new double?[] { 1, 2, 3 }));
    }

    [Fact]
    public void CsvLine_MatchesHeader()
    {
        var r = RegionFlatnessAnalyzer.Analyze(Make((x, y) => 400 + 1.0 - (x * x + y * y) / 90000.0, new[] { 0.0, 0.2, -0.1 }));
        var line = RegionFlatnessRoutine.FormatCsvLine(new DateTime(2026, 12, 7, 11, 0, 0), RegionFlatnessRoutine.Corners(150, 150), 10,
            new[] { -1400.0, 650, 720, 90, 0, 90 }, r, 0.03, 15, "a,b");
        var cols = line.Split(',');
        var head = RegionFlatnessRoutine.CsvHeader.Split(',');
        Assert.Equal(head.Length, cols.Length);
        Assert.StartsWith("2026-12-07,11:00:00.000,10,", line);
        Assert.Equal("150", cols[Array.IndexOf(head, "p1X")]);
        Assert.Equal("-150", cols[Array.IndexOf(head, "p2Y")]);
        Assert.EndsWith("a;b", line);
    }

    [Fact]
    public void ArbitraryPoints_WorkLikeCorners()
    {
        // 한쪽으로 치우친 네 자리(시작 자세가 구역 가운데가 아닐 때) — 기울어진 평면이면 굴곡 0.
        var pts = new[] { (40.0, 60.0), (260.0, 30.0), (250.0, -180.0), (30.0, -200.0) };
        Assert.Null(RegionFlatnessRoutine.ValidatePoints(pts));
        var obs = new List<RegionFlatnessObs>();
        var offsets = RegionFlatnessRoutine.Offsets(pts);
        Assert.Equal(6, offsets.Count);
        for (int k = 0; k < 5; k++)
        {
            var rel = new[] { offsets[k].X, offsets[k].Y, 0.0, 0, 0, 0 };
            var dist = new double?[3];
            for (int ch = 0; ch < 3; ch++) dist[ch] = 380 + 0.004 * (rel[0] + Heads[ch].X) + 0.011 * (rel[1] + Heads[ch].Y) + ch * 0.2;
            obs.AddRange(RegionFlatnessRoutine.ToObs(k, rel, Heads, dist, false));
        }
        var r = RegionFlatnessAnalyzer.Analyze(obs);
        Assert.True(r.Valid);
        Assert.Equal(0.0, r.PvMm, 6);
    }

    [Fact]
    public void ManualObs_FlatWall_ZeroPv_EvenWhenToolRotatesBetweenPoints()
    {
        // 벽 = 베이스 X = -1800 평면. 툴 -Z 가 벽(-X)을 본다 → 툴 Z 축 = 베이스 +X.
        // 자리마다 위치와 자세(벽 법선 둘레 회전 + 약간의 기울임)가 다르다. 레이저 거리는 기하로 계산한다.
        const double wallX = -1800;
        // 자리 = 기준 자세에서 툴 좌표로 옮기고 돌린 것(rz = 빔 둘레 회전은 크게, rx·ry 기울임은 작게).
        var anchor = new[] { -1450.0, 0, 0, 0, 90, 0 };
        var poses = new[]
        {
            anchor,
            FrameMath.FromFrame(new[] { 5.0, 170, 2, 0, 0, 15 }, anchor),
            FrameMath.FromFrame(new[] { -180.0, 160, -2, 0.5, -0.4, -10 }, anchor),
            FrameMath.FromFrame(new[] { -170.0, -20, 1, -0.3, 0.6, 25 }, anchor),
            FrameMath.FromFrame(new[] { -90.0, 80, 0, 0, 0, 0 }, anchor),
        };
        var pts = new List<RegionFlatnessManualPoint>();
        for (int i = 0; i < poses.Length; i++)
        {
            var dist = new double?[3];
            for (int ch = 0; ch < 3; ch++)
            {
                var o = FrameMath.FromFrame(new[] { Heads[ch].X, Heads[ch].Y, 0.0, 0, 0, 0 }, poses[i]);
                var far = FrameMath.FromFrame(new[] { Heads[ch].X, Heads[ch].Y, -1.0, 0, 0, 0 }, poses[i]);
                double dx = far[0] - o[0];                       // 빔(툴 -Z) 방향의 베이스 X 성분
                dist[ch] = (wallX - o[0]) / dx + ch * 0.4;       // 채널 영점 차 포함
            }
            pts.Add(new RegionFlatnessManualPoint(i + 1, poses[i], dist));
        }
        var r = RegionFlatnessAnalyzer.Analyze(RegionFlatnessRoutine.ManualObs(pts, Heads, beamAlongPlusZ: false), -1);
        Assert.True(r.Valid, r.Reason);
        Assert.True(r.PvMm < 0.01, $"pv={r.PvMm}");
        Assert.True(RegionFlatnessRoutine.AngleBetweenDeg(poses[0], poses[1]) > 5);
    }

    [Fact]
    public void ToObsFromPose_SameOrientation_MatchesToObs()
    {
        var anchor = new[] { -1450.0, 20, -48, -27, 88.6, -27.2 };
        var here = FrameMath.FromFrame(new[] { 30.0, -70, 2.5, 0, 0, 0 }, anchor);
        var dist = new double?[] { 331.2, null, 330.4 };
        var a = RegionFlatnessRoutine.ToObs(1, FrameMath.ToFrame(here, anchor), Heads, dist, false).ToList();
        var b = RegionFlatnessRoutine.ToObsFromPose(1, here, anchor, Heads, dist, false).ToList();
        Assert.Equal(a.Count, b.Count);
        for (int i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].X, b[i].X, 6); Assert.Equal(a[i].Y, b[i].Y, 6); Assert.Equal(a[i].Depth, b[i].Depth, 6);
        }
    }

    [Fact]
    public void ValidatePoints_RejectsBadInput()
    {
        Assert.NotNull(RegionFlatnessRoutine.ValidatePoints(new[] { (10.0, 0.0), (0.0, 10.0) }));                       // 너무 적음
        Assert.NotNull(RegionFlatnessRoutine.ValidatePoints(new[] { (10.0, 0.0), (0.0, 10.0), (0.0, 0.0), (5.0, 5.0) })); // 시작 자세와 같음
        Assert.NotNull(RegionFlatnessRoutine.ValidatePoints(new[] { (500.0, 0.0), (0.0, 10.0), (20.0, 0.0) }));           // 한계 초과
        Assert.NotNull(RegionFlatnessRoutine.ValidatePoints(new[] { (double.NaN, 0.0), (0.0, 10.0), (20.0, 0.0) }));
        Assert.Null(RegionFlatnessRoutine.ValidatePoints(new[] { (100.0, 0.0), (0.0, 100.0), (-100.0, 0.0) }));           // 3곳도 가능
    }
}
