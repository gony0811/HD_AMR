using HD.AMR.App.Communication;
using HD.AMR.App.Models;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service.Sequence.Steps;

/// <summary>
/// ⑦⁺/⑪⁺ Bead 센터링 — ⑦⑪이 잰 비드 위치오차 d(진행축과 수직 = cross 축, mm)만큼
/// cross 툴축(진행축이 영상 가로면 ImageY, 세로면 ImageX 매핑)으로 <b>1회</b> 이동해
/// 비드 라인을 depth 영상 중심에 맞춘 뒤, <b>검증까지 끝나면</b> 검사 카메라 설치 오프셋
/// (<see cref="WeldSequenceSupport.InspectCamOffsetXKey"/>)만큼 2D 개루프 시프트해 타깃을
/// 검사 카메라 아래로 옮긴다. 시프트를 센터링 수식에 합성하면 오프셋이 클 때 타깃이 depth 시야를
/// 벗어나 재측정 검증이 불가능하므로, ④의 레이저 중심 시프트와 동일하게 "검증 후 시프트"로 분리한다.
/// 시프트 상태는 <see cref="WeldSequenceSupport.InspectShiftedBagKey"/> 로 ⑧에 전달되어 역보정된다.
///
/// ⑫ 각도 산출과의 정합(비대칭 정책의 이유):
///   - <b>peakId=1</b>: 이동 후(시프트 전) 재측정해 M1 을 잔차(≈0)로 갱신한다. 센터링 이동으로 FOV
///     기준선이 d1 만큼 옮겨지므로, 갱신하지 않으면 ⑫의 (d2−d1)/pitch 에서 d1 이 이중 반영된다.
///     단 ⑦에서 사람이 비드선을 그었으면 재측정(팝업 재등장)하지 않고 그 선을 이동량만큼 영상에서 옮겨
///     잔차(d1 − 이동량)로 M1 을 갱신한다 — 이 경우 이동 방향 검증은 생략된다.
///   - <b>peakId=2</b>: 이동만 하고 재측정하지 않는다. CapturePeak 재측정은 M2 를 잔차≈0 으로 덮고
///     각도를 자동 재계산해 θ≈0 으로 오염시키기 때문 — ⑫(order 1200)는 이동 전 저장된 M2 를 쓴다.
///   - 검사캠 시프트는 측정이 모두 끝난 뒤(⑦⁺는 재측정 후, ⑧이 역보정) 수행되므로 각도에 개입하지 않는다.
/// </summary>
public class BeadCenteringStep : ISequenceStep
{
    private readonly int _peakId;
    private readonly WeldTrackingService _weld;
    private readonly CameraService _camera;
    private readonly CobotService _cobot;
    private readonly ParameterService _param;
    private readonly BeadManualAssist _manual;
    private readonly ILogger<BeadCenteringStep> _logger;

    /// <summary>1회 이동 클램프(mm) — 조그 후 Peak 진행축 보정에만 적용. 비드 cross 센터링은 비드를 찾았으면 한계 없이 이동(2026-11-26).</summary>
    private const double MaxCenteringMoveMm = 100.0;

    /// <summary>이 값 미만이면 이동을 생략한다(mm).</summary>
    private const double SkipMoveMm = 0.5;

    /// <summary>모션 후 안정화 대기(ms).</summary>
    private const int SettleMs = 500;

    /// <summary>센터링 후 남아도 되는 cross 축 잔차(mm). 넘어도 검사는 계속하고 경고만 남긴다 — 잔차가 그대로 점1/점2 의
    /// cross 오차가 되어 작업물 X축이 돌아갈 수 있으므로(예: 30mm/360mm ≈ 4.8°) 로그·결과 메시지로 알린다.</summary>
    public const string ResidualMaxKey = "Sequence.Bead.CenterResidualMaxMm";
    public const double DefaultResidualMaxMm = 10.0;

    /// <summary>
    /// 센터링 후 잔차가 점 보정 상한(<see cref="WObjPointStep.MaxResidualCorrectionMm"/>)을 넘으면 실패시킬지. 미설정 = 켬.
    /// 이 잔차는 점 기록에서 보정되지 않아 그대로 작업물 X축 회전이 된다(65mm/400mm ≈ 9°) — 기울어진 좌표계로
    /// 순회하지 않도록 그 용접선을 실패로 끝낸다. false 면 종전대로 경고만 남기고 진행.
    /// </summary>
    public const string FailOnLargeResidualKey = "Sequence.Bead.FailOnLargeResidual";

    /// <summary>점 보정으로 흡수할 수 없는 잔차인가 — |잔차| &gt; 점 보정 상한.</summary>
    internal static bool IsUncorrectableResidual(double residualMm)
        => !double.IsFinite(residualMm) || Math.Abs(residualMm) > WObjPointStep.MaxResidualCorrectionMm;

    /// <summary>
    /// 이동 뒤 재측정이 기대 잔차(이동 전 d − 이동량)와 이만큼 넘게 다르면 첫 검출을 오검출로 본다 [mm].
    /// 실기(2026-11-22 18:28 R02C05 점2): d=−113.8 → −100 이동 → 기대 −13.8 인데 재측정 +80.9 — 첫 검출이 옆 선이었다.
    /// 종전엔 보정만 건너뛰고 진행해 점2 가 비드에서 81mm 벗어나 기록됐고 작업물 X축이 3.6° 돌아갔다.
    /// </summary>
    public const double MismatchMaxMm = 30.0;

    /// <summary>재측정을 믿고 그 값으로 다시 센터링해야 하는가 — 기대 잔차와 어긋나거나 점 보정으로 흡수할 수 없는 잔차.</summary>
    internal static bool NeedsRecenter(double dMm, double movedMm, double residualMm)
        => IsUncorrectableResidual(residualMm) || Math.Abs(residualMm - (dMm - movedMm)) > MismatchMaxMm;

    /// <summary>
    /// 이격이 커진 재측정이 축 부호 반대(재측정 ≈ 이동 전 d + 이동량)도, 정상 이동(≈ d − 이동량)도 아닌가 —
    /// 둘 다와 <see cref="MismatchMaxMm"/> 넘게 다르면 재측정이 다른 선을 잡은 오검출로 본다.
    /// </summary>
    internal static bool IsRemeasureMisdetection(double dMm, double movedMm, double residualMm)
        => double.IsFinite(residualMm)
           && Math.Abs(residualMm - (dMm + movedMm)) > MismatchMaxMm
           && Math.Abs(residualMm - (dMm - movedMm)) > MismatchMaxMm;

