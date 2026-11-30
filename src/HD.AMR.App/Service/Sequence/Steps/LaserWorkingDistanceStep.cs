using HD.AMR.App.Communication;
using HD.AMR.App.Models;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service.Sequence.Steps;

/// <summary>
/// ④⁺ 레이저 WD 거리 조정 — ④ 평탄면 센터링(틸트 보정) 직후, 레이저 3점 평균 거리
/// (<see cref="LaserDisplacementSensorService.GetPlanePose"/>의 Z, mm)가 파라미터
/// <see cref="WorkingDistanceKey"/> 값과 일치하도록 광축(<see cref="WeldSequenceSupport.DepthAxisKey"/>,
/// 기본 툴 +Z)으로 접근/후퇴한다. ④는 틸트만 보정하고 거리는 조정하지 않으므로 여기서 채운다.
///
/// 기본은 <b>개루프 1회 이동 + 재측정 검증</b>. 이동이 측정에 반영되지 않는 상황(광축 매핑 수직, 센서 미갱신,
/// 부호 반대)에서 잔차만큼 반복 이동하면 효과 없는 방향으로 누적 이동하는 위험이 있으므로, 그런 응답이면
/// 원인별 안내와 함께 즉시 실패시킨다. 측정이 기대 방향으로 정상 반응했고 남은 잔차가
/// <see cref="MaxCorrectionMm"/> 이내일 때만 잔차만큼 <see cref="MaxCorrections"/> 회까지 보정 이동한다 —
/// 이동 전 측정이 기구물 흔들림으로 조금 어긋나 1~2mm 모자라던 오실패(2026-11-16 L3-R02C15 H04:
/// 이동 26.38mm, 측정변화 25.06mm, 잔차 +1.31mm)를 막는다.
/// 1회 이동이 <see cref="MaxTravelMm"/> 를 넘으면 측정/설정 이상으로 보고 이동하지 않고 실패(클램프 아님).
///
/// 측정은 고정 딜레이가 아니라 <b>안정화 대기</b>(<see cref="SampleStableZAsync"/>)로 수행한다 —
/// MoveL rc=0 반환 후에도 모션이 끝나지 않았거나 센서 내부 평균화 필터가 수렴 중이면 고정 딜레이 판정은
/// 과도 상태 값을 읽는다(실기에서 이동 39mm 중 75%만 반영된 시점에 판정해 오실패한 사례).
///
/// WD 판정 성공 후에는 ②가 저장한 용접선 점 S(<see cref="WeldSequenceSupport.InspectAnchorSeamPointBagKey"/>,
/// 없으면 최초 접근 앵커 <see cref="WeldSequenceSupport.InspectAnchorPoseBagKey"/>)를 현재 면 평행 평면으로 투영해
/// 복귀한다 — 평행도 보정 후에도 광축이 용접선을 지난다. ④ 재시도 횟수와 무관하게 동일한 기준점을 쓴다.
/// 설정된 광축 성분(기본 툴 Z)·회전(평행도)은 건드리지 않는다.
/// </summary>
public class LaserWorkingDistanceStep : ISequenceStep
{
    private readonly CobotService _cobot;
    private readonly LaserDisplacementSensorService _laser;
    private readonly ParameterService _param;
    private readonly ILogger<LaserWorkingDistanceStep> _logger;

    /// <summary>목표 Working Distance(mm) 공통 파라미터 키. 없으면 <see cref="DefaultWorkingDistanceMm"/>.
    /// 면별 값은 뒤에 <c>.{wall_code}</c> 를 붙인 키로 따로 둘 수 있다(<see cref="LaserWorkingDistanceSetting"/>).</summary>
    public const string WorkingDistanceKey = "Sequence.Laser.WorkingDistanceMm";

    /// <summary>파라미터 미설정 시 레이저 WD [mm]. 리치 맵 정렬 준비 거리(고정 300)와는 별개 값이다.</summary>
    public const double DefaultWorkingDistanceMm = 300.0;

    /// <summary>수렴 판정 허용오차(mm).</summary>
    private const double ToleranceMm = 1.0;

    /// <summary>1회 이동 절대 한계(mm). 초과 시 이동하지 않고 실패 — 센서 범위/설정 이상 가드.</summary>
    private const double MaxTravelMm = 200.0;

    /// <summary>이동 전후 측정 변화가 이 값 미만이면 "측정 불변"으로 진단한다(mm).</summary>
    private const double NoResponseMm = 0.5;

    /// <summary>보정 이동을 허용하는 최대 잔차(mm). 이보다 크면 보정하지 않고 실패.</summary>
    internal const double MaxCorrectionMm = 5.0;

    /// <summary>첫 이동 뒤 보정 이동 최대 횟수.</summary>
    internal const int MaxCorrections = 2;

    /// <summary>보정 이동을 허용하는 측정 응답 비율 범위(|측정변화| / |이동량|). 정상 반응일 때만 보정한다.</summary>
    private const double MinResponseRatio = 0.5, MaxResponseRatio = 1.5;

    /// <summary>
    /// 작은 이동(mm) 기준 — 이보다 작게 움직였으면 측정 응답이 약해도 곧바로 "무반응" 실패로 보지 않는다.
    /// 1~2mm 이동은 센서 평균화 필터가 늦게 따라와 직후 측정이 일부만 반영된다
    /// (실기 2026-11-25 13:48 T R10C25 묶음 점2: 이동 +1.47mm, 0.3초 뒤 측정변화 −0.34mm → 묶음 해제).
    /// </summary>
    internal const double SmallMoveMm = 3.0;

