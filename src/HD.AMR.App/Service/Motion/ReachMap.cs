using System.Globalization;
using System.Text;
using HD.AMR.App.Communication;
using HD.AMR.App.Models;
using HD.AMR.App.Service.Inspection;

namespace HD.AMR.App.Service.Motion;

/// <summary>
/// 리치 맵 — "AMR 을 여기 세우고 리프트를 이만큼 올리면, 이 높이·가로 위치의 용접선에 팔이 닿는가" 를
/// 격자로 훑어 표로 만든다. 정차 위치 최적화(어디에 설 것인가)의 근거 데이터이자 ACS 에 넘길 리치 모델이다.
///
/// <b>좌표는 AMR 차체 기준이다</b>(코봇 BASE 아님). AMR 이 맵 원점에 벽을 정면으로(+X) 바라보고 섰다고 두고,
/// 용접선 점을 차체 기준 (x 전방, y 좌측, z 바닥 위 높이) 로 놓는다. 그래서 수직벽에서 x 는 곧
/// ACS 의 '정차 이격'(벽 ↔ 로봇 기준점, VDA §4.4)과 같은 값이 된다 — 표를 그대로 정차 계획에 쓸 수 있다.
/// T_A_B(장착 보정)와 텔레스코픽 스트로크는 실제 값을 쓴다.
///
/// 셀마다 운영 시퀀스와 같은 세 자세를 본다:
///  · ② 거친 접근 — 면에서 <see cref="ReachMapSpec.ApproachStandoffMm"/>(기본 300 — 정렬 준비와 같은 자리) 물러난 TCP. 팔이 가장 접히는 지점.
///  · 정렬 준비 — 면에서 <see cref="ReachMapSpec.AlignStandoffMm"/>(고정 300) 물러난 TCP. 초점 위치로
///    가기 전에 수평 맞춤 등 사전 작업을 하는 자세다.
///  · 초점 검사 — TCP(검사 툴 초점)를 면에서 <see cref="ReachMapSpec.FocusStandoffMm"/>(기본 0) 에 둔다. 실제 검사
///    자세이자 가장 뻗는 지점.
/// 셋 다 역기구학이 풀리고 <see cref="PostureLimits"/> 를 만족하며, 팔·툴이 차체·리프트 기둥에 닿지 않고
/// (<see cref="ReachMapRobot.Envelope"/>), 이어지는 두 구간의 관절 경로가 손목 특이점을 지나지 않아야 그 셀을 '도달' 로 본다.
///
/// J6 은 판정에서 뺀다 — 운영은 이동 직전에 J6 을 절대각(수직 180° / 수평 90°)으로 따로 맞추므로
/// IK 가 고른 J6 값은 의미가 없다(<see cref="Sequence.Steps.CobotInspectionMoveStep.TargetJ6Deg"/>).
///
/// 역기구학은 델리게이트로 주입받는다 — 컨트롤러 IK 는 계산만 하는 호출이라 코봇이 움직이지 않으며,
/// 단위 테스트는 가짜 IK 로 같은 경로를 탄다.
/// </summary>
public static class ReachMap
{
    /// <summary>
    /// 격자 전체를 평가한다. 셀 순서는 wall_code → 스트로크 → x → y → z.
    /// </summary>
    /// <param name="inverseKin">BASE pose → 관절각[6]. 도달 불가면 null 또는 예외(예외 메시지는 사유로 남긴다).</param>
    public static Task<ReachMapResult> BuildAsync(
        ReachMapSpec spec,
        ReachMapRobot robot,
        Func<double[], CancellationToken, Task<double[]?>> inverseKin,
        IProgress<ReachMapProgress>? progress = null,
        CancellationToken ct = default)
        => BuildAsync(spec, robot, (pose, _, c) => inverseKin(pose, c), progress, ct);

    /// <summary>
    /// 격자 전체를 평가한다 — 역기구학이 스트로크도 받는 판(자기 간섭을 피해 가지를 고르는 오프라인 IK 용).
    /// </summary>
    /// <param name="inverseKin">(BASE pose, 스트로크 h[mm]) → 관절각[6].</param>
    public static Task<ReachMapResult> BuildAsync(
        ReachMapSpec spec,
        ReachMapRobot robot,
        Func<double[], double, CancellationToken, Task<double[]?>> inverseKin,
        IProgress<ReachMapProgress>? progress = null,
        CancellationToken ct = default)
        => BuildAsync(spec, robot, (pose, h, _, c) => inverseKin(pose, h, c), null, progress, ct);

    /// <summary>
    /// 격자 전체를 평가한다 — 역기구학이 <b>시드</b>(이 관절각에 가까운 해를 고르라는 기준)까지 받는 판.
    /// ② 는 <see cref="ReachMapRobot.StartJointsByWall"/> 의 출발 자세(운영 ② 가 실제로 출발하는 검사 준비·ready)를,
    /// 정렬 준비·초점은 바로 앞 자세 해를 시드로 준다.
    /// </summary>
    /// <param name="inverseKin">(BASE pose, 스트로크 h[mm], 시드 관절각 또는 null) → 관절각[6].</param>
    /// <param name="explainBranch">가지 전환 셀에서 (② pose, 출발 관절각) → 출발 자세와 같은 가지 해가 왜 안 되는지
    /// (예: "J4 관절한계 (91.0° ∈ [-265, 85])"). null 이면 사유에 넣지 않는다.</param>
    /// <param name="inverseKinAll">(BASE pose, 스트로크, 시드) → 그 자세의 IK 해 <b>전부</b>(시드 기준 순위). 주면 ② 최근접 해가
    /// 가지 전환일 때 같은 가지·이동 한도 안의 다른 해를 찾아 판정한다 — 운영 ② 는 해를 전부 받아 손목 유지 해부터 고르므로
    /// 최근접 해 하나만 보면 실제로는 닿는 셀을 거부한다(실기 2026-12-01 SM L2-R01C08-1: 최근접 해 J5 +90→−28°,
    /// 같은 가지 해 J5 +28°·J4 136° 회전으로 진입 가능).</param>
    public static async Task<ReachMapResult> BuildAsync(
        ReachMapSpec spec,
        ReachMapRobot robot,
        Func<double[], double, double[]?, CancellationToken, Task<double[]?>> inverseKin,
        Func<double[], double[], double, string?>? explainBranch = null,
        IProgress<ReachMapProgress>? progress = null,
        CancellationToken ct = default,
        Func<double[], double, double[], CancellationToken, Task<IReadOnlyList<double[]>>>? inverseKinAll = null)
    {
        var limits = robot.Limits.Normalized();
        var walls = spec.WallCodes
            .Select(c => (Code: c, Wall: WallCodes.Find(c)))
            .ToList();
        var unknown = walls.Where(w => w.Wall is null).Select(w => w.Code).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException($"미정의 wall_code: {string.Join(", ", unknown)}", nameof(spec));

        var total = walls.Sum(w => spec.StrokesMm.Length * spec.Xs.Length * spec.Ys.Length * ZsFor(spec, w.Wall!).Length);
        var cells = new List<ReachCell>(total);
        var done = 0;
        var ikCalls = 0;

        foreach (var (code, wall) in walls)
        foreach (var h in spec.StrokesMm)
        foreach (var x in spec.Xs)
        foreach (var y in spec.Ys)
        foreach (var z in ZsFor(spec, wall!))
        {
            ct.ThrowIfCancellationRequested();
            var (cell, calls) = await EvaluateAsync(spec, robot, limits, code, h, x, y, z, inverseKin, explainBranch, ct, inverseKinAll)
                .ConfigureAwait(false);
            cells.Add(cell);
            ikCalls += calls;
            done++;
            progress?.Report(new ReachMapProgress(done, total, ikCalls, cell));
        }

        return new ReachMapResult(spec, robot, cells, ikCalls);
    }