    /// <summary>재측정 오검출 이미지 저장 폴더 — %LOCALAPPDATA%\HD.AMR\logs\bead-misdetect.</summary>
    internal static string MisdetectionDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HD.AMR", "logs", "bead-misdetect");

    /// <summary>파일 이름에 못 쓰는 문자를 '_' 로.</summary>
    internal static string SafeFileToken(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "manual";
        var bad = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>이동 전 측정·재측정 오버레이를 저장한다. 실패해도 시퀀스는 계속(결과 문자열만 반환).</summary>
    private async Task<string> SaveMisdetectionImagesAsync(SequenceContext context, PeakMeasurement first, PeakMeasurement remeasure)
    {
        try
        {
            Directory.CreateDirectory(MisdetectionDir);
            var stem = Path.Combine(MisdetectionDir,
                $"{DateTime.Now:yyyyMMdd-HHmmss}_{SafeFileToken(context.AcsJobRef)}_P{_peakId}");
            var saved = new List<string>();
            if (first.OverlayJpeg is { Length: > 0 } a)
            {
                await File.WriteAllBytesAsync(stem + "_1-before.jpg", a);
                saved.Add(Path.GetFileName(stem + "_1-before.jpg"));
            }
            if (remeasure.OverlayJpeg is { Length: > 0 } b)
            {
                await File.WriteAllBytesAsync(stem + "_2-remeasure.jpg", b);
                saved.Add(Path.GetFileName(stem + "_2-remeasure.jpg"));
            }
            return saved.Count == 0 ? "오버레이 없음 — 저장 생략" : $"{MisdetectionDir} → {string.Join(", ", saved)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bead{Id} 재측정 오검출 이미지 저장 실패 — 진행은 계속", _peakId);
            return $"저장 실패: {ex.Message}";
        }
    }

    private static string MismatchText(double dMm, double movedMm, double residualMm)
        => $"재측정 {residualMm:+0.0;-0.0}mm 가 기대 잔차 {dMm - movedMm:+0.0;-0.0}mm(이동 전 {dMm:+0.0;-0.0} − 이동 {movedMm:+0.0;-0.0})" +
           (Math.Abs(residualMm - (dMm - movedMm)) > MismatchMaxMm ? $"와 ±{MismatchMaxMm:0}mm 넘게 다름 — 첫 검출 오검출 의심" : " 이지만 점 보정 상한 밖");

    /// <summary>1회 이동 한계로 자른 뒤 남을 잔차 [mm](부호 유지).</summary>
    internal static double ResidualAfterClamp(double dMm)
        => dMm - Math.Clamp(dMm, -MaxCenteringMoveMm, MaxCenteringMoveMm);

    /// <summary>
    /// 수동 입력을 팝업 조그 뒤에 한 경우의 진행축 보정 이동량 [mm] — Peak 가 센터에서 <paramref name="toleranceMm"/>
    /// (⑥ Peak 센터링 허용 잔차)보다 더 벗어나 있으면 그만큼(1회 이동 한계로 자름), 아니면 0.
    /// </summary>
    internal static double ProgressCorrectionMm(double? peakOffsetMm, double toleranceMm)
        => peakOffsetMm is { } o && double.IsFinite(o) && Math.Abs(o) > Math.Max(0, toleranceMm)
            ? Math.Clamp(o, -MaxCenteringMoveMm, MaxCenteringMoveMm)
            : 0.0;

    /// <param name="peakId">1 또는 2. DI 에서 <c>ActivatorUtilities.CreateInstance</c> 로 주입되므로 첫 인자여야 한다.</param>
    public BeadCenteringStep(
        int peakId,
        WeldTrackingService weld,
        CameraService camera,
        CobotService cobot,
        ParameterService param,
        BeadManualAssist manual,
        ILogger<BeadCenteringStep> logger)
    {
        _peakId = peakId;
        _weld = weld;
        _camera = camera;
        _cobot = cobot;
        _param = param;
        _manual = manual;
        _logger = logger;
    }

    public string Key => $"bead{_peakId}Center";
    public string DisplayName => $"Bead{_peakId} 센터링";
    public int DefaultOrder => _peakId == 1 ? 750 : 1150;

    public StepValidation Validate(SequenceContext context)
    {
        // 재측정(peakId=1)에만 검출기가 필요하다.
        var common = WeldSequenceSupport.ValidateCommon(_cobot, _camera, _weld, requireDetector: _peakId == 1);
        if (!common.IsValid) return common;

        if (!context.Bag.ContainsKey(WeldSequenceSupport.BeadDMmBagKey(_peakId)))
            return StepValidation.Fail(
                $"Bead{_peakId} 측정값 없음 — 'Bead{_peakId} 찾기' 단계를 먼저 실행하세요.");

        return StepValidation.Ok();
    }

    public Task<StepResult> ExecuteAsync(SequenceContext context, CancellationToken ct)
        => BundleTeach.RunWithPoint2FallbackAsync(_peakId, context, _cobot, _param, _logger, ct, RunAsync);