    /// <summary>작은 이동 뒤 응답이 약하면 이만큼 더 기다렸다가 다시 잰다(ms).</summary>
    private const int SmallMoveSettleMs = 1000;

    /// <summary>안정화 폴링 간격(ms).</summary>
    private const int PollMs = 150;

    /// <summary>이동 도착 판정 — TCP 가 앵커에서 이동량만큼(±<see cref="ArriveToleranceMm"/>) 옮겨졌고, 연속 두 폴링 사이
    /// 위치 변화가 <see cref="ArriveStillMm"/> 미만이면 도착으로 본다.</summary>
    internal const double ArriveToleranceMm = 0.3, ArriveStillMm = 0.05;

    /// <summary>도착 확인 폴링 간격·한도(ms). 한도를 넘으면 경고만 남기고 측정으로 넘어간다(종전 동작).</summary>
    private const int ArrivePollMs = 50, ArriveTimeoutMs = 5000;

    /// <summary>횡복귀 성분별 절대 한계 파라미터 키 [mm]. 초과 시 이동하지 않고 실패 — 앵커/자세 이상 가드.</summary>
    public const string MaxReturnKey = "Sequence.Laser.MaxReturnMm";

    /// <summary>횡복귀 한계 기본값 [mm] — 300 → 400(2026-11-21 T L4-R09C26 H1: 평탄면 자리 재시도 2회 + 재탐색으로
    /// 용접선에서 306.7mm 떨어져 복귀 거부).</summary>
    internal const double DefaultMaxReturnMm = 400.0;

    /// <summary>허용 범위 [mm] — 밖이거나 비면 기본값.</summary>
    internal const double MinMaxReturnMm = 50.0, MaxMaxReturnMm = 1000.0;

    /// <summary>파라미터 값 → 쓸 한계 [mm]. 비거나 범위 밖이면 기본값.</summary>
    internal static double ResolveMaxReturnMm(double? value)
        => value is { } v && double.IsFinite(v) && v >= MinMaxReturnMm && v <= MaxMaxReturnMm ? v : DefaultMaxReturnMm;

    /// <summary>이 값 미만의 횡복귀 성분은 무시한다(mm).</summary>
    private const double SkipReturnMm = 0.5;

    private readonly string _key;
    private readonly string _displayName;
    private readonly int _order;

    public LaserWorkingDistanceStep(
        string key, string displayName, int order,
        CobotService cobot, LaserDisplacementSensorService laser,
        ParameterService param, ILogger<LaserWorkingDistanceStep> logger)
    {
        _cobot = cobot;
        _laser = laser;
        _param = param;
        _logger = logger;
        _key = key;
        _displayName = displayName;
        _order = order;
    }

    public const string BundlePoint2Key = "laserWorkingDistanceBundlePoint2";

    public string Key => _key;
    public string DisplayName => _displayName;
    public int DefaultOrder => _order;

    public StepValidation Validate(SequenceContext context)
    {
        if (!_cobot.IsConnected)
            return StepValidation.Fail("코봇 RPC 미연결");
        if (!_laser.IsConnected)
            return StepValidation.Fail("레이저 변위센서 미연결 — 거리 측정 불가");

        return StepValidation.Ok();
    }

    public async Task<StepResult> ExecuteAsync(SequenceContext context, CancellationToken ct)
    {
        if (_key == BundlePoint2Key && !BundleTeach.IsActive(context))
            return StepResult.Ok("묶음 점2가 아님 — WD 재조정 생략.");

        var result = await AdjustAsync(context, ct);
        if (_key != BundlePoint2Key || result.Success || !BundleTeach.TryMarkDissolved(context))
        {
            if (result.Success && _key == BundlePoint2Key)
                context.Bag[BundleTeach.Point2WdKey] = true;
            return result;
        }
        _logger.LogWarning("묶음 점2 WD 실패 — 단독 교시로 전환: {Msg}", result.Message);
        context.Progress?.Invoke($"⚠ 묶음 점2 WD 실패, 단독 교시로 진행: {result.Message}");
        var back = await BundleTeach.RepositionToSoloAsync(_cobot, _param, _logger, context, ct);
        return back.Success
            ? StepResult.Ok($"묶음 해제 — 단독 교시. 원인: {result.Message}")
            : StepResult.Fail($"{result.Message} / {back.Message}");
    }