    /// <summary>바닥은 높이가 0 하나뿐이다 — z 격자를 훑지 않는다. 천장은 z 를 천장 높이로 읽는다.</summary>
    public static double[] ZsFor(ReachMapSpec spec, WallCodeInfo wall)
        => wall.Orientation == SurfaceOrientation.Floor ? new[] { 0.0 } : spec.Zs;

    /// <summary>
    /// 셀 하나를 평가한다. 출발 자세에서 가지 전환으로 걸리면 툴 비틀림(광축 둘레)을 180° 바꿔 한 번 더 본다 —
    /// 운영 ② 는 비틀림을 J6 180° 쪽으로 맞춰 진입한 뒤 제자리에서 용접선 방향으로 돌리므로(J6 만 움직임), 어느 한 비틀림으로
    /// 손목을 뒤집지 않고 닿으면 실제로 닿는다. 비틀림 하나만 보면 nearest IK 가 J6 를 한 바퀴 감는 대신 손목 반전 해를
    /// 골라 거짓 거부한다(실기 2026-11-17 18:47 B L1-R03C13 -7·-8: J5 88.6° → -90.0°, 반대 비틀림은 J6 -179° 로 같은 가지).
    /// </summary>
    private static async Task<(ReachCell Cell, int IkCalls)> EvaluateAsync(
        ReachMapSpec spec, ReachMapRobot robot, PostureLimits limits,
        string code, double h, double x, double y, double z,
        Func<double[], double, double[]?, CancellationToken, Task<double[]?>> inverseKin,
        Func<double[], double[], double, string?>? explainBranch, CancellationToken ct,
        Func<double[], double, double[], CancellationToken, Task<IReadOnlyList<double[]>>>? inverseKinAll = null)
    {
        var (cell, calls) = await EvaluateSpinAsync(spec, robot, limits, code, h, x, y, z, robot.ToolSpinDeg,
            inverseKin, explainBranch, ct, inverseKinAll).ConfigureAwait(false);
        if (cell.Status != ReachStatus.BranchChange) return (cell, calls);

        var (alt, altCalls) = await EvaluateSpinAsync(spec, robot, limits, code, h, x, y, z, robot.ToolSpinDeg + 180.0,
            inverseKin, explainBranch, ct, inverseKinAll).ConfigureAwait(false);
        calls += altCalls;
        return alt.Status is ReachStatus.Ok or ReachStatus.Tight or ReachStatus.FlangeShort
            ? (alt with { Reason = alt.Reason + " — 비틀림 180° 반대로(기본 비틀림은 " + cell.Reason + ")" }, calls)
            : (cell, calls);
    }