    private async Task<StepResult> RunAsync(SequenceContext context, CancellationToken ct)
    {
        if (context.Bag[WeldSequenceSupport.BeadDMmBagKey(_peakId)] is not double initialDMm)
            return StepResult.Fail($"Bead{_peakId} 측정값을 읽을 수 없습니다 — 앞 단계를 다시 실행하세요.");

        // 이미 검사캠 시프트가 적용된 자리에서 다시 돌면 시프트·센터링 이동이 이중으로 들어가고(⑦⁺는 앵커도 시프트된
        // 포즈로 덮인다) 점1/점2 가 어긋난다 — 세미오토 재실행을 막는다.
        // 검사캠 시프트는 이제 이동 없이 계산만 하지만, 센터링 이동은 여전히 실제로 했으므로 같은 d 로 다시 돌면 이중 이동이다.
        if ((context.Bag.TryGetValue(WeldSequenceSupport.InspectShiftedBagKey, out var shiftedFlag) && shiftedFlag is true)
            || (context.Bag.TryGetValue(WeldSequenceSupport.BeadCenteredBagKey, out var centeredFlag) && centeredFlag is true))
            return StepResult.Fail(
                $"Bead 센터링이 이미 적용된 상태입니다 — Bead{_peakId} 센터링을 다시 실행하면 이동이 이중으로 들어갑니다. " +
                "'상태 초기화' 후 시퀀스를 처음부터(또는 Peak/Bead 찾기부터) 다시 실행하세요.");

        // 이전 실행의 잔차 보정·검사캠 시프트가 이번 점 기록에 섞이지 않게 먼저 지운다.
        context.Bag.Remove(WObjPointStep.PointCrossCorrectionBagKey(_peakId));
        context.Bag.Remove(WObjPointStep.PointInspectShiftBagKey(_peakId));

        var (progressAxis, _) = await WeldSequenceSupport.ApplyProgressAxisAsync(_weld, context, _cobot, _param, ct);
        var axisKey = WeldSequenceSupport.CrossToolAxisKey(progressAxis);
        var (toolAxis, axisFromParam) = await WeldSequenceSupport.GetCrossToolAxisAsync(_param, progressAxis);

        // ④와 동일 규약: d = 타깃 − 센터(양수 = cross 축 + 방향)를 부호 반전 없이 그대로 싣는다.
        // 검사캠 오프셋은 여기 합성하지 않는다 — depth 시야 중심에서 검증을 끝낸 뒤 별도 시프트.
        var moveMm = initialDMm;

        // ⑦/⑪ 수동 입력을 조그 뒤에 했으면 그 자리의 Peak 진행축 이격도 함께 맞춘다(⑥ 은 조그 전 자리에서 끝났다).
        var peakOffKey = WeldSequenceSupport.BeadPeakOffsetMmBagKey(_peakId);
        var peakOffsetMm = context.Bag.TryGetValue(peakOffKey, out var pov) && pov is double pod ? pod : (double?)null;
        context.Bag.Remove(peakOffKey);   // 다시 실행해도 이중으로 움직이지 않게
        var progressMm = ProgressCorrectionMm(peakOffsetMm,
            await _param.GetDoubleAsync(PeakCenteringStep.ResidualMaxKey) ?? PeakCenteringStep.DefaultResidualMaxMm);
        var progressNote = "";
        if (progressMm != 0)
        {
            progressNote = $" 조그 후 Peak 진행축 보정 {progressMm:+0.0;-0.0}mm" +
                           (Math.Abs(progressMm - peakOffsetMm!.Value) > 1e-6
                               ? $"(이격 {peakOffsetMm.Value:+0.0;-0.0}mm 를 한계 ±{MaxCenteringMoveMm:0}mm 로 자름)."
                               : ".");
        }

        if (Math.Abs(moveMm) < SkipMoveMm && progressMm == 0)
        {
            // 이동하지 않았으므로 측정 d 가 곧 잔차다.
            var skipCorr = RecordPointCorrection(context, toolAxis, initialDMm, "센터링 생략 — 측정 d");
            var (shiftOk, shiftNote) = await ShiftToInspectCamAsync(context, ct);
            return shiftOk
                ? StepResult.Ok($"Bead{_peakId} 이미 센터 근방 (d={initialDMm:+0.0;-0.0}mm) — 이동 생략.{shiftNote}{skipCorr}")
                : StepResult.Fail(shiftNote);
        }

        var residualMax = await _param.GetDoubleAsync(ResidualMaxKey) ?? DefaultResidualMaxMm;
        var failOnLarge = await _param.GetBoolAsync(FailOnLargeResidualKey) ?? true;
        string? residualWarn = null;

        // 비드를 찾았으면 cross 축은 1회 이동 한계 없이 측정 d 만큼 그대로 간다 — 한계로 자르면 남는 잔차가
        // 점 보정 상한을 넘어 움직이지도 못하고 중단됐다(2026-11-26 d=−148.4mm, 한계 100mm → 잔차 −48.4mm 로 실패).
        // 1회 이동 한계는 조그 후 Peak 진행축 보정에만 쓴다.
        var crossMove = moveMm;
        if (Math.Abs(moveMm) > MaxCenteringMoveMm)
            _logger.LogWarning(
                "Bead{Id} 센터링 이동량 {Raw:0.0}mm 가 1회 이동 한계 ±{Max:0}mm 를 넘지만 비드를 찾았으므로 한계 없이 이동.",
                _peakId, moveMm, MaxCenteringMoveMm);
        if (!axisFromParam)
            _logger.LogWarning(
                "'{Key}' 매핑 파라미터 없음/범위 밖 — 기본값 사용. 카메라 페이지에서 매핑을 설정·저장하세요.",
                axisKey);

        var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
        var offset = new double[6];
        FlatSurfaceCenteringService.ApplyAxis(offset, toolAxis, crossMove);
        if (progressMm != 0)
        {
            var (progToolAxis, _) = await WeldSequenceSupport.GetProgressToolAxisAsync(_param, progressAxis);
            FlatSurfaceCenteringService.ApplyAxis(offset, progToolAxis, progressMm);
            _logger.LogInformation(
                "Bead{Id} 센터링: 조그 후 Peak 진행축 보정 — 툴{Axis} {Off:+0.0;-0.0}mm (Peak 이격 {Meas:+0.0;-0.0}mm)",
                _peakId, FlatSurfaceCenteringService.AxisName(progToolAxis), progressMm, peakOffsetMm);
        }

        _logger.LogInformation(
            "Bead{Id} 센터링: 진행축={Prog}, cross 툴{Axis} {Off:+0.0;-0.0}mm (측정 d={Meas:+0.0;-0.0}mm)",
            _peakId, progressAxis, FlatSurfaceCenteringService.AxisName(toolAxis), crossMove, initialDMm);

        if ((await SeamCorridor.ResolveAsync(context, _param))?.CheckToolOffset(anchor, offset, $"Bead{_peakId} 센터링") is { } beadOut)
            return StepResult.Fail(beadOut + " — 움직이지 않습니다.");

        var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
            tool: context.Tool, vel: context.Velocity, ct: ct);
        if (rc != 0)
            return StepResult.Fail($"비드 센터링 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");

        await Task.Delay(SettleMs, ct);

