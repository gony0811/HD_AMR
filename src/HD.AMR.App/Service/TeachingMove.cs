using HD.AMR.App.Communication;
using HD.AMR.App.Data.Entities;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service;

/// <summary>
/// Teaching 페이지 '이동' 버튼 — Web(Teaching.razor)·Desktop(TeachingViewModel) 공용.
/// 베이스 기준 위치는 <b>저장된 관절값으로 MoveJ</b> 한다. 홈 → 홈_1.5 → 홈_2 처럼 J3 부호가 바뀌는
/// (팔꿈치 자세가 뒤집히는) 위치는 MoveL 이 직선 경로 중 J3=0 특이점을 지나야 해 rc=38/112 로 갈 수 없고,
/// 자세(pose)에서 IK 를 다시 풀면 다른 팔꿈치 해로 갈 수 있으므로 캡처한 J1~J6 를 그대로 쓴다.
/// 작업물 좌표계 기준(UserFrame&gt;0) 위치는 프레임 재등록 시 목표가 바뀌어 저장 관절값이 무효라 기존 MoveL 유지.
/// </summary>
public static class TeachingMove
{
    /// <summary>관절 이동(MoveJ) 속도 비율 파라미터 키. 같은 속도 % 라도 MoveJ 는 관절 최대속도 기준이라
    /// MoveL 보다 약 2배 빠르다 — 이 비율을 화면 속도에 곱해 종전 MoveL 체감 속도에 맞춘다.</summary>
    public const string JointVelocityScaleKey = "Teaching.JointMoveVelocityScale";
    public const double DefaultJointVelocityScale = 0.45;

    /// <summary>비율 로드 — 없거나 (0, 1] 밖이면 기본값.</summary>
    public static async Task<double> LoadJointVelocityScaleAsync(ParameterService param)
        => await param.GetDoubleAsync(JointVelocityScaleKey) is > 0 and <= 1 and var s ? s : DefaultJointVelocityScale;

    /// <summary>홈 이동(기준 자세 안전 복귀) 때 벽면에서 직선으로 물러나는 거리 파라미터 키 [mm].
    /// 자동 운전 복귀의 <see cref="Sequence.Steps.SequenceEntry.RetractDistanceKey"/>(기본 300mm)와 별개다.</summary>
    public const string HomeRetractDistanceKey = "Teaching.HomeRetractDistanceMm";
    public const double DefaultHomeRetractDistanceMm = 100.0;
    internal const double MinHomeRetractDistanceMm = 10.0, MaxHomeRetractDistanceMm = 600.0;

    /// <summary>홈 이동 때 벽면 후퇴를 하는 TCP–벽 거리 상한 파라미터 키 [mm] — TCP 가 벽에서 이보다 멀면 후퇴하지 않는다.</summary>
    public const string HomeRetractTriggerKey = "Teaching.HomeRetractTriggerMm";
    public const double DefaultHomeRetractTriggerMm = 400.0;
    internal const double MinHomeRetractTriggerMm = 50.0, MaxHomeRetractTriggerMm = 2000.0;

    /// <summary>depth 프레임이 이보다 오래됐으면 벽 거리를 모르는 것으로 본다.</summary>
    private static readonly TimeSpan DepthMaxAge = TimeSpan.FromSeconds(1);

    /// <summary>후퇴 거리 파라미터 값 → 쓸 값 [mm]. 비거나 범위 밖이면 기본 100mm.</summary>
    internal static double ResolveHomeRetractDistance(double? v)
        => v is { } d && double.IsFinite(d) && d >= MinHomeRetractDistanceMm && d <= MaxHomeRetractDistanceMm
            ? d : DefaultHomeRetractDistanceMm;

    /// <summary>후퇴 판정 거리 파라미터 값 → 쓸 값 [mm]. 비거나 범위 밖이면 기본 400mm.</summary>
    internal static double ResolveHomeRetractTrigger(double? v)
        => v is { } d && double.IsFinite(d) && d >= MinHomeRetractTriggerMm && d <= MaxHomeRetractTriggerMm
            ? d : DefaultHomeRetractTriggerMm;