    private async Task<StepResult> AdjustAsync(SequenceContext context, CancellationToken ct)
    {
        // 면별 값(…WorkingDistanceMm.{wall_code})이 있으면 그것, 없으면 공통 값.
        var wall = LaserWorkingDistanceSetting.WallOf(context);
        var (wd, wdSource) = await LaserWorkingDistanceSetting.ResolveAsync(_param, wall);
        if (wd is < 100 or > 1000)
            return StepResult.Fail($"'{wdSource}' 범위 초과 ({wd:0.#}mm) — 100~1000mm 로 설정하세요.");

        var (depthAxis, axisFromParam) = await WeldSequenceSupport.GetDepthAxisAsync(_param);
        if (!axisFromParam)
            return StepResult.Fail(WeldSequenceSupport.OpticalAxisMissingMessage(DisplayName));

        // ── 이동 전 측정 (④ 마지막 모션 직후 진입 — 안정화 대기 필수) ──
        var (z1, note1) = await SampleStableZAsync(ct);
        if (z1 is null)
            return StepResult.Fail($"레이저 3점 거리 측정 실패: {note1}");

        var delta = z1.Value - wd;
        _logger.LogInformation(
            "[레이저 WD 거리 조정] WD 조정: 면={Wall}, z={Z:0.##}mm, 목표={Wd:0.#}mm({Source}), Δ={Delta:+0.##;-0.##}mm",
            wall ?? "-", z1.Value, wd, wdSource, delta);
        await LogDiagnosticsAsync("이동 전", context, wall, wd, wdSource, depthAxis, ct);

        if (Math.Abs(delta) <= ToleranceMm)
        {
            var (retOk0, retNote0) = await ReturnLateralAsync(context, depthAxis, ct);
            if (retOk0) await LogDiagnosticsAsync("완료(이동 생략)", context, wall, wd, wdSource, depthAxis, ct);
            return retOk0
                ? StepResult.Ok(
                    $"이미 WD 근방 — z={z1.Value:0.##}mm (목표 {wd:0.#}mm, 잔차 {delta:+0.##;-0.##}mm), 이동 생략.{retNote0}")
                : StepResult.Fail(retNote0);
        }

        if (Math.Abs(delta) > MaxTravelMm)
            return StepResult.Fail(
                $"이동량 {delta:+0.#;-0.#}mm 가 한계 ±{MaxTravelMm:0}mm 초과 — " +
                $"측정값(z={z1.Value:0.#}mm) 또는 '{wdSource}' 설정을 확인하세요.");

        // ── 개루프 이동 + 재측정 검증. 정상 반응·작은 잔차면 보정 이동(최대 MaxCorrections 회) ──
        // delta>0 = 대상이 목표보다 멀다 = 전방(광축) 접근. ③ MoveToDistanceAsync 와 동일 부호 규약.
        var move = delta;            // 이번 이동량
        var totalMove = 0.0;
        var zBefore = z1.Value;
        double residual, change;
        double z2Value;
        for (int attempt = 0; ; attempt++)
        {
            var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
            var offset = new double[6];
            FlatSurfaceCenteringService.ApplyAxis(offset, depthAxis, move);

            _logger.LogInformation(
                "[레이저 WD 거리 조정] WD {Kind}: 툴{Axis} {Delta:+0.##;-0.##}mm",
                attempt == 0 ? "접근" : $"보정 {attempt}회차",
                FlatSurfaceCenteringService.AxisName(depthAxis), move);

            var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
                tool: context.Tool, vel: context.Velocity, ct: ct);
            if (rc == 112)
                return StepResult.Fail(
                    $"WD 접근 이동 실패 (rc=112: 목표 자세 도달 불가) — " +
                    $"광축 매핑(툴{FlatSurfaceCenteringService.AxisName(depthAxis)})/방향을 확인하세요.");
            if (rc != 0)
                return StepResult.Fail($"WD 접근 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");
            totalMove += move;

            // ── 코봇이 실제로 도착할 때까지 기다린다 ── MoveL 은 rc=0 을 모션 완료 전에 돌려줄 수 있고, 1mm 안팎의 작은
            // 보정 이동은 레이저 값이 안정 폭(0.3mm) 안에서만 변해 아래 안정화 대기가 '움직이기 전 값' 을 바로 확정한다
            // (실기 2026-11-18 11:37 PL R01C13 묶음 점2: +1.03mm 보정에 측정변화 +0.08mm, 309ms 만에 확정 → 묶음 해제).
            await WaitArrivedAsync(anchor, Math.Abs(move), context.Tool, ct);

            // ── 재측정 검증(모션 없음) — 안정화 대기 후 실측 응답으로 원인 진단 ──
            // 고정 딜레이 대신 안정화 폴링이 모션 잔여/센서 필터 수렴 대기를 겸한다.
            var (z2, note2) = await SampleStableZAsync(ct);
            if (z2 is null)
                return StepResult.Fail($"이동 후 레이저 재측정 실패: {note2}");

            z2Value = z2.Value;
            residual = z2Value - wd;
            change = z2Value - zBefore;   // 정상이면 ≈ −move (이동한 만큼 거리가 줄거나 늘어남)
            _logger.LogInformation(
                "[레이저 WD 거리 조정] WD 검증: z={Z:0.##}mm, 잔차={Res:+0.##;-0.##}mm, 측정변화={Chg:+0.##;-0.##}mm (기대 {Exp:+0.##;-0.##}mm)",
                z2Value, residual, change, -move);

            // 작은 이동인데 응답이 약하면 센서가 아직 따라오는 중일 수 있다 — 잠깐 기다렸다 다시 잰다.
            if (NeedsSettleRetry(move, change, residual))
            {
                _logger.LogInformation(
                    "[레이저 WD 거리 조정] 작은 이동({Move:+0.##;-0.##}mm)에 측정변화 {Chg:+0.##;-0.##}mm — {Ms}ms 기다렸다 다시 측정",
                    move, change, SmallMoveSettleMs);
                await Task.Delay(SmallMoveSettleMs, ct);
                var (z3, note3) = await SampleStableZAsync(ct);
                if (z3 is null)
                    return StepResult.Fail($"이동 후 레이저 재측정 실패: {note3}");
                z2Value = z3.Value;
                residual = z2Value - wd;
                change = z2Value - zBefore;
                _logger.LogInformation(
                    "[레이저 WD 거리 조정] WD 재검증: z={Z:0.##}mm, 잔차={Res:+0.##;-0.##}mm, 측정변화={Chg:+0.##;-0.##}mm (기대 {Exp:+0.##;-0.##}mm)",
                    z2Value, residual, change, -move);
            }
            await LogDiagnosticsAsync(attempt == 0 ? "이동 후" : $"보정 {attempt}회차 후", context, wall, wd, wdSource, depthAxis, ct);

            var normal = ShouldCorrect(move, change, residual);
            if (Math.Abs(residual) <= ToleranceMm || attempt >= MaxCorrections
                || !(normal || ShouldCorrectSmall(move, change, residual)))
                break;

            _logger.LogInformation(
                "[레이저 WD 거리 조정] 잔차 {Res:+0.##;-0.##}mm — {Why}(측정변화 {Chg:+0.##;-0.##}mm / 이동 {Move:+0.##;-0.##}mm)이라 잔차만큼 보정 이동",
                residual, normal ? "정상 반응" : "작은 이동·작은 잔차", change, move);
            move = residual;
            zBefore = z2Value;
        }