        if (_peakId != 1)
        {
            // ⑫ 각도 정합을 위해 M2 는 갱신하지 않는다. 작업물 좌표계 점2 잔차 보정용으로만 슬롯을 건드리지 않고 재측정한다.
            var (corr2, fail2, recentered2) = await MeasurePoint2ResidualAsync(context, toolAxis, initialDMm, crossMove, failOnLarge, ct);
            if (fail2 is not null)
                return StepResult.Fail(fail2);
            if (recentered2) residualWarn = null;   // 클램프 잔차 경고는 첫 검출 기준이라 더는 맞지 않는다
            var (ok2, note2) = await ShiftToInspectCamAsync(context, ct);
            return ok2
                ? StepResult.Ok(
                    $"Bead2 센터링 완료 — 툴{FlatSurfaceCenteringService.AxisName(toolAxis)} {crossMove:+0.0;-0.0}mm 이동 " +
                    $"(각도 산출 정합을 위해 M2 는 갱신하지 않음).{progressNote}{corr2}{note2}{ResidualNote(residualWarn)}")
                : StepResult.Fail(note2);
        }

        // ── peakId=1, ⑦에서 사람이 비드선을 그은 경우: 재측정 팝업을 다시 띄우지 않는다 ──
        // 같은 자리·같은 표면이라 자동 재검출도 실패할 가능성이 커 팝업이 연달아 뜬다. 대신 그은 선을
        // 센터링 이동량만큼 영상에서 옮겨 잔차를 계산한다(잔차 = d1 − 이동량). 이동 방향 검증(이격 증가 판정)은
        // 생략되므로 cross 축 매핑이 현장에서 검증돼 있어야 한다.
        if (IsManualMeasurement(_weld.M1, _weld.DMm, initialDMm))
        {
            var shifted = await _weld.ShiftMeasurementByMoveAsync(_peakId, crossMove, ct);
            if (shifted is not null)
            {
                var residualManual = _weld.DMm(shifted);
                if (residualMax > 0 && Math.Abs(residualManual) > residualMax)
                    residualWarn = $"잔차 {residualManual:+0.0;-0.0}mm 가 허용 ±{residualMax:0.#}mm 초과 — 그대로 진행";
                context.Bag[WeldSequenceSupport.BeadDMmBagKey(_peakId)] = residualManual;
                var corrM = RecordPointCorrection(context, toolAxis, residualManual, "수동 비드선 이동 반영 잔차");
                _logger.LogInformation(
                    "Bead{Id} 센터링: 수동 비드선 기준 — 재측정 생략, 잔차 d={Res:+0.0;-0.0}mm ({Px:+0.0;-0.0}px, 이동 전 {D1:+0.0;-0.0}mm)",
                    _peakId, residualManual, shifted.DPixel, initialDMm);

                var (shiftOkM, shiftNoteM) = await ShiftToInspectCamAsync(context, ct);
                if (!shiftOkM)
                    return StepResult.Fail(shiftNoteM);
                return StepResult.Ok(
                    $"Bead{_peakId} 센터링 완료 — {crossMove:+0.0;-0.0}mm 이동, 수동 비드선을 이동량만큼 옮겨 " +
                    $"잔차 d={residualManual:+0.0;-0.0}mm (이동 전 {initialDMm:+0.0;-0.0}mm), M1 갱신(재측정 생략).{progressNote}{corrM}{shiftNoteM}{ResidualNote(residualWarn)}");
            }
            _logger.LogWarning("Bead{Id} 센터링: 수동 측정 이동 반영 불가(측정/스케일 없음) — 재측정으로 진행", _peakId);
        }

        // ── peakId=1: 재측정으로 M1 을 잔차로 갱신 (⑫ 정합) + 매핑 검증 ──
        // 재측정이 M1 을 덮으므로 이동 전 측정을 보관한다 — 재측정 오검출이면 이것을 이동량만큼 옮겨 쓴다.
        var firstMeasurement = _peakId == 1 ? _weld.M1 : _weld.M2;
        var (peakRoi, _) =await WeldSequenceSupport.GetPeakRoiAsync(_param, _camera);
        var (beadRoi, _) = await WeldSequenceSupport.GetBeadRoiAsync(_param, _camera);
        if (peakRoi is null || beadRoi is null)
            return StepResult.Fail("재측정용 ROI 를 만들 수 없습니다.");

        await WeldSequenceSupport.ApplyDlModelAsync(_param, _weld);   // 저장된 DL 모델 선택 적용
        if (WeldSequenceSupport.MissingModel(_weld) is { } noModel)
            return StepResult.Fail($"Bead{_peakId} 재측정 중단 — {noModel}");
        var (m2, detect2) = await _weld.CapturePeakAsync(_peakId, peakRoi, beadRoi, ct);
        string? autoFail = detect2 is null || !detect2.Success || m2 is null
            ? $"이동 후 Bead{_peakId} 재검출 실패 — '{axisKey}' 매핑" +
              $"(현재 툴{FlatSurfaceCenteringService.AxisName(toolAxis)}) 또는 ROI 를 확인하세요." +
              (detect2 is null ? "" : $" ({detect2.Message})")
            // ⑦과 같은 게이트 — 직선피팅 실패(중앙값 폴백) d 로 방향 검증·M1 갱신을 하면 잘못 통과/실패한다.
            : !detect2.LineFitOk
                ? $"이동 후 Bead{_peakId} 직선피팅 실패(중앙값 폴백) — 잔차를 신뢰할 수 없습니다. coverage={detect2.Confidence:P0}"
                : null;

        // 재측정도 비드 찾기와 같은 수동 입력 조건을 따른다(수동으로 찾은 뒤 재검출만 실패해 멈추지 않게).
        var assist = await _manual.RunAsync(_peakId, $"{DisplayName}(재측정)", m2, detect2, autoFail is null, autoFail,
            peakRoi, beadRoi, context, ct);
        if (assist.Kind == BeadAssistKind.Manual) m2 = assist.Measurement;
        else if (!assist.UseAutoPath || autoFail is not null)
            return StepResult.Fail((autoFail ?? $"이동 후 Bead{_peakId} 재측정 실패") + assist.Note);
        if (m2 is null)
            return StepResult.Fail($"이동 후 Bead{_peakId} 재측정 결과가 없습니다.{assist.Note}");