    /// <summary>
    /// depth 카메라 거리(카메라 광학 원점 → 벽, 광축 방향)를 TCP → 벽 거리로 바꾼다.
    /// 카메라 원점은 TCP 에서 핸드아이 T_T_C 의 평행이동 <paramref name="handEye"/>[0..2] 만큼 떨어져 있으므로
    /// 그 광축 방향 성분을 더한다(카메라가 TCP 보다 벽에서 멀면 음수 — TCP 가 그만큼 벽에 더 가깝다).
    /// 카메라 광축이 툴 광축(<paramref name="opticalAxis"/>)과 나란하다고 본다.
    /// </summary>
    internal static double TcpWallDistanceMm(double depthMm, IReadOnlyList<double>? handEye, ToolAxisDir opticalAxis)
    {
        if (handEye is not { Count: >= 3 }) return depthMm;
        int col = (int)opticalAxis / 2;
        double sign = (int)opticalAxis % 2 == 0 ? 1.0 : -1.0;
        return depthMm + sign * handEye[col];
    }

    /// <summary>
    /// 홈 이동 벽면 후퇴 판정 — 후퇴하지 않을 이유를 돌려준다(null = 후퇴).
    /// TCP 가 벽에서 <paramref name="triggerMm"/> 이하이거나, 벽 거리를 모르면(카메라 미연결·프레임 없음·너무 가까워
    /// depth 무효) 안전하게 후퇴한다.
    /// </summary>
    internal static string? HomeRetractSkipReason(double? tcpWallMm, double triggerMm)
        => tcpWallMm is { } d && d > triggerMm
            ? $"TCP–벽 거리 {d:0}mm > {triggerMm:0}mm (벽에서 충분히 떨어짐)"
            : null;

    /// <summary>현재 depth 프레임으로 TCP–벽 거리 [mm]를 잰다. 모르면 null 과 그 이유.</summary>
    internal static async Task<(double? Mm, string Detail)> MeasureTcpWallDistanceAsync(
        CameraService? camera, ParameterService param, ToolAxisDir opticalAxis, int tool, ILogger? logger)
    {
        if (camera is null || !camera.IsStreaming) return (null, "카메라 미연결");
        if (DateTime.UtcNow - camera.LastFrameAt > DepthMaxAge) return (null, "depth 프레임 오래됨");
        if (Sequence.Steps.WObjPointProbe.CenterDepthMm(camera.LatestDepth) is not { } depth)
            return (null, "depth 중앙 영역 무효(너무 가깝거나 측정 불가)");

        double[]? handEye = null;
        try
        {
            if (await param.GetAsync(CalibrationService.HandEyeKey) is { } raw)
                handEye = System.Text.Json.JsonSerializer.Deserialize<double[]>(raw);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning("[Teaching] 핸드아이 T_T_C 읽기 실패 — depth 거리를 그대로 TCP 거리로 씀: {Msg}", ex.Message);
        }
        if (handEye is not { Length: 6 } || handEye.All(v => v == 0))
        {
            handEye = null;
            logger?.LogWarning("[Teaching] 핸드아이 T_T_C 미설정 — depth 거리를 그대로 TCP 거리로 씀");
        }
        else if (await param.GetDoubleAsync(CalibrationService.HandEyeToolKey) is { } heTool && (int)heTool != tool)
        {
            logger?.LogWarning("[Teaching] 핸드아이 측정 공구({HeTool})와 이동 공구({Tool})가 다름 — TCP–벽 거리가 두 공구 TCP 차이만큼 틀릴 수 있음",
                (int)heTool, tool);
        }
        var mm = TcpWallDistanceMm(depth, handEye, opticalAxis);
        return (mm, $"depth {depth:0}mm → TCP {mm:0}mm");
    }

    /// <summary>true = 저장된 관절값으로 MoveJ 할 위치(베이스 기준 + 관절값 캡처됨).</summary>
    public static bool UsesJointMove(TeachingPosition p)
        => p.UserFrame is not > 0 && p.J1.HasValue && p.J2.HasValue && p.J3.HasValue
           && p.J4.HasValue && p.J5.HasValue && p.J6.HasValue;