        if (Math.Abs(residual) <= ToleranceMm)
        {
            var (retOk, retNote) = await ReturnLateralAsync(context, depthAxis, ct);
            if (retOk) await LogDiagnosticsAsync("완료(횡복귀 후)", context, wall, wd, wdSource, depthAxis, ct);
            return retOk
                ? StepResult.Ok(
                    $"WD 도달 — z={z2Value:0.##}mm (목표 {wd:0.#}mm, 이동 {totalMove:+0.##;-0.##}mm, " +
                    $"잔차 {residual:+0.##;-0.##}mm).{retNote}")
                : StepResult.Fail(retNote);
        }

        var axisName = FlatSurfaceCenteringService.AxisName(depthAxis);
        var head = $"WD 미도달 — 잔차 {residual:+0.##;-0.##}mm > 허용 {ToleranceMm}mm " +
                   $"(이동 {move:+0.##;-0.##}mm, 측정변화 {change:+0.##;-0.##}mm). ";

        if (Math.Abs(change) < NoResponseMm)
            return StepResult.Fail(head +
                $"이동해도 측정 거리가 변하지 않음 — 광축 매핑(툴{axisName})이 측정 방향과 수직이거나 " +
                "센서 값이 갱신되지 않고 있습니다.");

        if (change * move > 0)
            return StepResult.Fail(head +
                $"측정 거리가 기대와 반대로 변함 — '{WeldSequenceSupport.DepthAxisKey}' 를 " +
                $"현재 툴{axisName} 의 반대 부호 축으로 설정하세요.");

        if (Math.Abs(residual) <= MaxCorrectionMm && IsNormalResponse(move, change))
            return StepResult.Fail(head +
                $"보정 이동 {MaxCorrections}회 뒤에도 남음 — 측정값이 계속 흔들립니다(기구물 진동·리프트 정착·면 굴곡). " +
                "잠시 뒤 재시도하세요.");