        var residualMm = _weld.DMm(m2);

        // 재측정 팝업에서 조그로 자리를 옮긴 뒤 수동 입력했으면 그 값은 "이동 전 d 와 비교할 잔차"가 아니라 조그한 지금
        // 자리에서 잰 새 측정이다 — 이격 증가 판정을 하지 않고 그 자리에서 다시 센터링한다(⑦ 수동+조그와 같은 처리).
        // 실기 2026-11-29 15:17: d=+15.0 → +15.0 이동 → 재검출 0건 → 조그(cross 순 +200mm) 후 수동 −61.3mm 로 "이격 증가" 실패.
        if (IsManualAfterJog(assist))
            return await RecenterAfterJogAsync(context, toolAxis, progressAxis, assist, m2, initialDMm, crossMove,
                residualMm, residualMax, failOnLarge, progressNote, ct);

        // 이격이 커졌어도 축 부호가 반대일 때의 모양(재측정 ≈ 이동 전 d + 이동량, 같은 부호 약 2배)이 아니면 재측정 오검출로 본다 —
        // 로그·이미지를 남기고 재측정값을 버린 채 이동 전 측정을 이동량만큼 옮겨(잔차 = d − 이동량) 정상 진행한다.
        // 실기 2026-11-29 10:32 SM L3-R02C10-4: d=+41.1 → +41.1 이동 → 재측정 −111.5(옆 선) 로 "축 부호" 실패.
        // 같은 설정으로 앞뒤 job(+43~52 → 잔차 +1~4)은 정상이었다.
        if (Math.Abs(residualMm) >= Math.Abs(initialDMm) && assist.Kind != BeadAssistKind.Manual
            && IsRemeasureMisdetection(initialDMm, crossMove, residualMm) && firstMeasurement is not null)
        {
            var expected = initialDMm - crossMove;
            var why = $"재측정 {residualMm:+0.0;-0.0}mm 가 기대 잔차 {expected:+0.0;-0.0}mm·축 부호 반대 시 " +
                      $"{initialDMm + crossMove:+0.0;-0.0}mm 어느 쪽과도 ±{MismatchMaxMm:0}mm 넘게 다름 — 재측정 오검출로 보고 무시";
            var saved = await SaveMisdetectionImagesAsync(context, firstMeasurement, m2);
            _logger.LogWarning(
                "Bead{Id} 센터링: {Why} (이동 전 d={D:+0.0;-0.0}mm, 이동 {Mv:+0.0;-0.0}mm, 재측정 coverage={Cov:P0}). 이미지: {Saved}",
                _peakId, why, initialDMm, crossMove, detect2?.Confidence ?? 0, saved);
            var shiftedFirst = await _weld.ShiftMeasurementByMoveAsync(_peakId, crossMove, ct, firstMeasurement);
            var residualKept = shiftedFirst is not null ? _weld.DMm(shiftedFirst) : expected;
            context.Bag[WeldSequenceSupport.BeadDMmBagKey(_peakId)] = residualKept;
            var corrMis = RecordPointCorrection(context, toolAxis, residualKept, "재측정 오검출 — 이동량 기준 잔차");
            var (shiftOkMis, shiftNoteMis) = await ShiftToInspectCamAsync(context, ct);
            if (!shiftOkMis)
                return StepResult.Fail(shiftNoteMis);
            return StepResult.Ok(
                $"Bead{_peakId} 센터링 완료 — {crossMove:+0.0;-0.0}mm 이동. ⚠ {why} — 이동 전 측정을 이동량만큼 옮겨 " +
                $"잔차 d={residualKept:+0.0;-0.0}mm 로 진행 (이미지 {saved}).{progressNote}{corrMis}{shiftNoteMis}");
        }

        if (Math.Abs(residualMm) >= Math.Abs(initialDMm))
            return StepResult.Fail(
                $"비드 이격이 증가했습니다 (d={initialDMm:+0.0;-0.0} → {residualMm:+0.0;-0.0}mm) — " +
                $"'{axisKey}' 를 현재 툴{FlatSurfaceCenteringService.AxisName(toolAxis)} 의 " +
                "반대 부호 축으로 설정해 보세요 (카메라 페이지).");

        // 재측정이 기대와 크게 어긋나면(첫 검출 오검출) 재측정값으로 한 번 더 센터링하고 다시 확인한다.
        // 수동 입력은 작업자가 확정한 선이라 그대로 쓴다.
        var recenterNote = "";
        if (failOnLarge && assist.Kind != BeadAssistKind.Manual && NeedsRecenter(initialDMm, crossMove, residualMm))
        {
            var why = MismatchText(initialDMm, crossMove, residualMm);
            _logger.LogWarning("Bead1 센터링: {Why} → 재측정값으로 다시 센터링 {Mv:+0.0;-0.0}mm", why, residualMm);
            if (await MoveCrossAsync(context, toolAxis, residualMm, ct) is { } moveErr)
                return StepResult.Fail(moveErr);
            var (m3, detect3) = await _weld.CapturePeakAsync(_peakId, peakRoi, beadRoi, ct);
            if (m3 is null || detect3 is not { Success: true } || !detect3.LineFitOk)
                return StepResult.Fail($"Bead1 센터링: {why} — 다시 센터링한 뒤 재검출 실패" +
                                       (detect3 is null ? "" : $"({detect3.Message})") + " — 작업물 좌표계를 믿을 수 없어 중단");
            var residual3 = _weld.DMm(m3);
            if (NeedsRecenter(residualMm, residualMm, residual3))
                return StepResult.Fail($"Bead1 센터링: {why} — 다시 센터링한 뒤에도 잔차 {residual3:+0.0;-0.0}mm 로 맞지 않아 중단 " +
                                       "(검출이 흔들림 — 비드 위치·조명·ROI 를 확인하세요)");
            _logger.LogInformation("Bead1 센터링: 재센터링 {Mv:+0.0;-0.0}mm 뒤 잔차 {Res:+0.0;-0.0}mm", residualMm, residual3);
            recenterNote = $" ⚠ {why} → 재측정값으로 다시 센터링 {residualMm:+0.0;-0.0}mm, 잔차 {residual3:+0.0;-0.0}mm.";
            crossMove += residualMm;
            residualMm = residual3;
            residualWarn = null;
        }