    /// <summary>홈 → 홈 2 자세 전환 경유 순서(홈 2 → 홈 은 역순). 홈에서 홈 2 로 바로 MoveJ 하면 관절 보간 경로에서
    /// J5 가 AMR 차체와 충돌하므로(2026-11-09 현장) 이 순서로 경유한다. ready 는 미티칭이면 건너뛰고, 홈 1.5·1.6 은 필수.</summary>
    public static readonly string[] HomeRouteKeys = { "home", "ready", "home15", "home16", "home2" };

    /// <summary>현재 관절이 홈/홈 2 에 '있다'고 보는 관절 허용오차 [도] (최대 관절 차).</summary>
    internal const double RouteSnapToleranceDeg = 2.0;

    /// <summary>경로 계획 결과. <see cref="Error"/> 가 있으면 움직이지 않는다.</summary>
    public sealed record RoutePlan(IReadOnlyList<TeachingPosition> Steps, string? Error = null)
    {
        public bool IsVia => Steps.Count > 1;
    }

    private static string SlotName(string key)
        => TeachingService.Slots.FirstOrDefault(x => x.Key == key).Name ?? key;

    private static double[] Joints(TeachingPosition p)
        => new[] { p.J1!.Value, p.J2!.Value, p.J3!.Value, p.J4!.Value, p.J5!.Value, p.J6!.Value };

    /// <summary>최대 관절 차 [도] — ±360° 감김은 같은 각으로 본다.</summary>
    internal static double JointDistance(double[] a, double[] b)
    {
        var max = 0.0;
        for (var i = 0; i < 6; i++)
        {
            var d = (a[i] - b[i]) % 360.0;
            if (d > 180.0) d -= 360.0;
            else if (d < -180.0) d += 360.0;
            max = Math.Max(max, Math.Abs(d));
        }
        return max;
    }

    /// <summary>
    /// 목표까지의 이동 순서를 정한다(2026-11-09 운영안). 경유는 <b>홈 ↔ 홈 2 사이만</b> 한다:
    /// · 현재 홈(±<see cref="RouteSnapToleranceDeg"/>°)에서 홈 2 로 → 작업 준비 → 홈 1.5 → 홈 1.6 → 홈 2.
    /// · 현재 홈 2 에서 홈 으로 → 그 역순.
    /// · 그 밖(검사 자세·경유점·임의 자세에서 홈 2 등)은 목표로 바로 이동(종전 동작).
    /// 경유가 필요한데 홈 1.5·1.6 이 미티칭이면 움직이지 않고 사유를 돌려준다.
    /// </summary>
    public static RoutePlan PlanRoute(TeachingPosition target, double[] cur, IEnumerable<TeachingPosition> all)
    {
        string from;
        if (target.Key == "home2") from = "home";
        else if (target.Key == "home") from = "home2";
        else return new([target]);
        if (!UsesJointMove(target)) return new([target]);

        var byKey = all.Where(p => p.IsTaught && UsesJointMove(p))
                       .GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First());
        if (!byKey.TryGetValue(from, out var start) || JointDistance(cur, Joints(start)) > RouteSnapToleranceDeg)
            return new([target]);