        return StepResult.Fail(head + "측정이 이동량과 크게 다르게 반응 — 센서 노이즈/스케일 설정을 확인하세요.");
    }

    /// <summary>측정 응답이 정상(기대 방향, 이동량의 <see cref="MinResponseRatio"/>~<see cref="MaxResponseRatio"/>배)인지.</summary>
    internal static bool IsNormalResponse(double move, double change)
    {
        if (Math.Abs(move) < 1e-9 || change * move >= 0)   // 무이동·무반응·반대 방향
            return false;
        var ratio = Math.Abs(change) / Math.Abs(move);
        return ratio is >= MinResponseRatio and <= MaxResponseRatio;
    }

    /// <summary>잔차만큼 보정 이동해도 되는지 — 허용 밖이고, <see cref="MaxCorrectionMm"/> 이내이며, 직전 이동에 측정이 정상 반응했을 때만.</summary>
    internal static bool ShouldCorrect(double move, double change, double residual)
        => Math.Abs(residual) > ToleranceMm
           && Math.Abs(residual) <= MaxCorrectionMm
           && IsNormalResponse(move, change);

    /// <summary>
    /// 작은 이동(&lt; <see cref="SmallMoveMm"/>)의 응답이 약해 잔차가 남았으면 다시 잴지. 반대 방향 응답(축 부호 오류)은 제외.
    /// </summary>
    internal static bool NeedsSettleRetry(double move, double change, double residual)
        => Math.Abs(move) < SmallMoveMm
           && Math.Abs(residual) > ToleranceMm
           && change * move <= 0
           && !IsNormalResponse(move, change);

    /// <summary>
    /// 작은 이동 뒤 응답이 약해도, 남은 잔차가 <see cref="SmallMoveMm"/> 이하면 잔차만큼 보정한다 — 잘못 가도 수 mm 라 위험이 작다.
    /// 반대 방향 응답(축 부호 오류)은 보정하지 않는다.
    /// </summary>
    internal static bool ShouldCorrectSmall(double move, double change, double residual)
        => Math.Abs(move) < SmallMoveMm
           && Math.Abs(residual) > ToleranceMm
           && Math.Abs(residual) <= SmallMoveMm
           && change * move <= 0;

    /// <summary>
    /// 면별 WD 차이의 원인 조사용 진단 로그(<see cref="LaserWorkingDistanceSetting.Diagnostics"/>).
    /// 읽기만 하고 로봇을 움직이지 않는다. 읽기 실패는 경고만 남기고 검사를 막지 않는다.
    /// "완료" 단계의 값이 실제 촬영 때의 상태다(횡복귀 뒤라 레이저가 닿는 자리가 "이동 후"와 다를 수 있다).
    /// </summary>
    private async Task LogDiagnosticsAsync(string phase, SequenceContext context, string? wall,
        double wd, string wdSource, ToolAxisDir depthAxis, CancellationToken ct)
    {
        try
        {
            var readings = _laser.GetReadings();
            var raw = _laser.ComputeRawPlanePose(readings);
            var corrected = _laser.ApplyTiltReference(raw);

            double[]? joints = null, tcp = null;
            try
            {
                joints = await _cobot.Rpc.GetActualJointPosAsync(ct: ct);
                tcp = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("[WD 진단] 코봇 자세를 읽지 못함 — 레이저 값만 기록: {Msg}", ex.Message);
            }

            _logger.LogInformation("{Line}", LaserWorkingDistanceSetting.Diagnostics(
                phase, wall, context.InspectionDirection, wd, wdSource, readings, raw, corrected, joints, tcp, depthAxis));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("[WD 진단] 기록 실패({Phase}): {Msg}", phase, ex.Message);
        }
    }

    /// <summary>
    /// 복귀 기준점(②의 용접선 점 S, 없으면 최초 접근점 A)을 지나는 보정 후 광축 직선 위로, 현재 면 평행 평면 안에서
    /// 복귀한다(목표 = P + n·dot(C−P, n)). 현재 광축 거리·자세는 유지한다. 기준점이 없으면 실패한다.
    /// </summary>
    /// <summary>컨트롤러 '목표 자세 도달 불가' 반환값 — 지령을 받지 않고 거부한다(팔은 움직이지 않음).</summary>
    internal const int UnreachableRc = 112;

    /// <summary>depth 센터 평행이동 끝에서 같은 방향으로 더 남아 있어야 할 여유 [mm] — 뒤이은 Peak·Bead 센터링 몫
    /// (실기 비드 오프셋 50~60mm).</summary>
    internal const double ShiftHeadroomMm = 100.0;

    /// <summary>여유 자리에서 팔꿈치(|J3|)가 이보다 펴지면 여유 없음으로 본다 [도] — 다 편 팔은 조금만 더 가도 rc=112.</summary>
    internal const double ShiftHeadroomMinElbowDeg = 15.0;

    /// <summary>
    /// 이동(<paramref name="move"/>, 툴 오프셋) 끝에서 depth 센터 평행이동 방향(<paramref name="shift"/>)으로 <see cref="ShiftHeadroomMm"/>
    /// 더 간 자리가 같은 팔 가지로 닿는지. 닿으면 null, 아니면 사유. 움직이지 않는다.
    /// </summary>
    private async Task<string?> ShiftHeadroomBlockerAsync(SequenceContext context, double[] cur, double[] move, double[] shift, CancellationToken ct)
    {
        var n = Math.Sqrt(shift[0] * shift[0] + shift[1] * shift[1] + shift[2] * shift[2]);
        if (n < 1.0) return null;
        var ext = new double[6];
        for (var i = 0; i < 3; i++) ext[i] = move[i] + shift[i] / n * ShiftHeadroomMm;
        var pose = FrameMath.FromFrame(ext, cur);
        var curJ = await _cobot.Rpc.GetActualJointPosAsync(ct: ct);
        double[] j;
        try { j = await _cobot.Rpc.GetInverseKinNearestAsync(pose, curJ, context.Tool, 0, ct); }
        catch (InvalidOperationException) { return $"{ShiftHeadroomMm:0}mm 더 간 자리 도달 불가"; }
        if (Math.Abs(j[2]) < ShiftHeadroomMinElbowDeg) return $"{ShiftHeadroomMm:0}mm 더 간 자리에서 팔이 거의 펴짐(J3 {j[2]:0.0}°)";
        if (CobotInspectionMoveStep.IsWristFlip(curJ, j) || FairinoRpcClient.IsElbowFlip(curJ, j))
            return $"{ShiftHeadroomMm:0}mm 더 간 자리가 다른 팔 가지";
        return null;
    }

    private async Task<(bool Ok, string Note)> ReturnLateralAsync(SequenceContext context, ToolAxisDir depthAxis, CancellationToken ct)
    {
        double[]? reference;
        string refSource;
        if (_key == BundlePoint2Key)
        {
            // 점2 는 점2 자리로 돌아간다 — ② 용접선 시작점(점1 쪽)으로 가면 안 된다.
            // 평탄면 탐색을 하지 않았으면(자리 기록 없음) 툴은 아직 점2 자리에 있으므로 옆으로 움직일 것이 없다.
            if (!context.Bag.TryGetValue(BundleTeach.Point2ReturnPoseKey, out var p2) || p2 is not double[] { Length: 6 } point2)
                return (true, "");
            (reference, refSource) = (point2, "묶음 점2 위치");
        }
        else
            (reference, refSource) = InspectionAlignmentAnchor.GetReturnReference(context);
        if (reference is null)
            return (false, "최초 접근 앵커 없음 — 검사위치 이동 또는 평탄면 정렬 단계를 먼저 실행하세요.");

        var cur = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
        var offset = InspectionAlignmentAnchor.ReturnOffset(reference, cur, depthAxis);
        double dx = offset[0], dy = offset[1], dz = offset[2];

        // 바로 뒤 ④⁺⁺ depth 센터 평행이동이 이번 실행에서 돌면 그 이동을 여기에 합쳐 한 번에 간다 — 둘 다 자세를 유지한
        // 툴 평행이동이라 합이 같다. 감속·정지·재가속과 안정화 대기 한 번(약 4~5s)이 빠진다. 한계 검사는 횡복귀분에만 한다.
        double[]? shift = null;
        if (_key != BundlePoint2Key
            && context.PlannedStepKeys?.Contains(DepthCamCenterShiftStep.StepKey) == true)
        {
            var (s, _, _, _, err) = await DepthCamCenterShiftStep.ComputeShiftAsync(_param, _logger);
            if (err is null) shift = s;   // 오류면 합치지 않는다 — ④⁺⁺ 가 같은 사유로 실패를 보고한다
        }

        var returnNeeded = !(Math.Abs(dx) < SkipReturnMm && Math.Abs(dy) < SkipReturnMm && Math.Abs(dz) < SkipReturnMm);
        if (!returnNeeded && shift is null)
            return (true, "");

        double? rawLimit = null;
        try { rawLimit = await _param.GetDoubleAsync(MaxReturnKey); }
        catch { /* DB 미준비 — 기본값 */ }
        var maxReturnMm = ResolveMaxReturnMm(rawLimit);
        if (Math.Abs(dx) > maxReturnMm || Math.Abs(dy) > maxReturnMm || Math.Abs(dz) > maxReturnMm)
            return (false,
                $"검사 준비 위치 횡복귀량 (X{dx:+0.0;-0.0}, Y{dy:+0.0;-0.0}, Z{dz:+0.0;-0.0})mm 가 한계 ±{maxReturnMm:0}mm 초과 — " +
                $"앵커 포즈/자세를 확인하세요('{MaxReturnKey}').");

        if (!returnNeeded) { dx = dy = dz = 0; offset = new double[6]; }
        var move = (double[])offset.Clone();
        var shiftNote = "";
        if (shift is not null)
        {
            for (var i = 0; i < 3; i++) move[i] += shift[i];
            shiftNote = $" + depth 센터 평행이동(툴 X{shift[0]:+0.0;-0.0}/Y{shift[1]:+0.0;-0.0}mm) 합침";
        }

        _logger.LogInformation(
            "[레이저 WD 거리 조정] {Ref} 정면 횡복귀: 툴 X{Dx:+0.0;-0.0} / Y{Dy:+0.0;-0.0} / Z{Dz:+0.0;-0.0} mm (광축 {Axis}·자세 유지){Shift}",
            refSource, dx, dy, dz, depthAxis, shiftNote);

        // 가로 정렬로 depth 센터 평행이동이 위·아래(~200mm)로 가면, 이동 자체는 닿아도 그 끝에서 Peak·Bead 센터링이 같은 쪽으로
        // 더 가야 할 때 팔이 다 펴져 막힌다(실기 2026-12-01 03:18 SM L2-R01C05-2: WD 이동 TCP z 1638 성공 → Bead1 +59mm rc=112).
        // 그래서 정렬된 상태면 움직이기 전에 그 방향으로 여유가 있는지 보고, 없으면 정렬을 되돌려 이동을 옆(용접선 방향)으로 돌린다.
        async Task<bool> UnlevelAndRecomputeAsync(string reason)
        {
            if (await CobotInspectionMoveStep.UnlevelSeamAsync(_cobot, context, depthAxis, _logger, ct) is { } why)
            {
                _logger.LogWarning("[레이저 WD 거리 조정] {Reason} — 가로 정렬 되돌림도 불가: {Why}", reason, why);
                return false;
            }
            cur = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
            offset = InspectionAlignmentAnchor.ReturnOffset(reference, cur, depthAxis);
            (dx, dy, dz) = (offset[0], offset[1], offset[2]);
            if (!returnNeeded) { dx = dy = dz = 0; offset = new double[6]; }
            move = (double[])offset.Clone();
            for (var i = 0; i < 3; i++) move[i] += shift![i];
            shiftNote += $" — {reason}: 가로 정렬을 되돌리고(세로 진행축) 이동";
            _logger.LogInformation(
                "[레이저 WD 거리 조정] {Reason} — 가로 정렬 되돌린 뒤 횡복귀: 툴 X{Dx:+0.0;-0.0} / Y{Dy:+0.0;-0.0} / Z{Dz:+0.0;-0.0} mm + depth 센터 평행이동",
                reason, dx, dy, dz);
            return true;
        }

        if (shift is not null && context.SeamLeveledInImage
            && await ShiftHeadroomBlockerAsync(context, cur, move, shift, ct) is { } tight)
            await UnlevelAndRecomputeAsync($"depth 센터 평행이동 방향 여유 부족({tight})");

        var rc = await _cobot.Rpc.MoveByToolOffsetAsync(cur, user: 0, move,
            tool: context.Tool, vel: context.Velocity, ct: ct);
        if (rc == UnreachableRc && shift is not null && context.SeamLeveledInImage
            && await UnlevelAndRecomputeAsync("가로 정렬로는 횡복귀 도달 불가"))
            rc = await _cobot.Rpc.MoveByToolOffsetAsync(cur, user: 0, move,
                tool: context.Tool, vel: context.Velocity, ct: ct);
        if (rc != 0)
            return (false, $"검사 준비 위치 횡복귀 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");

        // depth 센터 이동을 합쳤으면 ④⁺⁺ 의 안정화(500ms)와 같게 기다린다 — 다음은 depth 영상으로 Peak 를 찾는다.
        await Task.Delay(shift is null ? 300 : 500, ct);
        if (shift is not null)
        {
            context.Bag[DepthCamCenterShiftStep.MergedShiftBagKey] = new DepthCamCenterShiftStep.MergedShift(shift, DateTime.UtcNow);
            context.Bag[SeamCorridor.CameraShiftBaseBagKey] = SeamCorridor.ShiftInBase(cur, shift);
        }

        return (true, $" {refSource} 정면 횡복귀(툴 X{dx:+0.0;-0.0}/Y{dy:+0.0;-0.0}/Z{dz:+0.0;-0.0}mm){shiftNote}.");
    }

    /// <summary>
    /// 이동 명령 뒤 TCP 가 <paramref name="anchor"/> 에서 <paramref name="expectedMm"/> 만큼 옮겨지고 멈출 때까지 기다린다.
    /// 한도 안에 도착하지 않으면 경고만 남긴다(측정·진단은 그대로 이어서 한다).
    /// </summary>
    private async Task WaitArrivedAsync(double[] anchor, double expectedMm, int tool, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double[]? prev = null;
        var lastMoved = double.NaN;
        while (sw.ElapsedMilliseconds < ArriveTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var cur = await _cobot.Rpc.GetTcpPoseInBaseAsync(tool, ct);
            lastMoved = Dist3(cur, anchor);
            if (IsArrived(lastMoved, expectedMm, prev is null ? double.PositiveInfinity : Dist3(cur, prev)))
            {
                _logger.LogInformation("[레이저 WD 거리 조정] 이동 도착 확인: {Moved:0.##}mm (지령 {Exp:0.##}mm, {Ms}ms)",
                    lastMoved, expectedMm, sw.ElapsedMilliseconds);
                return;
            }
            prev = cur;
            await Task.Delay(ArrivePollMs, ct);
        }
        _logger.LogWarning("[레이저 WD 거리 조정] 이동 도착 확인 시간 초과({Ms}ms) — 이동 {Moved:0.##}mm / 지령 {Exp:0.##}mm. 그대로 측정합니다.",
            ArriveTimeoutMs, lastMoved, expectedMm);
    }

    /// <summary>도착 판정 — 옮겨진 거리가 지령과 ±<see cref="ArriveToleranceMm"/> 안이고, 직전 폴링 대비 거의 멈췄으면 true.</summary>
    internal static bool IsArrived(double movedMm, double expectedMm, double stepMm)
        => Math.Abs(movedMm - expectedMm) <= ArriveToleranceMm && stepMm < ArriveStillMm;

    private static double Dist3(double[] a, double[] b)
        => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2]));

    /// <summary>
    /// 안정 윈도우에서 튄 채널을 뺀 샘플이 있었으면 로그 문구, 없으면 null.
    /// 예: "CH2 단독 튐(+12.3mm, CH 301.2/313.5/301.4mm)으로 제외 — 3샘플 중 3개, CH1·CH3 평균 거리 사용".
    /// </summary>
    internal static string? DescribeExcluded(IEnumerable<(int Ch, double Dev, double[] Raw)> window)
    {
        var all = window.ToList();
        var hits = all.Where(e => e.Ch >= 0).ToList();
        if (hits.Count == 0) return null;
        var last = hits[^1];
        var others = string.Join("·", Enumerable.Range(0, 3).Where(i => i != last.Ch).Select(i => $"CH{i + 1}"));
        var raw = last.Raw.Length >= 3 ? $", CH {last.Raw[0]:0.##}/{last.Raw[1]:0.##}/{last.Raw[2]:0.##}mm" : "";
        var chs = string.Join(",", hits.Select(e => e.Ch + 1).Distinct().Select(c => $"CH{c}"));
        return $"{chs} 단독 튐({last.Dev:+0.#;-0.#}mm{raw})으로 제외 — {all.Count}샘플 중 {hits.Count}개, {others} 평균 거리 사용";
    }

    /// <summary>
    /// 안정 판정 뒤 <paramref name="averageSec"/> 동안 더 재서 평균을 돌려준다(<see cref="LaserWdStability"/> 구간 평균).
    /// 0 이하이거나 유효 샘플이 너무 적으면 <paramref name="quickZ"/>(판정 순간값)를 그대로 쓴다.
    /// </summary>
    private async Task<double> AverageAfterSettleAsync(double quickZ, double averageSec, CancellationToken ct)
    {
        if (averageSec <= 0) return quickZ;
        var vals = new List<double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < averageSec)
        {
            ct.ThrowIfCancellationRequested();
            var (p, _, _, _) = _laser.GetWorkingDistancePose();
            if (p.Valid) vals.Add(p.Z);
            await Task.Delay(PollMs, ct);
        }
        if (vals.Count < LaserWdStability.AverageMinSamples)
        {
            _logger.LogWarning("[레이저 WD 거리 조정] 구간 평균 유효 샘플 {N}개 < {Min} — 판정 순간값 z={Z:0.##}mm 사용",
                vals.Count, LaserWdStability.AverageMinSamples, quickZ);
            return quickZ;
        }
        var mean = vals.Average();
        _logger.LogInformation(
            "[레이저 WD 거리 조정] 구간 평균: z={Z:0.##}mm ({Sec:0.#}s {N}샘플, 폭 {Band:0.##}mm, 판정 순간값 {Q:0.##}mm 와 {D:+0.##;-0.##}mm)",
            mean, averageSec, vals.Count, vals.Max() - vals.Min(), quickZ, mean - quickZ);
        return mean;
    }

    /// <summary>
    /// 레이저 3점 평면 pose 의 Z 가 <b>안정될 때까지</b> 폴링해 안정 윈도우 평균(mm)을 반환한다.
    /// 최근 <see cref="LaserWdStability.StableWindow"/>개 연속 유효 샘플의 폭이 설정 폭(<see cref="LaserWdStability.BandKey"/>,
    /// 기본 0.3mm) 미만이면 안정. 무효 샘플이 나오면 윈도우를 리셋하고 계속 폴링, 대기 한도(<see cref="LaserWdStability.TimeoutKey"/>,
    /// 기본 8s) 초과 시 null. 모션 잔여(rc=0 이후에도 이동 중)와 센서 내부 평균화 필터의 수렴 지연을 모두 흡수한다.
    /// 진동으로 폭이 좁아지지 않으면 <see cref="LaserWdStability.TryVibrationFallback"/> 로 최근 구간 중앙값을 쓴다.
    /// </summary>
    private async Task<(double? Z, string? Note)> SampleStableZAsync(CancellationToken ct)
    {
        var cfg = await LaserWdStability.LoadAsync(_param);
        var stableWindow = LaserWdStability.StableWindow;
        var window = new Queue<double>(stableWindow);
        var excluded = new Queue<(int Ch, double Dev, double[] Raw)>(stableWindow);
        var history = new List<(double T, double Z)>();   // 연속 유효 샘플(폴백용)
        var fallbackAfterMs = Math.Min(LaserWdStability.FallbackAfterMs, cfg.TimeoutMs);
        string? lastNote = null, lastFallbackWhy = null;
        double? lastZ = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var samples = 0;

        while (sw.ElapsedMilliseconds < cfg.TimeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            // 한 채널만 튀면 그 채널을 빼고 두 채널 평균 거리를 쓴다(LaserWdOutlierFilter).
            var (p, badCh, dev, raw) = _laser.GetWorkingDistancePose();
            samples++;
            if (p.Valid)
            {
                lastZ = p.Z;
                window.Enqueue(p.Z);
                excluded.Enqueue((badCh, dev, raw));
                history.Add((sw.Elapsed.TotalSeconds, p.Z));
                if (window.Count > stableWindow) { window.Dequeue(); excluded.Dequeue(); }

                if (window.Count == stableWindow && window.Max() - window.Min() < cfg.BandMm)
                {
                    var z = window.Average();
                    _logger.LogInformation(
                        "[레이저 WD 거리 조정] 측정 안정화 완료: z={Z:0.##}mm (폭 {Band:0.###}mm, {Elapsed}ms, 샘플 {N}개)",
                        z, window.Max() - window.Min(), sw.ElapsedMilliseconds, samples);
                    var note = DescribeExcluded(excluded);
                    if (note is not null)
                        _logger.LogWarning("[레이저 WD 거리 조정] {Note}", note);
                    return (await AverageAfterSettleAsync(z, cfg.AverageSec, ct), null);
                }

                // 진동 폴백 — 기본 판정이 한동안 안 되면, 흔들리기만 하고 흐르지 않는 구간의 중앙값을 쓴다.
                if (cfg.VibrationFallback && sw.ElapsedMilliseconds >= fallbackAfterMs)
                {
                    var (fz, why) = LaserWdStability.TryVibrationFallback(history, cfg.FallbackMaxAmplitudeMm);
                    if (fz is { } zf)
                    {
                        _logger.LogWarning(
                            "[레이저 WD 거리 조정] 진동으로 {Band}mm 폭 안정화가 안 돼 최근 구간 중앙값 사용: z={Z:0.##}mm ({Why}, {Elapsed}ms, 샘플 {N}개)",
                            cfg.BandMm, zf, why, sw.ElapsedMilliseconds, samples);
                        return (await AverageAfterSettleAsync(zf, cfg.AverageSec, ct), null);
                    }
                    lastFallbackWhy = why;
                }
            }
            else
            {
                lastNote = p.Note;
                window.Clear();   // 무효 구간을 사이에 둔 샘플끼리 안정 판정하지 않는다.
                excluded.Clear();
                history.Clear();
            }

            await Task.Delay(PollMs, ct);
        }

        return (null, lastZ is null
            ? $"유효 측정 없음 ({lastNote ?? "원인 미상"})"
            : $"{cfg.TimeoutMs / 1000.0:0.#}s 내 안정화되지 않음 (마지막 z={lastZ:0.##}mm" +
              (lastFallbackWhy is null ? "" : $", 진동 폴백 불가: {lastFallbackWhy}") + ") — " +
              "로봇이 계속 움직이거나 센서 평균화 설정이 과도한지 확인하세요.");
    }
}