        if (residualMax > 0 && Math.Abs(residualMm) > residualMax)
            residualWarn = $"잔차 {residualMm:+0.0;-0.0}mm 가 허용 ±{residualMax:0.#}mm 초과 — 그대로 진행";

        if (failOnLarge && IsUncorrectableResidual(residualMm))
            return StepResult.Fail(
                $"Bead{_peakId} 센터링 후 잔차 {residualMm:+0.0;-0.0}mm 가 점 보정 상한 ±{WObjPointStep.MaxResidualCorrectionMm:0}mm 를 넘습니다 " +
                $"(이동 전 {initialDMm:+0.0;-0.0}mm) — 작업물 좌표계가 기울어지므로 중단.{assist.Note}");

        context.Bag[WeldSequenceSupport.BeadDMmBagKey(_peakId)] = residualMm;
        var corr1 = RecordPointCorrection(context, toolAxis, residualMm, "재측정 잔차");

        // 측정·검증이 모두 끝났으므로 검사캠 아래로 시프트한다.
        var (shiftedOk, shiftedNote) = await ShiftToInspectCamAsync(context, ct);
        if (!shiftedOk)
            return StepResult.Fail(shiftedNote);

        return StepResult.Ok(
            $"Bead{_peakId} 센터링 완료 — {crossMove:+0.0;-0.0}mm 이동, " +
            $"잔차 d={residualMm:+0.0;-0.0}mm (이동 전 {initialDMm:+0.0;-0.0}mm), M1 갱신.{recenterNote}{progressNote}{corr1}{assist.Note}{shiftedNote}{ResidualNote(residualWarn)}");
    }

    /// <summary>재측정 팝업에서 조그로 자리를 옮긴 뒤 수동 입력한 결과인가 — 이동 전 측정과 비교할 수 없다.</summary>
    internal static bool IsManualAfterJog(BeadAssistOutcome assist)
        => assist is { Kind: BeadAssistKind.Manual, Jogs: > 0 };

    /// <summary>
    /// 조그 뒤 수동 재측정 <paramref name="m"/> 을 새 측정으로 보고 그 자리에서 cross 축 d 만큼(비드를 찾았으므로 한계 없이),
    /// 진행축은 Peak 이격만큼(1회 이동 한계로 자름) 다시 맞춘다. 재검출은 하지 않고 수동 선을 이동량만큼 옮겨 잔차를 낸다.
    /// </summary>
    private async Task<StepResult> RecenterAfterJogAsync(SequenceContext context, ToolAxisDir crossAxis,
        WeldProgressAxis progressAxis, BeadAssistOutcome assist, PeakMeasurement m, double initialDMm, double firstMove,
        double jogDMm, double residualMax, bool failOnLarge, string progressNote, CancellationToken ct)
    {
        var progressMm = ProgressCorrectionMm(assist.PeakOffsetMm,
            await _param.GetDoubleAsync(PeakCenteringStep.ResidualMaxKey) ?? PeakCenteringStep.DefaultResidualMaxMm);
        var crossMv = Math.Abs(jogDMm) < SkipMoveMm ? 0.0 : jogDMm;
        _logger.LogInformation(
            "Bead{Id} 센터링: 조그 {Jogs}회 후 수동 재측정 d={D:+0.0;-0.0}mm 를 새 측정으로 보고 다시 센터링 — cross {Cross:+0.0;-0.0}mm, " +
            "진행축 {Prog:+0.0;-0.0}mm (Peak 이격 {Off}mm, 이동 전 d={D0:+0.0;-0.0}mm·첫 이동 {Mv:+0.0;-0.0}mm 와는 비교 안 함)",
            _peakId, assist.Jogs, jogDMm, crossMv, progressMm,
            assist.PeakOffsetMm is { } o ? o.ToString("+0.0;-0.0") : "?", initialDMm, firstMove);

        if (crossMv != 0 || progressMm != 0)
        {
            var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
            var offset = new double[6];
            FlatSurfaceCenteringService.ApplyAxis(offset, crossAxis, crossMv);
            if (progressMm != 0)
            {
                var (progToolAxis, _) = await WeldSequenceSupport.GetProgressToolAxisAsync(_param, progressAxis);
                FlatSurfaceCenteringService.ApplyAxis(offset, progToolAxis, progressMm);
            }
            if ((await SeamCorridor.ResolveAsync(context, _param))?.CheckToolOffset(anchor, offset, $"Bead{_peakId} 재센터링") is { } jogOut)
                return StepResult.Fail(jogOut + $" — 움직이지 않습니다.{assist.Note}");
            var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
                tool: context.Tool, vel: context.Velocity, ct: ct);
            if (rc != 0)
                return StepResult.Fail($"Bead{_peakId} 조그 후 재센터링 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.{assist.Note}");
            await Task.Delay(SettleMs, ct);
        }

        // 수동 선을 cross 이동량만큼 옮겨 잔차를 낸다(진행축 이동은 cross d 에 영향 없음). 옮길 수 없으면 이동 뒤 d 를 0 으로 본다.
        var shifted = await _weld.ShiftMeasurementByMoveAsync(_peakId, crossMv, ct, m);
        var residual = shifted is not null ? _weld.DMm(shifted) : jogDMm - crossMv;

        if (failOnLarge && IsUncorrectableResidual(residual))
            return StepResult.Fail(
                $"Bead{_peakId} 조그 후 재센터링 잔차 {residual:+0.0;-0.0}mm 가 점 보정 상한 ±{WObjPointStep.MaxResidualCorrectionMm:0}mm 를 넘습니다 " +
                $"— 작업물 좌표계가 기울어지므로 중단.{assist.Note}");
        string? warn = residualMax > 0 && Math.Abs(residual) > residualMax
            ? $"잔차 {residual:+0.0;-0.0}mm 가 허용 ±{residualMax:0.#}mm 초과 — 그대로 진행"
            : null;

        context.Bag[WeldSequenceSupport.BeadDMmBagKey(_peakId)] = residual;
        var corr = RecordPointCorrection(context, crossAxis, residual, "조그 후 수동 재측정 잔차");
        var (shiftOk, shiftNote) = await ShiftToInspectCamAsync(context, ct);
        if (!shiftOk)
            return StepResult.Fail(shiftNote);

        var progNote = progressMm != 0 ? $", 진행축 {progressMm:+0.0;-0.0}mm" : "";
        return StepResult.Ok(
            $"Bead{_peakId} 센터링 완료 — {firstMove:+0.0;-0.0}mm 이동 후 재검출 실패, 조그 {assist.Jogs}회 뒤 수동 재측정 " +
            $"d={jogDMm:+0.0;-0.0}mm 로 다시 센터링(cross {crossMv:+0.0;-0.0}mm{progNote}), 잔차 d={residual:+0.0;-0.0}mm, M1 갱신." +
            $"{progressNote}{corr}{assist.Note}{shiftNote}{ResidualNote(warn)}");
    }

    /// <summary>cross 툴축으로 <paramref name="mm"/> 이동 후 안정화 대기. 실패면 사유.</summary>
    private async Task<string?> MoveCrossAsync(SequenceContext context, ToolAxisDir axis, double mm, CancellationToken ct)
    {
        var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
        var offset = new double[6];
        FlatSurfaceCenteringService.ApplyAxis(offset, axis, mm);
        var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
            tool: context.Tool, vel: context.Velocity, ct: ct);
        if (rc != 0)
            return $"Bead{_peakId} 재센터링 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.";
        await Task.Delay(SettleMs, ct);
        return null;
    }

    /// <summary>
    /// 남은 cross 잔차를 작업물 좌표계 점(⑦⁺→점1, ⑪⁺→점2) 보정 오프셋으로 Bag 에 남긴다 — <see cref="WObjPointStep"/> 이
    /// 기록 포즈에 더한다. 보정 상한을 넘으면 남기지 않고 경고. 결과 메시지에 덧붙일 문구를 돌려준다.
    /// </summary>
    private string RecordPointCorrection(SequenceContext context, ToolAxisDir crossAxis, double residualMm, string source)
    {
        var offset = WObjPointStep.CrossCorrectionOffset(crossAxis, residualMm);
        if (offset is null)
        {
            _logger.LogWarning(
                "Bead{Id} 센터링: 잔차 {Res:+0.0;-0.0}mm ({Src}) 가 보정 상한 ±{Max:0}mm 밖 — 작업물 좌표계 점 잔차 보정 안 함",
                _peakId, residualMm, source, WObjPointStep.MaxResidualCorrectionMm);
            return $" ⚠ 잔차 {residualMm:+0.0;-0.0}mm 가 보정 상한 ±{WObjPointStep.MaxResidualCorrectionMm:0}mm 밖 — 점{_peakId} 보정 안 함.";
        }
        context.Bag[WObjPointStep.PointCrossCorrectionBagKey(_peakId)] = offset;
        _logger.LogInformation(
            "Bead{Id} 센터링: 작업물 좌표계 점 잔차 보정 {Res:+0.0;-0.0}mm ({Src}) → 툴{Axis}",
            _peakId, residualMm, source, FlatSurfaceCenteringService.AxisName(crossAxis));
        return $" 점{_peakId} 잔차 보정 {residualMm:+0.0;-0.0}mm({source}).";
    }

    /// <summary>
    /// ⑪⁺ 이동 후 Bead2 를 M2 를 바꾸지 않고 재측정해 점2 잔차 보정을 남긴다. 검출기 없음·검출 실패·직선피팅 실패면
    /// 보정 없이(종전과 같게) 진행하고 경고만 남긴다 — 점2 는 종전에도 검증 없이 기록됐으므로 실패시키지 않는다.
    /// 단 재측정이 기대 잔차와 크게 어긋나면(<see cref="NeedsRecenter"/>) 첫 검출을 오검출로 보고 재측정값으로 한 번 더
    /// 센터링해 다시 잰다 — 그래도 맞지 않으면 실패(묶음이면 단독 교시로 되돌림). M2 는 계속 건드리지 않는다.
    /// </summary>
    private async Task<(string Note, string? Fail, bool Recentered)> MeasurePoint2ResidualAsync(
        SequenceContext context, ToolAxisDir crossAxis, double initialDMm, double movedMm, bool failOnLarge, CancellationToken ct)
    {
        if (await _param.GetBoolAsync(WObjPointStep.ResidualCorrectionKey) == false)
            return ("", null, false);

        (string, string?, bool) Skip(string why)
        {
            _logger.LogWarning("Bead2 센터링: 점2 잔차 재측정 생략 — {Why} (점2 는 센터링 위치 그대로 기록)", why);
            return ($" ⚠ 점2 잔차 재측정 생략({why}).", null, false);
        }

        try
        {
            var (peakRoi, _) = await WeldSequenceSupport.GetPeakRoiAsync(_param, _camera);
            var (beadRoi, _) = await WeldSequenceSupport.GetBeadRoiAsync(_param, _camera);
            if (peakRoi is null || beadRoi is null) return Skip("ROI 없음");
            await WeldSequenceSupport.ApplyDlModelAsync(_param, _weld);
            if (WeldSequenceSupport.MissingModel(_weld) is { } noModel) return Skip(noModel);

            var (m, detect) = await _weld.MeasureWithoutStoringAsync(_peakId, peakRoi, beadRoi, ct);
            if (m is null || detect is not { Success: true })
                return Skip($"재검출 실패{(detect is null ? "" : $": {detect.Message}")}");
            if (!detect.LineFitOk)
                return Skip($"직선피팅 실패(coverage={detect.Confidence:P0})");

            var residual = _weld.DMm(m);
            _logger.LogInformation(
                "Bead2 센터링: 점2 잔차 재측정 d={Res:+0.0;-0.0}mm (이동 전 {D:+0.0;-0.0}mm, 이동 {Mv:+0.0;-0.0}mm, M2·각도 미변경)",
                residual, initialDMm, movedMm);
            if (Math.Abs(movedMm) >= 2.0 && Math.Abs(residual) >= Math.Abs(initialDMm))
            {
                var saved = _weld.M2 is { } before ? await SaveMisdetectionImagesAsync(context, before, m) : "이동 전 측정 없음";
                return Skip($"재측정 d={residual:+0.0;-0.0}mm 가 이동 전 {initialDMm:+0.0;-0.0}mm 보다 큼 — 오검출 의심, 이미지 {saved}");
            }
            if (!failOnLarge || !NeedsRecenter(initialDMm, movedMm, residual))
                return (RecordPointCorrection(context, crossAxis, residual, "점2 재측정 잔차"), null, false);

            // 재측정이 기대와 어긋남 — 재측정값으로 다시 센터링하고 한 번 더 잰다.
            var why = MismatchText(initialDMm, movedMm, residual);
            _logger.LogWarning("Bead2 센터링: {Why} → 재측정값으로 다시 센터링 {Mv:+0.0;-0.0}mm", why, residual);
            if (await MoveCrossAsync(context, crossAxis, residual, ct) is { } moveErr)
                return ("", moveErr, false);

            var (m3, detect3) = await _weld.MeasureWithoutStoringAsync(_peakId, peakRoi, beadRoi, ct);
            if (m3 is null || detect3 is not { Success: true } || !detect3.LineFitOk)
                return ("", $"Bead2 센터링: {why} — 다시 센터링한 뒤 재검출 실패" +
                            (detect3 is null ? "" : $"({detect3.Message})") + " — 점2 를 믿을 수 없어 중단", false);
            var residual3 = _weld.DMm(m3);
            if (NeedsRecenter(residual, residual, residual3))
                return ("", $"Bead2 센터링: {why} — 다시 센터링한 뒤에도 잔차 {residual3:+0.0;-0.0}mm 로 맞지 않아 중단 " +
                            "(검출이 흔들림 — 비드 위치·조명·ROI 를 확인하세요)", false);
            _logger.LogInformation("Bead2 센터링: 재센터링 {Mv:+0.0;-0.0}mm 뒤 점2 잔차 {Res:+0.0;-0.0}mm", residual, residual3);
            return ($" ⚠ {why} → 재측정값으로 다시 센터링 {residual:+0.0;-0.0}mm, 잔차 {residual3:+0.0;-0.0}mm." +
                    RecordPointCorrection(context, crossAxis, residual3, "재센터링 뒤 점2 재측정 잔차"), null, true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bead2 센터링: 점2 잔차 재측정 오류");
            return Skip($"오류: {ex.Message}");
        }
    }

    /// <summary>잔차 경고가 있으면 로그를 남기고 결과 메시지에 덧붙일 문구를 돌려준다.</summary>
    private string ResidualNote(string? warn)
    {
        if (warn is null) return "";
        _logger.LogWarning("Bead{Id} 센터링: {Warn} — 작업물 X축이 그만큼 돌아갈 수 있습니다.", _peakId, warn);
        return $" ⚠ {warn}";
    }

    /// <summary>
    /// ⑦이 사람이 그은 비드선으로 측정했는지. 측정 슬롯이 이번 ⑦ 결과(<paramref name="initialDMm"/>)와 일치할 때만
    /// 참 — 다른 실행에서 남은 슬롯을 잘못 쓰지 않게 한다.
    /// </summary>
    internal static bool IsManualMeasurement(PeakMeasurement? m, Func<PeakMeasurement, double> toMm, double initialDMm)
        => m is { Manual: true } && Math.Abs(toMm(m) - initialDMm) < 0.05;

    /// <summary>
    /// 검사 카메라 설치 오프셋 시프트를 <b>실제로 움직이지 않고 계산만</b> 한다(2026-11-29) — 카메라가 영상 (−X, −Y)
    /// 방향으로 움직였을 때의 툴 오프셋을 <see cref="WObjPointStep.PointInspectShiftBagKey"/> 로 넘기면, 바로 뒤의 점 기록
    /// (⑦⁺→점1, ⑪⁺→점2)이 현재 포즈 ∘ 오프셋(= 예전에 실제로 시프트한 뒤 읽던 포즈)을 기록한다. 이동·안정화 시간이 빠지고
    /// 로봇은 depth 센터링 자리에 그대로 남는다. 그래서 <see cref="WeldSequenceSupport.InspectShiftedBagKey"/>(⑧ 역보정)는
    /// 세우지 않고, 재실행 가드만 <see cref="WeldSequenceSupport.BeadCenteredBagKey"/> 로 남긴다. 오프셋이 0 이면 아무것도 안 한다.
    /// peakId=1 이면 센터링 완료 지점을 앵커로 저장한다 — ⑧이 이 포즈 기준으로 pitch 이동한다.
    /// 성공만 돌려주지만 종전 호출부(실패 분기)와 맞추려고 (Ok, Note) 형태를 유지한다.
    /// </summary>
    private async Task<(bool Ok, string Note)> ShiftToInspectCamAsync(SequenceContext context, CancellationToken ct)
    {
        if (_peakId == 1)
            context.Bag[WeldSequenceSupport.Bead1CenteredPoseBagKey] =
                await _cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);

        var (offX, offY) = await WeldSequenceSupport.GetInspectCamOffsetAsync(_param);
        if (Math.Abs(offX) < SkipMoveMm && Math.Abs(offY) < SkipMoveMm)
            return (true, "");

        // 재실행 가드 — 종전 InspectShiftedBagKey 와 같은 조건(오프셋이 있을 때)·같은 수명(⑧ 피치 이동이 지움).
        context.Bag[WeldSequenceSupport.BeadCenteredBagKey] = true;

        var (axX, _) = await WeldSequenceSupport.GetImageXAxisAsync(_param);
        var (axY, _) = await WeldSequenceSupport.GetImageYAxisAsync(_param);
        var offset = WeldSequenceSupport.ImageShiftToToolOffset(axX, axY, -offX, -offY);
        context.Bag[WObjPointStep.PointInspectShiftBagKey(_peakId)] = offset;

        _logger.LogInformation(
            "[Bead{Id} 센터링] 검사캠 시프트(계산만, 이동 안 함): 영상 ({X:+0.0;-0.0}, {Y:+0.0;-0.0})mm 역방향 → 툴 오프셋 [{Ox:0.#}, {Oy:0.#}, {Oz:0.#}] — 점{Id} 기록에 반영",
            _peakId, offX, offY, offset[0], offset[1], offset[2], _peakId);

        return (true, $" 검사캠 시프트는 이동 없이 점{_peakId} 기록에 반영(영상 {offX:+0.0;-0.0}/{offY:+0.0;-0.0}mm).");
    }
}
