using HD.AMR.App.Communication;
using HD.AMR.App.Service.Motion;
using HD.AMR.App.Service.Sequence.Steps;
using Xunit.Abstractions;

namespace HD.AMR.Tests;

/// <summary>기준 자세 복귀 — 높은 수직벽 앞(실기 2026-11-29 13:18~13:19 SM 상부 z≈1280mm) 경로 탐색.</summary>
public class ReturnDescentChainTests(ITestOutputHelper output)
{
    private static readonly Fr5Kinematics Kin = Fr5Kinematics.Fr5Wml;
    private static readonly double[] Tool = Fr5Kinematics.InspectionTool;
    private static readonly double[] Ready = { -0.4, -9.4, 120.0, -110.8, 90.0, -179.6 };

    private static double Wrap(double a, double b) { var x = (a - b) % 360; if (x > 180) x -= 360; if (x < -180) x += 360; return x; }

    private static double[]? NearestIk(double[] pose, double[] seed)
    {
        var sols = Kin.InverseAll(pose, Tool);
        if (sols.Count == 0) return null;
        var best = sols.OrderBy(s => s.Zip(seed, (a, b) => Math.Abs(Wrap(a, b))).Max()).First();
        return best.Zip(seed, (a, b) => b + Wrap(a, b)).ToArray();
    }

    private static Task<double[]> Ik(double[] pose, double[] seed)
        => NearestIk(pose, seed) is { } j ? Task.FromResult(j) : throw new InvalidOperationException("IK 해 없음");

    private static string? Self(double[] q)
    {
        var c = CobotEnvelope.Default.Evaluate(Kin, q, 0, CobotObstacleZone.FallbackMountYawDeg);
        return c.Collides ? c.ToString() : null;
    }

    // 13:18:13 벽면 후퇴 직전 TCP(면 위 점으로 쓴다)와 그때 광축 반대 후퇴 방향
    private static readonly double[] WallPoint = { -1305.5, -555.2, 1284.7 };
    private static readonly double[] RawOut = { 199.4, 14.7, -3.2 };
    // 같은 날 같은 면 상부 검사 출발 관절(10:39, TCP z≈1263mm) — 자세 기준
    private static readonly double[] SmUpper = { 20.1, -85.2, 68.3, 17.8, 106.0, -179.5 };

    private static double[] Out()
    {
        var n = Math.Sqrt(RawOut.Sum(v => v * v));
        return SequenceEntry.VerticalizeWallOut(RawOut.Select(v => v / n).ToArray());
    }

    private (double[] Pose, double[] Joints) Start(double x, double y, double z)
    {
        var o = Kin.Forward(SmUpper, Tool);
        var pose = new[] { x, y, z, o[3], o[4], o[5] };
        var j = NearestIk(pose, SmUpper);
        Assert.NotNull(j);
        return (pose, j!);
    }

    private async Task<SequenceEntry.DescentChainPlan?> Find(double[] pose, double[] j, List<string> rejects)
    {
        var outDir = Out();
        (double, string) Wall(double[] q) => CobotEnvelope.Default.WallClearance(Kin, q, WallPoint, outDir);
        var readyPose = Kin.Forward(Ready, Tool);
        return await SequenceEntry.FindDescentChainAsync(Ik, pose, j, WallPoint, outDir, Ready, readyPose.Take(3).ToArray(), readyPose,
            "작업 준비 위치", Wall, Self, rejects);
    }

    [Fact]
    public void 수직벽_법선은_수평으로_맞추고_기운_면은_그대로_둔다()
    {
        var v = SequenceEntry.VerticalizeWallOut(new[] { 0.97, 0.0, -0.243 });   // 14° 기울기
        Assert.Equal(0.0, v[2], 6);
        Assert.Equal(1.0, Math.Sqrt(v[0] * v[0] + v[1] * v[1]), 6);
        var c = SequenceEntry.VerticalizeWallOut(new[] { 0.7071, 0.0, 0.7071 });   // 챔퍼 45°
        Assert.Equal(0.7071, c[2], 4);
    }