        var middle = HomeRouteKeys.Skip(1).Take(HomeRouteKeys.Length - 2);
        if (from == "home2") middle = middle.Reverse();
        var steps = new List<TeachingPosition>();
        foreach (var key in middle)
        {
            if (byKey.TryGetValue(key, out var via)) { steps.Add(via); continue; }
            if (key == "ready") continue; // 선택 경유점
            return new([target],
                $"'{target.Name}' 으로 가려면 경유점 '{SlotName(key)}' 이 필요합니다 — 바로 가면 J5 가 차체와 " +
                "충돌할 수 있습니다. Teaching 에서 먼저 저장하세요.");
        }
        steps.Add(target);
        return new(steps);
    }

    /// <summary>홈/홈 2 도착 후 리프트를 내리는 높이 [mm].</summary>
    public const int HomeLiftHeightMm = 0;

    /// <summary>도착 후 리프트를 <see cref="HomeLiftHeightMm"/> 로 내리는 위치(홈 위치·홈 위치_2).</summary>
    public static bool LowersLiftOnArrival(TeachingPosition target) => target.Key is "home" or "home2" or "home3" or "home4";

    /// <summary>
    /// 기준 자세(홈 위치·_2·_3·_4)로 가는데 현재 관절이 어느 티칭 위치(관절 저장분)에서도
    /// <see cref="RouteSnapToleranceDeg"/> 밖이면 true — 검사 자세처럼 벽 앞에 팔을 뻗은 상태로 보고
    /// 자동 주문과 같은 기준 자세 복귀(벽면 후퇴 → 경유 → 기준 자세)를 먼저 한다.
    /// 티칭 위치 위(경유점·검사 준비 등)면 종전처럼 바로 이동한다.
    /// </summary>
    internal static bool NeedsSafeReturn(TeachingPosition target, double[] cur, IEnumerable<TeachingPosition> all)
    {
        if (!LowersLiftOnArrival(target) || !UsesJointMove(target)) return false;
        return !all.Any(p => p.IsTaught && UsesJointMove(p) && JointDistance(cur, Joints(p)) <= RouteSnapToleranceDeg);
    }

    /// <summary>
    /// 안전 복귀가 홈 모드 경로(벽면 후퇴 → 작업 준비 → 홈)로 갈 때 작업 준비 위치에서 멈출 목표 — 홈 위치_3·_4.
    /// 작업 준비 ↔ 홈 위치_3·_4 는 관절 차가 몇 ° 라 바로 가고, 차체에 가장 가까운 홈 위치를 들렀다 나가지 않는다.
    /// 홈 위치_2 는 제외 — 홈 위치에서 출발해야 홈 1.5·1.6 경유 경로(<see cref="PlanRoute"/>)를 탄다.
    /// </summary>
    internal static bool StopsAtReadyOnSafeReturn(TeachingPosition target) => target.Key is "home3" or "home4";

    /// <summary>경로 이동 결과. Rc≠0 이면 <see cref="FailedAt"/> 에서 실패, <see cref="Error"/> 가 있으면 움직이지 않았다.
    /// <see cref="Lift"/> 는 홈/홈 2 도착 후 리프트 하강 결과(대상 아니거나 코봇 이동 실패면 null).</summary>
    public sealed record RouteMoveResult(int Rc, RoutePlan Plan, TeachingPosition? FailedAt = null,
        TelescopicMoveResult? Lift = null, IReadOnlyList<string>? SafeReturn = null)
    {
        public bool CobotOk => Rc == 0 && Plan.Error is null;
        public bool Ok => CobotOk && Lift is not { Ok: false };
    }

    /// <summary>티칭 위치로 이동 — 홈 ↔ 홈 2 전환이면 <see cref="PlanRoute"/> 경로대로 경유한다.</summary>
    /// <param name="all">티칭 위치 전체(경유점 조회용).</param>
    /// <param name="onStep">각 구간 이동 직전에 불린다(진행 표시용).</param>
    /// <param name="lift">주면 홈/홈 2 도착 후 리프트를 <see cref="HomeLiftHeightMm"/> 로 내리고 도달까지 기다린다.</param>
    /// <param name="onLift">리프트 하강 직전에 불린다(진행 표시용).</param>
    /// <param name="param">주면 기준 자세(홈 위치·_2·_3·_4)로 갈 때 <see cref="NeedsSafeReturn"/> 이면 자동 주문과 같은
    /// 복귀(벽면 후퇴 → 경유 → 기준 자세)를 먼저 한다. 광축 설정을 읽는 데 쓴다.</param>
    /// <param name="onSafeReturn">안전 복귀 직전에 불린다(진행 표시용).</param>
    /// <param name="camera">안전 복귀의 벽면 후퇴 판정용 depth 카메라 — TCP 가 벽에서 <see cref="HomeRetractTriggerKey"/>(기본 400mm)
    /// 이하일 때만 <see cref="HomeRetractDistanceKey"/>(기본 100mm) 만큼 물러난다. 벽 거리를 모르면 물러난다.</param>
    public static async Task<RouteMoveResult> MoveAlongRouteAsync(CobotService cobot, IEnumerable<TeachingPosition> all,
        TeachingPosition target, int tool, double vel, double jointVelScale, Action<TeachingPosition>? onStep,
        CancellationToken ct, ILogger? logger = null, TelescopicService? lift = null, Action? onLift = null,
        ParameterService? param = null, Action? onSafeReturn = null, CameraService? camera = null)
    {
        var allList = all as IReadOnlyList<TeachingPosition> ?? all.ToList();
        var cur = await cobot.Rpc.GetActualJointPosAsync(ct: ct);

        IReadOnlyList<string>? safeReturn = null;
        if (param is not null && NeedsSafeReturn(target, cur, allList))
        {
            // 검사 자세처럼 티칭 위치 밖에서 기준 자세로 바로 MoveJ 하면 팔을 뻗은 채 J2 가 크게 돌아 공구가 벽·천장을
            // 쓸고 지나간다(실기 2026-11-19 15:36 T 면 → 홈 위치_2). 자동 주문 복귀와 같은 경로로 먼저 기준 자세에 온다.
            onSafeReturn?.Invoke();
            var ctx = new Sequence.SequenceContext
            {
                Positions = allList.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First()),
                Tool = tool,
                Velocity = (int)Math.Round(vel),
            };
            await Sequence.Steps.WeldSequenceSupport.LoadOpticalAxisAsync(param, ctx);
            logger?.LogInformation("[Teaching] '{Target}' 이동 — 티칭 위치 밖(현재 관절 [{Cur}]) → 자동 주문과 같은 기준 자세 복귀 먼저",
                target.Name, string.Join(", ", cur.Select(v => v.ToString("0.0"))));
            var retractMm = ResolveHomeRetractDistance(await param.GetDoubleAsync(HomeRetractDistanceKey));
            var triggerMm = ResolveHomeRetractTrigger(await param.GetDoubleAsync(HomeRetractTriggerKey));
            var retract = new Sequence.Steps.WallRetractOptions(retractMm, async _ =>
            {
                // 광축이 없으면 SequenceEntry 가 후퇴 단계에서 정지시킨다 — 여기서는 판정하지 않는다.
                if (ctx.OpticalAxis is not { } axis) return null;
                var (mm, detail) = await MeasureTcpWallDistanceAsync(camera, param, axis, tool, logger);
                var skip = HomeRetractSkipReason(mm, triggerMm);
                logger?.LogInformation("[Teaching] 벽면 후퇴 판정 — {Detail}, 기준 {Trigger:0}mm 이하면 {Dist:0}mm 후퇴 → {Result}",
                    detail, triggerMm, retractMm, skip is null ? "후퇴" : "생략");
                return skip;
            });
            safeReturn = await Sequence.Steps.SequenceEntry.ReturnToBaseAsync(cobot, ctx,
                logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct, retract,
                stopAtReady: StopsAtReadyOnSafeReturn(target));
            cur = await cobot.Rpc.GetActualJointPosAsync(ct: ct);
        }

        var plan = PlanRoute(target, cur, allList);
        var curText = string.Join(", ", cur.Select(v => v.ToString("0.0")));
        if (plan.Error is not null)
        {
            logger?.LogWarning("[Teaching] '{Target}' 이동 거부 — {Error} (현재 관절 [{Cur}])", target.Name, plan.Error, curText);
            return new(-1, plan, SafeReturn: safeReturn);
        }
        logger?.LogInformation("[Teaching] '{Target}' 이동 시작 — 경로 {Route} (현재 관절 [{Cur}], 속도 {Vel}%)",
            target.Name, string.Join(" → ", plan.Steps.Select(s => s.Name)), curText, vel);
        foreach (var step in plan.Steps)
        {
            onStep?.Invoke(step);
            var rc = await MoveToAsync(cobot, step, tool, vel, jointVelScale, ct);
            if (rc != 0)
            {
                logger?.LogWarning("[Teaching] '{Step}' 이동 실패 (rc={Rc}){Desc} — 목표 '{Target}'",
                    step.Name, rc, FairinoErrorCodes.Suffix(rc), target.Name);
                return new(rc, plan, step, SafeReturn: safeReturn);
            }
        }
        logger?.LogInformation("[Teaching] '{Target}' 이동 완료", target.Name);

        // 리프트를 쓰지 않는 운영(Telescopic:Enabled = false)이면 하강 지령 자체를 건너뛴다.
        if (lift is null || lift.IsDisabled || !LowersLiftOnArrival(target))
            return new(0, plan, SafeReturn: safeReturn);

        // 홈/홈 2 = 코봇이 접힌 기준 자세 — 도착을 확인한 뒤에만 리프트를 내린다(이동 실패 시 위에서 이미 반환).
        onLift?.Invoke();
        logger?.LogInformation("[Teaching] '{Target}' 도착 — 리프트 {Height}mm 하강", target.Name, HomeLiftHeightMm);
        var lr = await lift.MoveToHeightAndWaitAsync(HomeLiftHeightMm, ct: ct);
        if (lr.Ok)
            logger?.LogInformation("[Teaching] 리프트 하강 완료 — {Msg}", lr.Message);
        else
            logger?.LogWarning("[Teaching] 리프트 하강 실패 — {Msg}", lr.Message);
        return new(0, plan, Lift: lr, SafeReturn: safeReturn);
    }

    /// <summary>화면 표시용 결과 문구(Web·Desktop 공용).</summary>
    public static string Describe(RouteMoveResult r, TeachingPosition target)
    {
        var via = r.Plan.IsVia ? $" (경유: {string.Join(" → ", r.Plan.Steps.Select(s => s.Name))})" : "";
        if (r.SafeReturn is { Count: > 0 } sr) via = $" (먼저 {string.Join(" → ", sr)}){via}";
        if (r.Plan.Error is { } err) return err;
        if (!r.CobotOk) return $"'{r.FailedAt?.Name}' 이동 실패 (rc={r.Rc}){FairinoErrorCodes.Suffix(r.Rc)}{via}";
        var liftText = r.Lift switch
        {
            null => "",
            { Ok: true, Moved: false } => $" 리프트 이미 {HomeLiftHeightMm}mm.",
            { Ok: true } l => $" 리프트 {HomeLiftHeightMm}mm 하강 완료 (현재 {l.FinalHeightMm}mm).",
            { } l => $" 리프트 {HomeLiftHeightMm}mm 하강 실패 — {l.Message}",
        };
        return $"'{target.Name}' 위치로 이동 완료.{via}{liftText}";
    }

    /// <summary>티칭 위치로 이동. 반환 rc(0=성공).</summary>
    /// <param name="vel">화면 속도(%). MoveJ 일 때는 <paramref name="jointVelScale"/> 를 곱해 보낸다.</param>
    public static async Task<int> MoveToAsync(CobotService cobot, TeachingPosition p, int tool, double vel,
                                              double jointVelScale, CancellationToken ct)
    {
        var pose = new[] { p.X!.Value, p.Y!.Value, p.Z!.Value, p.Rx!.Value, p.Ry!.Value, p.Rz!.Value };

        if (UsesJointMove(p))
        {
            var joints = new[] { p.J1!.Value, p.J2!.Value, p.J3!.Value, p.J4!.Value, p.J5!.Value, p.J6!.Value };
            // 판정·저장은 ±180° 범위인데 원값을 지령하면 같은 자세에서도 J6 가 한 바퀴 돈다 — 현재 관절 쪽으로 감기 보정.
            var cur = await cobot.Rpc.GetActualJointPosAsync(ct: ct);
            // 캡처 공구와 이동 공구가 다르면 저장 pose 가 관절값과 맞지 않으므로 0 배열 → 정기구학으로 채운다.
            var desc = p.Tool == tool ? pose : new double[6];
            return await cobot.Rpc.MoveJAsync(FairinoRpcClient.UnwrapToward(joints, cur), desc,
                tool: tool, user: 0, vel: vel * jointVelScale, ct: ct);
        }

        double[] target = pose;
        if (p.UserFrame is int n && n > 0 && p.RelX.HasValue)
        {
            // 작업물 추종: 현재(재등록된) 프레임 T_N 에 상대 pose 적용 → 베이스 목표.
            var tN = await cobot.Rpc.GetWObjCoordAsync(n, ct);
            var rel = new[] { p.RelX!.Value, p.RelY!.Value, p.RelZ!.Value, p.RelRx!.Value, p.RelRy!.Value, p.RelRz!.Value };
            target = FrameMath.FromFrame(rel, tN);
        }
        return await cobot.Rpc.MoveLAsync(target, tool: tool, user: 0, vel: vel, ct: ct);
    }
}