    private static async Task<(ReachCell Cell, int IkCalls)> EvaluateSpinAsync(
        ReachMapSpec spec, ReachMapRobot robot, PostureLimits limits,
        string code, double h, double x, double y, double z, double spinDeg,
        Func<double[], double, double[]?, CancellationToken, Task<double[]?>> inverseKin,
        Func<double[], double[], double, string?>? explainBranch, CancellationToken ct,
        Func<double[], double, double[], CancellationToken, Task<IReadOnlyList<double[]>>>? inverseKinAll = null)
    {
        double[]? start = robot.StartJointsByWall is { } starts && starts.TryGetValue(code, out var s) && s is { Length: 6 }
            ? s : null;
        var approach = SeamBaseTransform.Resolve(Input(robot, code, h, x, y, z, spec.ApproachStandoffMm, spinDeg));
        var align = SeamBaseTransform.Resolve(Input(robot, code, h, x, y, z, spec.AlignStandoffMm, spinDeg));
        var focus = SeamBaseTransform.Resolve(Input(robot, code, h, x, y, z, spec.FocusStandoffMm, spinDeg));
        var reach = ApproachReach.Check(approach.NormalDistanceMm, spec.ApproachStandoffMm,
                                        robot.ToolLengthMm, limits.MinFlangeReachMm);

        var altNote = "";
        ReachCell Cell(ReachStatus status, string reason, double? margin = null,
                       double[]? jA = null, double[]? jL = null, double[]? jF = null)
            => new(code, h, x, y, z, status, reason + altNote, margin, reach.FlangeReachMm,
                   approach.NormalDistanceMm, jA, jL, jF);

        // 면이 코봇 뒤에 있거나 좌표가 팔 규모를 크게 벗어나면 IK 를 부르지 않는다 — 컨트롤러 왕복 절약.
        if (approach.NormalDistanceMm < SeamBaseTransform.MinNormalDistanceMm)
            return (Cell(ReachStatus.OutOfRange, $"면이 코봇 BASE 뒤(법선거리 {approach.NormalDistanceMm:0}mm)"), 0);
        var far = Math.Max(approach.DistanceMm, Math.Max(align.DistanceMm, focus.DistanceMm));
        if (far > spec.MaxBaseDistanceMm)
            return (Cell(ReachStatus.OutOfRange, $"BASE→TCP {far:0}mm > {spec.MaxBaseDistanceMm:0}mm"), 0);

        // 운영 순서대로 푼다(② → 정렬 준비 → 초점). 앞 자세가 안 풀리면 뒤는 부르지 않는다.
        var calls = 0;
        double[]? jA, jL, jF;
        string? ikError;
        (jA, ikError) = await SolveAsync(approach, h, start, inverseKin, ct).ConfigureAwait(false);
        calls++;
        if (jA is null) return (Cell(ReachStatus.IkFailed, $"② IK 실패{ikError}"), calls);
        (jL, ikError) = await SolveAsync(align, h, jA, inverseKin, ct).ConfigureAwait(false);
        calls++;
        if (jL is null) return (Cell(ReachStatus.IkFailed, $"정렬 준비 IK 실패{ikError}", jA: jA), calls);
        (jF, ikError) = await SolveAsync(focus, h, jL, inverseKin, ct).ConfigureAwait(false);
        calls++;
        if (jF is null) return (Cell(ReachStatus.IkFailed, $"초점 IK 실패{ikError}", jA: jA, jL: jL), calls);

        // 운영 ② 는 출발 자세에서 같은 팔꿈치·손목 가지로, 관절별 이동이 작게 가야 한다(그렇지 않은 해는 이동하지 않는다 —
        // CobotInspectionMoveStep 평면 경유 접근). 여기서 뒤집힌 가지로만 닿는 셀을 '도달' 로 치면 시뮬레이션과 실기가
        // 어긋난다(실기 2026-11-02 L4-R03C09 H2: 같은 가지 해 J4 91° > 85°, 손목 뒤집힌 해만 범위 안).
        if (start is not null
            && BranchChangeReason(limits.NormalizeJoints(start), limits.NormalizeJoints(jA), robot.MaxEntryJointTravelDeg) is { } branch0
            && inverseKinAll is not null)
        {
            // 최근접 해가 가지를 바꿔도 같은 가지 해가 있으면 운영 ② 는 그 해로 들어간다 — 그 해로 정렬 준비·초점까지 다시 잇는다.
            var (alt, altCalls) = await SameBranchChainAsync(approach, align, focus, h, start, limits,
                robot.MaxEntryJointTravelDeg, inverseKin, inverseKinAll, ct).ConfigureAwait(false);
            calls += altCalls;
            if (alt is { } a3)
            {
                (jA, jL, jF) = a3;
                altNote = $" — 최근접 해는 {branch0}, 같은 가지 해(J5 {jA[4]:0.0}°)로 판정";
            }
        }
        if (start is not null
            && BranchChangeReason(limits.NormalizeJoints(start), limits.NormalizeJoints(jA), robot.MaxEntryJointTravelDeg) is { } branch)
        {
            var why = explainBranch?.Invoke(approach.TargetPoseBase!, start, h);
            return (Cell(ReachStatus.BranchChange,
                $"출발 자세에서 {branch}" + (why is null ? "" : $" — 같은 가지 해: {why}"),
                null, WithoutJ6(limits.NormalizeJoints(jA)), WithoutJ6(limits.NormalizeJoints(jL)),
                WithoutJ6(limits.NormalizeJoints(jF))), calls);
        }

        var rawF = jF;
        jA = WithoutJ6(limits.NormalizeJoints(jA));
        jL = WithoutJ6(limits.NormalizeJoints(jL));
        jF = WithoutJ6(limits.NormalizeJoints(jF));

        var mA = limits.Evaluate(jA, approach.PlanarDistanceMm);
        var mL = limits.Evaluate(jL, align.PlanarDistanceMm);
        var mF = limits.Evaluate(jF, focus.PlanarDistanceMm);
        var margin = Math.Min(mA.MarginDeg, Math.Min(mL.MarginDeg, mF.MarginDeg));
        if (!mA.Feasible) return (Cell(ReachStatus.PostureLimit, $"② {mA.Limiting}", margin, jA, jL, jF), calls);
        if (!mL.Feasible) return (Cell(ReachStatus.PostureLimit, $"정렬 준비 {mL.Limiting}", margin, jA, jL, jF), calls);
        if (!mF.Feasible) return (Cell(ReachStatus.PostureLimit, $"초점 {mF.Limiting}", margin, jA, jL, jF), calls);

        if (robot.Envelope is { } env)
        {
            var yaw = robot.MountAtHome is { Length: 6 } m6 ? m6[5] : 0;
            foreach (var (label, j) in new[] { ("②", jA), ("정렬 준비", jL), ("초점", jF) })
            {
                var self = env.Evaluate(Fr5Kinematics.Fr5Wml, j, h, yaw);
                if (self.Collides)
                    return (Cell(ReachStatus.SelfCollision, $"{label} 자기 간섭 {self}", margin, jA, jL, jF), calls);
            }
        }

        var path = limits.CheckJointPath(jA, jL);
        if (!path.Ok) return (Cell(ReachStatus.PathUnsafe, $"②→정렬 준비 {path.Reason}", margin, jA, jL, jF), calls);
        path = limits.CheckJointPath(jL, jF);
        if (!path.Ok) return (Cell(ReachStatus.PathUnsafe, $"정렬 준비→초점 {path.Reason}", margin, jA, jL, jF), calls);

        // 코루게이션 경사 — 순회는 경사를 넘을 때 툴을 최대 45° 기울인다. 팔을 거의 다 뻗은 끝 쪽에서는 같은 가지 해가 없어
        // 순회 사전 검증이 움직이기 전에 막는다(실기 2026-11-18 09:41 PL L1-R01C12 V9 #6·V10 #4: 관절 183·191° 튐).
        if (spec.TiltDeg > 0 && spec.TiltTowardMm is { Length: 3 } toward && focus.TargetPoseBase is { } focusPose)
        {
            var towardTarget = SeamBaseTransform.Resolve(
                Input(robot, code, h, toward[0], toward[1], toward[2], spec.FocusStandoffMm, spinDeg));
            if (towardTarget.TargetPoseBase is { } towardPose
                && TiltedPose(focusPose, towardPose, robot.OpticalAxis, spec.TiltDeg) is { } tilted)
            {
                // 순회는 비틀림(광축 둘레 0°/180°)을 J6 가 덜 움직이는 쪽으로 골라 돈다(InspectionRunStep 비틀림 선택). 같은 기울인
                // 자세를 비틀림 하나로만 풀면 nearest IK 가 J6 를 반 바퀴 돌리는 대신 손목 반전 해를 골라 거짓 거부한다(실기
                // 2026-11-26 16:50 PL L2-R01C03-4: J5 77.8° → −90.6° 로 거부, 같은 정차 수동 순회는 비틀림 180° 로 J5 81° 유지·완료).
                // 그래서 두 비틀림을 모두 풀고 하나라도 같은 팔 자세로 닿으면 통과 — 둘 다 막히면 첫 사유를 보고한다.
                var tiltLabel = $"코루게이션 기울임 {spec.TiltDeg:0}°";
                var rawFn = limits.NormalizeJoints(rawF);
                string? firstFail = null;
                var passed = false;
                foreach (var (twist, pose) in new[] { (0.0, tilted), (180.0, SpinAboutAxis(tilted, robot.OpticalAxis, 180.0)) })
                {
                    double[]? jT;
                    string? tErr = null;
                    try { jT = await inverseKin(pose, h, rawF, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { jT = null; tErr = $" — {FirstLine(ex.Message)}"; }
                    calls++;
                    var fail = TiltCandidateFailure(jT, tErr, rawFn, limits, robot, h, focus.PlanarDistanceMm);
                    if (fail is null) { passed = true; break; }
                    var diag = $"비틀림 {twist:0}° 자세 [{Fmt(pose)}] → 해 [{(jT is { Length: 6 } ? Fmt(jT) : "없음")}]";
                    firstFail = firstFail is null ? fail + $" (진단: {diag}" : firstFail + $"; {diag}";
                }
                if (!passed)
                    return (Cell(ReachStatus.PathUnsafe,
                        $"{tiltLabel}{firstFail}; 초점 자세 [{Fmt(focusPose)}] 해 [{Fmt(rawF)}], 반대 끝 [{Fmt(towardPose)}])",
                        margin, jA, jL, jF), calls);
            }
        }

        // IK 는 풀렸어도 운영 ② 의 리치 사전 점검이 막는다 — 잠정 최소 뻗음 검증용으로 관절 결과는 남긴다.
        if (!reach.Ok && ApproachReach.AppliesTo(code))
            return (Cell(ReachStatus.FlangeShort,
                $"플랜지 뻗음 {reach.FlangeReachMm:0}mm < 최소 {limits.MinFlangeReachMm:0}mm (IK·자세는 통과)", margin, jA, jL, jF), calls);

        return margin < spec.GoodMarginDeg
            ? (Cell(ReachStatus.Tight, $"여유 {margin:0.0}° < {spec.GoodMarginDeg:0}°", margin, jA, jL, jF), calls)
            : (Cell(ReachStatus.Ok, "도달", margin, jA, jL, jF), calls);
    }

    private static SeamBaseInput Input(ReachMapRobot robot, string code, double h, double x, double y, double z, double standoff,
        double spinDeg)
        => new(
            SeamStartW: new[] { x / 1000.0, y / 1000.0, z / 1000.0 },
            SeamEndW: null,
            AmrXm: 0, AmrYm: 0, AmrYawRad: 0,
            MountAtHome: robot.MountAtHome,
            TelescopicStrokeMm: h,
            ZDatumOffsetMm: 0,
            StandoffMm: standoff,
            WallFacingThetaRad: 0,
            WallCode: code,
            OpticalAxis: robot.OpticalAxis,
            ToolSpinDeg: spinDeg,
            RollRef: ToolRollRef.WallHorizontal);

    /// <summary>
    /// 출발 관절각 <paramref name="start"/> 에서 ② 해 <paramref name="approach"/> 로 가는 것이 운영 ② 가 허용하지 않는
    /// 가지 전환인지 — 관절별(J1~J5) 이동 &gt; <paramref name="maxTravelDeg"/>, 팔꿈치(J3 부호)·손목(J5 부호) 반전. 아니면 null.
    /// J6 은 운영이 따로 맞추므로 보지 않는다.
    /// </summary>
    internal static string? BranchChangeReason(double[] start, double[] approach, double maxTravelDeg)
    {
        var parts = new List<string>();
        if (Math.Sign(start[2]) != 0 && Math.Sign(start[2]) != Math.Sign(approach[2]))
            parts.Add($"팔꿈치 반전(J3 {start[2]:0.0}° → {approach[2]:0.0}°)");
        if (Math.Sign(start[4]) != 0 && Math.Sign(start[4]) != Math.Sign(approach[4]))
            parts.Add($"손목 반전(J5 {start[4]:0.0}° → {approach[4]:0.0}°)");
        var (joint, travel) = Enumerable.Range(0, 5).Select(i => (i, Math.Abs(approach[i] - start[i]))).MaxBy(t => t.Item2);
        if (travel > maxTravelDeg)
            parts.Add($"J{joint + 1} {travel:0}° 이동 > {maxTravelDeg:0}°");
        return parts.Count == 0 ? null : "가지 전환 — " + string.Join(", ", parts);
    }

    /// <summary>
    /// ② 자세의 IK 해 전부 중 출발 자세와 같은 가지(<see cref="BranchChangeReason"/> 없음)·손목 여유(|J5| ≥ 허용 범위)인 해를 순위대로
    /// 보고, 그 해에서 정렬 준비·초점까지 이어 풀리는 첫 해를 돌려준다. 없으면 null.
    /// </summary>
    private static async Task<((double[] A, double[] L, double[] F)? Chain, int Calls)> SameBranchChainAsync(
        SeamBaseTarget approach, SeamBaseTarget align, SeamBaseTarget focus, double h, double[] start, PostureLimits limits,
        double maxTravelDeg,
        Func<double[], double, double[]?, CancellationToken, Task<double[]?>> inverseKin,
        Func<double[], double, double[], CancellationToken, Task<IReadOnlyList<double[]>>> inverseKinAll, CancellationToken ct)
    {
        if (approach.TargetPoseBase is null) return (null, 0);
        IReadOnlyList<double[]> sols;
        try { sols = await inverseKinAll(approach.TargetPoseBase, h, start, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return (null, 1); }
        var calls = 1;
        var s = limits.NormalizeJoints(start);
        foreach (var sol in sols)
        {
            if (sol is not { Length: 6 }) continue;
            var n = limits.NormalizeJoints(sol);
            if (BranchChangeReason(s, n, maxTravelDeg) is not null || Math.Abs(n[4]) < limits.WristMarginDeg) continue;
            var (jL, _) = await SolveAsync(align, h, sol, inverseKin, ct).ConfigureAwait(false);
            calls++;
            if (jL is null) continue;
            var (jF, _) = await SolveAsync(focus, h, jL, inverseKin, ct).ConfigureAwait(false);
            calls++;
            if (jF is null) continue;
            return ((sol, jL, jF), calls);
        }
        return (null, calls);
    }

    private static async Task<(double[]? Joints, string? Error)> SolveAsync(
        SeamBaseTarget target, double strokeMm, double[]? seed,
        Func<double[], double, double[]?, CancellationToken, Task<double[]?>> inverseKin, CancellationToken ct)
    {
        if (target.TargetPoseBase is null) return (null, " — 목표 자세 없음");
        try
        {
            var j = await inverseKin(target.TargetPoseBase, strokeMm, seed, ct).ConfigureAwait(false);
            return j is { Length: 6 } ? (j, null) : (null, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (null, $" — {FirstLine(ex.Message)}"); }
    }

    /// <summary>기울인 자세에서 관절이 이 이상 바뀌면(J1~J5) 가지가 바뀐 것으로 본다 [도] — 45° 기울임은 손목 위주로 45° 안팎이다.</summary>
    internal const double MaxTiltJointChangeDeg = 90.0;

    /// <summary>순회가 코루게이션 경사에서 쓰는 최대 기울임 [도] — 티칭설정 경유점 Theta ±45.</summary>
    public const double CorrugationTiltDeg = 45.0;

    /// <summary>
    /// 주행 전 도달 사전 점검에서 코루게이션 기울임 판정을 할지(기본 true). 끄면 기울임은 순회 단계의 경유점 사전 검증
    /// (실측 작업물 좌표계·컨트롤러 IK — 움직이기 전에 멈춤)만 본다. 실기 2026-11-26 PL L2-R01C03-4: 사전 점검은 두 비틀림 모두
    /// 손목 반전 해만 나와 거부했으나 같은 정차 수동 순회는 ±45° 를 같은 손목 자세로 완료 — 모델의 기울인 자세가 실제와 다르다.
    /// </summary>
    public const string CorrugationTiltCheckKey = "inspection.reachPrecheck.corrugationTilt";

    /// <summary>초점 해 → 기울인 해가 팔꿈치·손목 반전이거나 관절이 크게 튀면 그 사유, 아니면 null(J6 제외).</summary>
    internal static string? TiltBranchReason(double[] focus, double[] tilted)
    {
        var parts = new List<string>();
        if (Math.Sign(focus[2]) != 0 && Math.Sign(focus[2]) != Math.Sign(tilted[2]))
            parts.Add($"팔꿈치 반전(J3 {focus[2]:0.0}° → {tilted[2]:0.0}°)");
        if (Math.Sign(focus[4]) != 0 && Math.Sign(focus[4]) != Math.Sign(tilted[4]))
            parts.Add($"손목 반전(J5 {focus[4]:0.0}° → {tilted[4]:0.0}°)");
        var (joint, change) = Enumerable.Range(0, 5).Select(i => (i, Math.Abs(tilted[i] - focus[i]))).MaxBy(t => t.Item2);
        if (change > MaxTiltJointChangeDeg)
            parts.Add($"J{joint + 1} {change:0}° 튐 > {MaxTiltJointChangeDeg:0}°");
        return parts.Count == 0 ? null : "같은 팔 자세로 닿지 않음: " + string.Join(", ", parts);
    }

    /// <summary>
    /// 초점 자세 <paramref name="focusPose"/>(BASE)를 TCP 는 그대로 두고, 면 바깥 법선이 <paramref name="towardPose"/> 쪽
    /// (용접선 안쪽)으로 <paramref name="tiltDeg"/> 기울도록 돌린 자세. 순회 경사 구간에서 면 법선이 용접선 안쪽으로 기우는 것과 같다
    /// (시작 쪽 경사는 +X 로 내려가 법선이 +X, 끝 쪽은 −X). 방향을 정할 수 없으면 null.
    /// </summary>
    internal static double[]? TiltedPose(double[] focusPose, double[] towardPose, ToolAxisDir opticalAxis, double tiltDeg)
    {
        var r = FrameMath.PoseToMatrix(focusPose);
        var col = (int)opticalAxis / 2;
        var sgn = (int)opticalAxis % 2 == 0 ? 1.0 : -1.0;
        double[] n = { -sgn * r[0, col], -sgn * r[1, col], -sgn * r[2, col] };   // 면 바깥 법선 = 광축 반대
        double[] t = { towardPose[0] - focusPose[0], towardPose[1] - focusPose[1], towardPose[2] - focusPose[2] };
        var tn = t[0] * n[0] + t[1] * n[1] + t[2] * n[2];
        for (var i = 0; i < 3; i++) t[i] -= tn * n[i];
        var tl = Math.Sqrt(t[0] * t[0] + t[1] * t[1] + t[2] * t[2]);
        if (tl < 1e-6) return null;
        for (var i = 0; i < 3; i++) t[i] /= tl;
        double[] a = { n[1] * t[2] - n[2] * t[1], n[2] * t[0] - n[0] * t[2], n[0] * t[1] - n[1] * t[0] };   // n × t (단위)
        var th = tiltDeg * Math.PI / 180.0;
        double c = Math.Cos(th), s = Math.Sin(th), v = 1 - c;
        var rot = new double[3, 3]
        {
            { c + a[0] * a[0] * v, a[0] * a[1] * v - a[2] * s, a[0] * a[2] * v + a[1] * s },
            { a[1] * a[0] * v + a[2] * s, c + a[1] * a[1] * v, a[1] * a[2] * v - a[0] * s },
            { a[2] * a[0] * v - a[1] * s, a[2] * a[1] * v + a[0] * s, c + a[2] * a[2] * v },
        };
        var m = new double[4, 4];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
                m[i, j] = rot[i, 0] * r[0, j] + rot[i, 1] * r[1, j] + rot[i, 2] * r[2, j];
            m[i, 3] = r[i, 3];
        }
        m[3, 3] = 1;
        var pose = FrameMath.MatrixToPose(m);
        pose[0] = focusPose[0]; pose[1] = focusPose[1]; pose[2] = focusPose[2];
        return pose;
    }

    /// <summary>기울인 자세 IK 해 하나의 판정 — 통과면 null, 아니면 사유(앞에 " — " 또는 " IK 실패" 형태로 붙는다).</summary>
    private static string? TiltCandidateFailure(double[]? jT, string? ikError, double[] focusNormalized, PostureLimits limits,
        ReachMapRobot robot, double h, double planarDistanceMm)
    {
        if (jT is not { Length: 6 }) return $" IK 실패{ikError}";
        var jTn = limits.NormalizeJoints(jT);
        if (TiltBranchReason(focusNormalized, jTn) is { } tb) return $" — {tb}";
        var mT = limits.Evaluate(WithoutJ6(jTn), planarDistanceMm);
        if (!mT.Feasible) return $" — {mT.Limiting}";
        if (robot.Envelope is { } envT)
        {
            var yawT = robot.MountAtHome is { Length: 6 } m6t ? m6t[5] : 0;
            var selfT = envT.Evaluate(Fr5Kinematics.Fr5Wml, WithoutJ6(jTn), h, yawT);
            if (selfT.Collides) return $" — 자기 간섭 {selfT}";
        }
        return null;
    }

    /// <summary>
    /// 자세를 TCP 를 지나는 자기 광축 둘레로 <paramref name="deg"/> 돌린 자세(위치 그대로) — 툴 비틀림을 바꾼 것과 같다.
    /// </summary>
    internal static double[] SpinAboutAxis(double[] pose, ToolAxisDir opticalAxis, double deg)
    {
        var r = FrameMath.PoseToMatrix(pose);
        var col = (int)opticalAxis / 2;
        double[] a = { r[0, col], r[1, col], r[2, col] };   // 광축(부호는 회전 180° 에 무관하지만 일반 각도 위해 유지)
        if ((int)opticalAxis % 2 == 1) { a[0] = -a[0]; a[1] = -a[1]; a[2] = -a[2]; }
        var th = deg * Math.PI / 180.0;
        double c = Math.Cos(th), s = Math.Sin(th), v = 1 - c;
        var rot = new double[3, 3]
        {
            { c + a[0] * a[0] * v, a[0] * a[1] * v - a[2] * s, a[0] * a[2] * v + a[1] * s },
            { a[1] * a[0] * v + a[2] * s, c + a[1] * a[1] * v, a[1] * a[2] * v - a[0] * s },
            { a[2] * a[0] * v - a[1] * s, a[2] * a[1] * v + a[0] * s, c + a[2] * a[2] * v },
        };
        var m = new double[4, 4];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
                m[i, j] = rot[i, 0] * r[0, j] + rot[i, 1] * r[1, j] + rot[i, 2] * r[2, j];
            m[i, 3] = r[i, 3];
        }
        m[3, 3] = 1;
        var p = FrameMath.MatrixToPose(m);
        p[0] = pose[0]; p[1] = pose[1]; p[2] = pose[2];
        return p;
    }

    private static string Fmt(double[] v) => string.Join(", ", v.Select(x => x.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)));

    private static double[] WithoutJ6(double[] j) => new[] { j[0], j[1], j[2], j[3], j[4], 0.0 };

    private static string FirstLine(string s)
    {
        var i = s.IndexOfAny(new[] { '.', '\n' });
        return i > 0 ? s[..i] : s;
    }
}

/// <summary>리치 맵 격자. 거리는 전부 mm, AMR 차체 기준.</summary>
/// <param name="WallCodes">훑을 면(정본 10코드 중).</param>
/// <param name="StrokesMm">텔레스코픽 스트로크 h [mm, 완전 하강 = 0].</param>
/// <param name="Xs">용접선 점의 차체 전방 거리 — 수직벽에서는 '벽 ↔ 로봇 기준점' 정차 이격.</param>
/// <param name="Ys">용접선 점의 차체 좌측 가로 오프셋(+ = 좌).</param>
/// <param name="Zs">용접선 점의 바닥 위 높이. 바닥(B)은 무시하고 0, 천장(T)은 천장 높이로 읽는다.</param>
/// <param name="ApproachStandoffMm">② 거친 접근 거리 — TCP 의 면 후퇴(inspection.approachStandoffMm).</param>
/// <param name="AlignStandoffMm">정렬 준비 거리 — 초점 위치로 가기 전 수평 맞춤 등을 하는 TCP 후퇴
/// (고정 <see cref="DefaultAlignStandoffMm"/>. 레이저 WD 가 아니다 — ④⁺ 가 실측으로 맞추는 거리는 면마다 다르지만
/// 판정용 정렬 준비 자세는 한 값으로 둔다).</param>
/// <param name="FocusStandoffMm">초점 검사 거리 — TCP(검사 툴 초점)의 면 후퇴. 초점을 용접선 위에 두므로 0.</param>
/// <param name="GoodMarginDeg">이 여유 미만이면 '빠듯' 으로 분류 [도].</param>
/// <param name="MaxBaseDistanceMm">BASE→TCP 거리가 이보다 멀면 IK 없이 범위 밖으로 친다.
/// FR5-WML: 어깨 180 + 리치 1900 + 툴 ≈ 2.45 m.</param>
/// <param name="TiltTowardMm">코루게이션 기울임 판정 — 같은 용접선의 다른 끝 점(차체 mm, 셀과 같은 z 규약). 초점 자세를 면 법선이
/// 이쪽(용접선 안쪽)으로 <paramref name="TiltDeg"/> 기울게 돌려 같은 팔 자세로 닿는지 본다. null 이면 보지 않는다(격자 리치 맵).</param>
/// <param name="TiltDeg">코루게이션 기울임 각 [도] — 0 이면 보지 않는다.</param>
public sealed record ReachMapSpec(
    string[] WallCodes,
    double[] StrokesMm,
    double[] Xs,
    double[] Ys,
    double[] Zs,
    double ApproachStandoffMm = Sequence.Steps.CobotInspectionMoveStep.DefaultApproachStandoffMm,
    double AlignStandoffMm = ReachMapSpec.DefaultAlignStandoffMm,
    double FocusStandoffMm = 0,
    double GoodMarginDeg = 10,
    double MaxBaseDistanceMm = 2500,
    double[]? TiltTowardMm = null,
    double TiltDeg = 0)
{
    /// <summary>정렬 준비 거리 [mm] — 고정값. 리치 맵 UI 기본값과 도달 사전 점검이 같은 값을 써야 저장 맵 셀이 맞는다.</summary>
    public const double DefaultAlignStandoffMm = 300.0;

    /// <summary>[from, to] 를 step 간격으로 — 끝값 포함. step ≤ 0 이면 from 하나.</summary>
    public static double[] Range(double from, double to, double step)
    {
        if (step <= 0 || to < from) return new[] { from };
        var n = (int)Math.Floor((to - from) / step + 1e-9);
        return Enumerable.Range(0, n + 1).Select(i => from + i * step).ToArray();
    }

    /// <summary>셀 수(바닥은 z 1개로 센다) — IK 호출은 셀당 최대 3회.</summary>
    public int CellCount => WallCodes
        .Select(Models.WallCodes.Find)
        .Sum(w => StrokesMm.Length * Xs.Length * Ys.Length
                  * (w?.Orientation == SurfaceOrientation.Floor ? 1 : Zs.Length));
}

/// <summary>로봇 쪽 고정 입력 — 장착 보정·공구·자세 한계·광축.</summary>
/// <param name="MountAtHome">T_A_B [x,y,z,rx,ry,rz] — 스트로크 0 기준.</param>
/// <param name="ToolLengthMm">플랜지→TCP 병진 길이 [mm].</param>
/// <param name="Limits">자세 허용 범위(최소 플랜지 뻗음 포함).</param>
/// <param name="OpticalAxis">광축 툴축 — 카메라 페이지 설정값.</param>
/// <param name="ToolSpinDeg">광축 둘레 초기 회전 — 시험 화면과 같은 기준(벽면 수평 + 180°).</param>
/// <param name="Envelope">자기 간섭 외곽(차체·리프트 기둥·툴). null 이면 자기 간섭을 보지 않는다.</param>
/// <param name="StartJointsByWall">면 코드 → 운영 ② 가 출발하는 관절각(상부 면 = 검사 준비 슬롯·없으면 홈 위치_2,
/// 그 외 = 작업 준비 위치). 있으면 ② 해를 그 자세에서 같은 가지로 고르고, 가지 전환이 필요한 셀은
/// <see cref="ReachStatus.BranchChange"/> 로 친다. 없는 면은 종전처럼 여유 최대 해로 판정한다.</param>
/// <param name="MaxEntryJointTravelDeg">출발 자세 → ② 관절별 최대 이동 [도] — 운영 ② 의 진입 이동 한계와 같은 값.</param>
public sealed record ReachMapRobot(
    double[] MountAtHome,
    double ToolLengthMm,
    PostureLimits Limits,
    ToolAxisDir OpticalAxis = ToolAxisDir.PlusZ,
    double ToolSpinDeg = 180.0,
    CobotEnvelope? Envelope = null,
    IReadOnlyDictionary<string, double[]>? StartJointsByWall = null,
    double MaxEntryJointTravelDeg = Sequence.Steps.CobotInspectionMoveStep.DefaultMaxEntryJointTravelDeg);

/// <summary>셀 판정 — 위에서부터 먼저 걸린 사유 하나.</summary>
public enum ReachStatus
{
    /// <summary>세 자세 모두 도달, 여유 충분.</summary>
    Ok,
    /// <summary>도달하지만 여유가 <see cref="ReachMapSpec.GoodMarginDeg"/> 미만.</summary>
    Tight,
    /// <summary>IK·자세는 통과했지만 플랜지 뻗음이 최소값 미만 — 운영 ② 리치 사전 점검이 막는다.</summary>
    FlangeShort,
    /// <summary>②→정렬 준비 또는 정렬 준비→초점 관절 경로가 손목 특이점(J5 부호 반전)을 지난다.</summary>
    PathUnsafe,
    /// <summary>닿는 해는 있지만 운영 ② 출발 자세(검사 준비·ready)와 가지가 달라 팔꿈치·손목을 뒤집거나 관절을 크게
    /// 돌려야 한다 — 운영 ② 는 이런 이동을 하지 않으므로 실제로는 닿지 않는다.</summary>
    BranchChange,
    /// <summary>팔·검사 툴이 AMR 차체·받침 기둥·신호탑에 닿는다(<see cref="CobotEnvelope"/>).</summary>
    SelfCollision,
    /// <summary>IK 해가 관절 한계·특이점 여유를 벗어난다.</summary>
    PostureLimit,
    /// <summary>역기구학 해 없음.</summary>
    IkFailed,
    /// <summary>배치만으로 불가(면이 뒤, 너무 멂) — IK 를 부르지 않았다.</summary>
    OutOfRange,
}

/// <summary>셀 하나의 결과. 좌표는 AMR 차체 기준 mm.</summary>
public sealed record ReachCell(
    string WallCode,
    double StrokeMm,
    double Xmm,
    double Ymm,
    double Zmm,
    ReachStatus Status,
    string Reason,
    double? MarginDeg,
    double FlangeReachMm,
    double NormalDistanceMm,
    double[]? ApproachJointsDeg,
    double[]? AlignJointsDeg,
    double[]? FocusJointsDeg)
{
    /// <summary>운영 시퀀스가 실제로 수행할 수 있는 셀인가(빠듯 포함).</summary>
    public bool Usable => Status is ReachStatus.Ok or ReachStatus.Tight;
}

/// <summary>진행 보고.</summary>
public sealed record ReachMapProgress(int Done, int Total, int IkCalls, ReachCell Last);

/// <summary>리치 맵 결과 — CSV 와 요약을 만든다.</summary>
public sealed record ReachMapResult(
    ReachMapSpec Spec,
    ReachMapRobot Robot,
    IReadOnlyList<ReachCell> Cells,
    int IkCalls)
{
    /// <summary>
    /// 면·스트로크·x 별 도달 셀 수. 수직벽에서 x 는 정차 이격이므로, 같은 면·높이에서 도달 셀이 가장 많은 x 가
    /// "한 정차에서 가장 넓게 닿는 정차 거리" 다.
    /// </summary>
    public IReadOnlyList<ReachSummaryRow> Summary() => Cells
        .GroupBy(c => (c.WallCode, c.StrokeMm, c.Xmm))
        .Select(g => new ReachSummaryRow(g.Key.WallCode, g.Key.StrokeMm, g.Key.Xmm,
            g.Count(), g.Count(c => c.Status == ReachStatus.Ok), g.Count(c => c.Status == ReachStatus.Tight),
            g.GroupBy(c => c.Status).Where(s => s.Key is not (ReachStatus.Ok or ReachStatus.Tight))
             .OrderByDescending(s => s.Count()).Select(s => s.Key).Cast<ReachStatus?>().FirstOrDefault()))
        .ToList();

    /// <summary>사람이 읽는 요약 — 면·스트로크마다 도달 셀이 가장 많은 x(정차 거리)를 짚는다.</summary>
    public string SummaryText()
    {
        var sb = new StringBuilder();
        var counts = Cells.GroupBy(c => c.Status).ToDictionary(g => g.Key, g => g.Count());
        sb.AppendLine($"셀 {Cells.Count}개 · IK {IkCalls}회 · " +
                      string.Join(" · ", Enum.GetValues<ReachStatus>()
                          .Where(counts.ContainsKey).Select(s => $"{Label(s)} {counts[s]}")));

        foreach (var g in Summary().GroupBy(r => (r.WallCode, r.StrokeMm)))
        {
            var best = g.OrderByDescending(r => r.Usable).ThenBy(r => r.Xmm).First();
            var row = string.Join("  ", g.Select(r => $"x{r.Xmm:0}:{r.Usable}/{r.Total}"));
            sb.AppendLine(best.Usable > 0
                ? $"[{g.Key.WallCode} h={g.Key.StrokeMm:0}] 최다 도달 x={best.Xmm:0}mm ({best.Usable}/{best.Total}) — {row}"
                : $"[{g.Key.WallCode} h={g.Key.StrokeMm:0}] 도달 셀 없음 — {row}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>셀 전체를 CSV 로(엑셀·ACS 전달용). 관절각은 J6 을 뺀 J1~J5.</summary>
    public string ToCsv()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"# reach map  approachStandoff={Spec.ApproachStandoffMm.ToString(ci)}mm  " +
                      $"alignStandoff={Spec.AlignStandoffMm.ToString(ci)}mm  focusStandoff={Spec.FocusStandoffMm.ToString(ci)}mm  tool={Robot.ToolLengthMm.ToString("0.#", ci)}mm  " +
                      $"minFlange={Robot.Limits.MinFlangeReachMm.ToString(ci)}mm  wrist={Robot.Limits.WristMarginDeg.ToString(ci)}deg  " +
                      $"mount=[{string.Join(" ", Robot.MountAtHome.Select(v => v.ToString("0.##", ci)))}]");
        sb.AppendLine("wall_code,stroke_mm,x_mm,y_mm,z_mm,status,usable,margin_deg,flange_reach_mm,normal_dist_mm," +
                      "a_j1,a_j2,a_j3,a_j4,a_j5,l_j1,l_j2,l_j3,l_j4,l_j5,f_j1,f_j2,f_j3,f_j4,f_j5,reason");
        foreach (var c in Cells)
        {
            static string J(double[]? j, int i, CultureInfo ci) => j is { Length: 6 } ? j[i].ToString("0.0", ci) : "";
            sb.Append(c.WallCode).Append(',')
              .Append(c.StrokeMm.ToString("0", ci)).Append(',')
              .Append(c.Xmm.ToString("0", ci)).Append(',')
              .Append(c.Ymm.ToString("0", ci)).Append(',')
              .Append(c.Zmm.ToString("0", ci)).Append(',')
              .Append(c.Status).Append(',')
              .Append(c.Usable ? 1 : 0).Append(',')
              .Append(c.MarginDeg?.ToString("0.0", ci) ?? "").Append(',')
              .Append(c.FlangeReachMm.ToString("0", ci)).Append(',')
              .Append(c.NormalDistanceMm.ToString("0", ci));
            for (var i = 0; i < 5; i++) sb.Append(',').Append(J(c.ApproachJointsDeg, i, ci));
            for (var i = 0; i < 5; i++) sb.Append(',').Append(J(c.AlignJointsDeg, i, ci));
            for (var i = 0; i < 5; i++) sb.Append(',').Append(J(c.FocusJointsDeg, i, ci));
            sb.Append(",\"").Append(c.Reason.Replace("\"", "'")).AppendLine("\"");
        }
        return sb.ToString();
    }

    public static string Label(ReachStatus s) => s switch
    {
        ReachStatus.Ok => "도달",
        ReachStatus.Tight => "빠듯",
        ReachStatus.FlangeShort => "뻗음부족",
        ReachStatus.PathUnsafe => "경로특이점",
        ReachStatus.BranchChange => "가지전환",
        ReachStatus.SelfCollision => "자기간섭",
        ReachStatus.PostureLimit => "자세한계",
        ReachStatus.IkFailed => "IK실패",
        _ => "범위밖",
    };
}

/// <summary>면·스트로크·x 한 줄 요약.</summary>
public sealed record ReachSummaryRow(
    string WallCode, double StrokeMm, double Xmm, int Total, int Ok, int Tight, ReachStatus? MainFailure)
{
    public int Usable => Ok + Tight;
}