    [Fact]
    public void 재시도때_기억한_벽면은_물러난_만큼_멀어지고_유효하다()
    {
        var outDir = Out();
        // 13:19:33 재시도 출발 TCP — 13:18:13 후퇴 직전에서 600mm 물러나 있다
        var tcp = new[] { -707.2, -511.0, 1274.9 };
        var h = SequenceEntry.SignedDistance(tcp, WallPoint, outDir);
        Assert.InRange(h, 560, 640);
        Assert.True(SequenceEntry.WallMemoryFits(tcp, WallPoint, outDir));
        // 이미 후퇴 거리(200mm) 이상 — 다시 물러나지 않는다
        Assert.True(h >= 200 - SequenceEntry.RememberedRetractTolMm);
        // 다른 면 앞(벽 뒤 1m)이면 기억 무효
        Assert.False(SequenceEntry.WallMemoryFits(new[] { -2400.0, -555, 1284 }, WallPoint, outDir));
    }

    [Theory]
    [InlineData(-1106.0, -541.0, 1282.0)]   // 13:18:18 첫 후퇴 뒤
    [InlineData(-906.7, -525.7, 1278.2)]    // 13:18:42 두 번째 후퇴 뒤
    public async Task 높은_수직벽_앞에서_관절이동_한번은_휘지만_벽나란히_하강경유는_통과한다(double x, double y, double z)
    {
        var (pose, j) = Start(x, y, z);
        var outDir = Out();
        (double, string) Wall(double[] q) => CobotEnvelope.Default.WallClearance(Kin, q, WallPoint, outDir);
        output.WriteLine($"출발 관절 [{string.Join(", ", j.Select(v => v.ToString("0.0")))}] 면 여유 {Wall(j).Item1:0}mm");
        var direct = CobotInspectionMoveStep.JointPathBlocker(j, Ready, null, Wall);
        output.WriteLine($"바로 관절 이동: {direct ?? "통과"}");

        var rejects = new List<string>();
        var plan = await Find(pose, j, rejects);
        foreach (var r in rejects.Take(8)) output.WriteLine("거부 " + r);
        Assert.NotNull(plan);
        output.WriteLine($"선택 {plan!.Candidate.Label("작업 준비 위치")} A=[{string.Join(", ", plan.Candidate.AEnd.Select(v => v.ToString("0")))}] " +
                         $"B=[{string.Join(", ", plan.Candidate.BEnd.Select(v => v.ToString("0")))}] JB=[{string.Join(", ", plan.JointsB.Select(v => v.ToString("0.0")))}]");
        // ② 끝은 작업 준비 높이, 벽 쪽으로 다가가지 않는다
        Assert.Equal(Kin.Forward(Ready, Tool)[2], plan.Candidate.BEnd[2], 3);
        Assert.True(SequenceEntry.SignedDistance(plan.Candidate.BEnd, WallPoint, outDir) >= SequenceEntry.SignedDistance(pose, WallPoint, outDir) - 1);
    }

    [Fact]
    public void 하강경유_후보는_최소_면거리보다_벽쪽으로_다가가지_않는다()
    {
        var wallPoint = new[] { -1500.0, 0, 0 };
        var outDir = new[] { 1.0, 0, 0 };
        var pose = new[] { -1000.0, 0, 1200, 0, -90, 0 };          // 면에서 500mm
        var target = new[] { -1400.0, -100, -400 };                // 경유점은 면에서 100mm — 벽 쪽
        var list = SequenceEntry.DescentChainCandidates(pose, wallPoint, outDir, target, null);
        Assert.All(list.Where(c => c.StopAboveMm == 0), c => Assert.Equal(-400, c.BEnd[2], 6));
        // 중간 높이 하강 후보는 수직(벽과 나란히)으로만, 경유점보다 200mm 이상 위에서 멈춘다 — 끝까지 가는 후보 뒤에 둔다
        var partial = list.Where(c => c.StopAboveMm > 0).ToList();
        Assert.NotEmpty(partial);
        Assert.All(partial, c => { Assert.Equal(0, c.TowardTarget); Assert.Equal(-400 + c.StopAboveMm, c.BEnd[2], 6); Assert.True(c.StopAboveMm >= 200); });
        Assert.True(list.FindIndex(c => c.StopAboveMm > 0) > list.FindLastIndex(c => c.StopAboveMm == 0));
        Assert.Contains(list, c => c.TowardTarget == 0);
        // 다가가더라도 면에서 DescentMinWallMm(300) 은 남긴다 — 0.5 면 x −1200(300mm) 로 허용
        Assert.All(list, c => Assert.True(c.BEnd[0] - wallPoint[0] >= SequenceEntry.DescentMinWallMm - 1));
        Assert.Contains(list, c => c.TowardTarget > 0);

        // 이미 면에서 250mm(최소보다 가까움)면 출발보다 더 붙는 후보는 없다
        var near = new[] { -1250.0, 0, 1200, 0, -90, 0 };
        Assert.All(SequenceEntry.DescentChainCandidates(near, wallPoint, outDir, target, null), c =>
        {
            Assert.True(c.AEnd[0] - wallPoint[0] >= 250 - 1);
            Assert.True(c.BEnd[0] - wallPoint[0] >= 250 - 1);
        });
    }

    // 실기 2026-11-29 13:4x 원격 PC 에서 읽은 현재 자세(툴 1) — 반복 후퇴로 차체 쪽에 접힌 상태, 직선 후퇴도 관절 튐으로 막힘
    private static readonly double[] LiveJoints = { 65.4609, -109.4380, 89.3027, 18.3628, 151.5171, -181.8183 };
    private static readonly double[] LiveTcp = { -509.1, -499.5, 1271.8 };
    // 실기 작업 준비 위치 도착 관절(09:15:25 로그)
    private static readonly double[] FieldReady = { -0.5, -20.2, 127.3, -107.4, 89.9, -179.6 };

    // 현재 정차(13:24 도착, 이후 주행 없음)의 첫 후퇴 직전 TCP — 13:36:11 [-1307.1, -554.3, 1283.6] → [-1107.6, -540.6, 1280.7]
    private static readonly double[] LiveWallPoint = { -1307.1, -554.3, 1283.6 };

    public static IEnumerable<object[]> LiveWalls() => new[]
    {
        new object[] { "13:18:13 후퇴 직전 벽면", WallPoint },
        new object[] { "13:36:11 후퇴 직전 벽면(현재 정차)", LiveWallPoint },
    };

    [Theory]
    [MemberData(nameof(LiveWalls))]
    public async Task 현재_원격_자세에서_하강경유_경로를_찾는다(string name, double[] wallPoint)
    {
        var fk = Kin.Forward(LiveJoints, Tool);
        output.WriteLine($"[{name}] 모델 FK [{string.Join(", ", fk.Take(3).Select(v => v.ToString("0")))}] vs 실기 [{string.Join(", ", LiveTcp)}]");
        Assert.InRange(Math.Sqrt(Enumerable.Range(0, 3).Sum(i => (fk[i] - LiveTcp[i]) * (fk[i] - LiveTcp[i]))), 0, 40);

        var outDir = Out();
        (double, string) Wall(double[] q) => CobotEnvelope.Default.WallClearance(Kin, q, wallPoint, outDir);
        output.WriteLine($"출발 면 여유 {Wall(LiveJoints).Item1:0}mm, 바로 관절 이동: " +
                         (CobotInspectionMoveStep.JointPathBlocker(LiveJoints, FieldReady, null, Wall) ?? "통과"));
        var readyPose = Kin.Forward(FieldReady, Tool);
        var rejects = new List<string>();
        var plan = await SequenceEntry.FindDescentChainAsync(Ik, fk, LiveJoints, wallPoint, outDir, FieldReady,
            readyPose.Take(3).ToArray(), readyPose, "작업 준비 위치", Wall, Self, rejects);
        foreach (var r in rejects.Take(6)) output.WriteLine("거부 " + r);
        Assert.NotNull(plan);
        string F(double[] v, string f = "0") => string.Join(", ", v.Select(x => x.ToString(f)));
        output.WriteLine($"선택(거부 {rejects.Count}) {plan!.Candidate.Label("작업 준비 위치")}");
        output.WriteLine($"  ① A=[{F(plan.Candidate.AEnd)}] JA=[{F(plan.JointsA, "0.0")}]");
        output.WriteLine($"  ② B=[{F(plan.Candidate.BEnd)}] JB=[{F(plan.JointsB, "0.0")}]");
        output.WriteLine($"  ③ 작업 준비 위치 관절 이동 [{F(FieldReady, "0.0")}]");
    }

    // 실기 2026-12-01 01:40 SM 맨 위 가로 용접선(정차 면까지 1594mm) — 카메라 거리 접근 rc=112 실패 뒤 홈 복귀가
    // 후보 152개 모두 막혀 정지(수직 하강은 J4 회전 한도, 자세 맞춤 하강은 전완 ↔ 전장 커버 21mm). 툴 수평 그대로
    // 중간 높이까지만 내려간 뒤 작업 준비 위치로 관절 이동하면 커버·면 모두 여유가 있다.
    private static readonly double[] SmTopJoints = { -30.9, -101.4, 71.0, 30.4, 61.4, -270.0 };
    private static readonly double[] SmTopWallPoint = { -1189, 149, 1435 };
    private static readonly double[] SmTopWallOut = { 0.999, -0.039, 0 };

    [Fact]
    public async Task SM_맨위_정지_자세에서_중간_높이_하강으로_복귀한다()
    {
        var fk = Kin.Forward(SmTopJoints, Tool);
        (double, string) Wall(double[] q) => CobotEnvelope.Default.WallClearance(Kin, q, SmTopWallPoint, SmTopWallOut);
        string? SelfMargin(double[] q) => SequenceEntry.RetractSelfBlocker(SmTopJoints, q);
        var readyPose = Kin.Forward(FieldReady, Tool);
        var rejects = new List<string>();
        var plan = await SequenceEntry.FindDescentChainAsync(Ik, fk, SmTopJoints, SmTopWallPoint, SmTopWallOut, FieldReady,
            readyPose.Take(3).ToArray(), readyPose, "작업 준비 위치", Wall, SelfMargin, rejects);
        foreach (var r in rejects.Take(8)) output.WriteLine("거부 " + r);
        Assert.NotNull(plan);
        string F(double[] v, string f = "0") => string.Join(", ", v.Select(x => x.ToString(f)));
        output.WriteLine($"선택(거부 {rejects.Count}) {plan!.Candidate.Label("작업 준비 위치")}");
        output.WriteLine($"  ② B=[{F(plan.Candidate.BEnd)}] JB=[{F(plan.JointsB, "0.0")}]");
        Assert.True(plan.Candidate.BEnd[2] > readyPose[2] + 100, "중간 높이에서 멈춰야 한다");
    }

    [Fact]
    public void 벽면_기억은_파일로_남아_재시작_뒤에도_읽힌다()
    {
        var old = App.Service.Sequence.ReturnWallMemory.FilePath;
        var tmp = Path.Combine(Path.GetTempPath(), $"return-wall-{Guid.NewGuid():N}.json");
        try
        {
            App.Service.Sequence.ReturnWallMemory.FilePath = tmp;
            App.Service.Sequence.ReturnWallMemory.Record(WallPoint, Out());
            App.Service.Sequence.ReturnWallMemory.ResetForTest();   // 재시작
            var w = App.Service.Sequence.ReturnWallMemory.Last;
            Assert.NotNull(w);
            Assert.Equal(WallPoint[0], w!.Value.Point[0], 6);
            App.Service.Sequence.ReturnWallMemory.Clear();
            Assert.False(File.Exists(tmp));
        }
        finally
        {
            App.Service.Sequence.ReturnWallMemory.FilePath = old;
            App.Service.Sequence.ReturnWallMemory.ResetForTest();
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

}
