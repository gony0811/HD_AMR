using HD.AMR.App.Communication;
using HD.AMR.App.Service.Inspection;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service.Sequence.Steps;

/// <summary>
/// 연속 TASK 묶음의 점2 교시. 리더만 Bag 에 켜지고, 실패하면 풀고 현행 1피치 단독 교시로 돌아간다.
/// </summary>
public static class BundleTeach
{
    public const string ActiveKey = "bundle.active";
    public const string DissolvedKey = "bundle.dissolved";
    public const string BundleIdKey = "bundle.id";
    public const string FirstStartKey = "bundle.firstStartW";
    public const string FirstEndKey = "bundle.firstEndW";
    public const string Point2Key = "bundle.point2W";
    public const string Point2WdKey = "bundle.point2Wd";

    /// <summary>
    /// 묶음 점2 평탄면 센터링을 시작한 자리의 TCP 포즈(double[6], BASE) — 점2 WD 조정 뒤 돌아갈 자리.
    /// 점2 WD 가 ④⁺ 와 같은 기준(② 용접선 시작점 S)으로 복귀하면 점1 쪽으로 수백 mm 를 되돌아가려다 한계(±300mm)에
    /// 걸려 묶음이 항상 풀린다(실기 2026-11-12 T L4-R10C09: 횡복귀량 X+793mm).
    /// </summary>
    public const string Point2ReturnPoseKey = "bundle.point2ReturnPose";

    /// <summary>점2 추정에 쓴 피치 횟수(int)와 도면 피치(double, mm) — 묶음 리더의 Peak2 이동이 남긴다.</summary>
    public const string PitchCountKey = "bundle.pitchCount";
    public const string DrawingPitchKey = "bundle.drawingPitchMm";

    /// <summary>
    /// 실측 피치 배율(double) = (점1→점2 실측 거리 ÷ 피치 횟수) ÷ 도면 피치. 리더가 좌표계를 잡을 때 계산하고
    /// 팔로워에게 좌표계와 함께 넘긴다. 팔로워 원점 이동량(도면 진행 × 배율)과 LINE 티칭 경유점 X(× 배율)에 쓴다.
    /// <para>실기 2026-11-28 PU L4-R02C22: 도면 254.6mm × 5 = 1273mm 인데 실측 1262.5mm(252.5mm/피치) — 도면 피치로
    /// 옮기면 팔로워 원점이 마루에서 job 마다 ~2mm 씩 밀려 5번째에 +5.8mm, 티칭 끝 마루도 +2mm 넘어갔다.
    /// 오늘 PU/SU 묶음 모두 1262~1265mm 로 같은 경향.</para>
    /// </summary>
    public const string PitchScaleKey = "bundle.pitchScale";

    /// <summary>실측 피치 배율 허용 범위(±) — 넘으면 마루를 잘못 잡은 것으로 보고 도면 피치를 쓴다.</summary>
    public const double MaxPitchScaleDeviation = 0.02;

    /// <summary>
    /// 실측 피치 배율을 계산한다. 입력이 비정상이거나 1 에서 <see cref="MaxPitchScaleDeviation"/> 넘게 벗어나면 Scale=null 과 사유.
    /// </summary>
    public static (double? Scale, double MeasuredPitchMm, string? Reason) ComputePitchScale(
        double spanMm, int pitchCount, double drawingPitchMm)
    {
        if (pitchCount <= 0 || !(drawingPitchMm > 0) || !double.IsFinite(spanMm) || !(spanMm > 0))
            return (null, 0, $"입력 없음(간격 {spanMm:0.0}mm, 피치 {drawingPitchMm:0.#}mm × {pitchCount}회)");
        var measured = spanMm / pitchCount;
        var scale = measured / drawingPitchMm;
        if (Math.Abs(scale - 1) > MaxPitchScaleDeviation)
            return (null, measured, $"실측 피치 {measured:0.0}mm 가 도면 {drawingPitchMm:0.#}mm 와 {(scale - 1) * 100:+0.0;-0.0}% 차이 " +
                                    $"(허용 ±{MaxPitchScaleDeviation * 100:0}%) — 마루를 잘못 잡은 것으로 보고 도면 피치 사용");
        return (scale, measured, null);
    }

    /// <summary>Bag 의 실측 피치 배율 — 없으면 null.</summary>
    public static double? PitchScaleOf(SequenceContext context)
        => context.Bag.TryGetValue(PitchScaleKey, out var v) && v is double s && double.IsFinite(s) && s > 0 ? s : null;

    public static bool IsActive(SequenceContext context)
        => context.Bag.TryGetValue(ActiveKey, out var v) && v is true
           && !(context.Bag.TryGetValue(DissolvedKey, out var d) && d is true);

    /// <summary>아직 묶음이 살아 있으면 풀고 true. 이미 풀렸거나 묶음이 아니면 false.</summary>
    public static bool TryMarkDissolved(SequenceContext context)
    {
        if (!IsActive(context)) return false;
        context.Bag[DissolvedKey] = true;
        return true;
    }

    public static void Activate(SequenceContext context, BundleAssignment assignment)
    {
        context.Bag[ActiveKey] = true;
        context.Bag[DissolvedKey] = false;
        context.Bag[BundleIdKey] = assignment.BundleId ?? "";
        context.Bag[FirstStartKey] = assignment.FirstStartW!;
        context.Bag[FirstEndKey] = assignment.FirstEndW!;
        context.Bag[Point2Key] = assignment.Point2W!;
        context.Bag.Remove(Point2WdKey);
        context.Bag.Remove(Point2ReturnPoseKey);
    }

    /// <summary>비드1 위치로 돌아가 피치 1회(단독 점2)만 이동한다.</summary>
    public static async Task<StepResult> RepositionToSoloAsync(
        CobotService cobot, ParameterService param, ILogger logger, SequenceContext context, CancellationToken ct)
    {
        if (TaskStartPose(context) is not { } start)
            return StepResult.Fail("단독 교시 복귀 실패 — 비드1 센터링 자세가 없습니다.");

        logger.LogWarning("묶음 점2를 풀고 비드1에서 피치 1회 단독 교시로 돌아갑니다.");
        var rc = await cobot.Rpc.MoveLAsync(start, tool: context.Tool, user: 0,
            vel: context.Velocity, acc: 100, ovl: 100, blendR: -1, ct: ct);
        if (rc != 0)
            return StepResult.Fail($"단독 교시 복귀 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");

        var pitchDir = await WeldSequenceSupport.GetSignAsync(param, WeldSequenceSupport.PitchDirKey);
        // 방금 비드1에 도착했으므로 다음 피치는 현재 자세에서 1회.
        return await MoveOnePitchAsync(cobot, param, logger, context, pitchDir, fromBead1: false, ct);
    }

    public static async Task<StepResult> RunWithPoint2FallbackAsync(
        int peakId, SequenceContext context, CobotService cobot, ParameterService param, ILogger logger,
        CancellationToken ct, Func<SequenceContext, CancellationToken, Task<StepResult>> run)
    {
        var result = await run(context, ct);
        if (peakId != 2 || result.Success || !TryMarkDissolved(context))
            return result;

        logger.LogWarning("묶음 점2 교시 실패 — 단독 교시로 되돌립니다: {Msg}", result.Message);
        context.Progress?.Invoke($"⚠ 묶음 점2 실패, 단독 교시(시작점·피치 1회)로 진행: {result.Message}");
        var back = await RepositionToSoloAsync(cobot, param, logger, context, ct);
        if (!back.Success)
            return StepResult.Fail($"{result.Message} / {back.Message}");
        return await run(context, ct);
    }

    /// <summary>
    /// 기존 Peak2 이동 1회. <paramref name="fromBead1"/> 이면 비드1 센터링 자세에서 출발(단독·묶음 첫 스텝).
    /// 아니면 현재 TCP 에서 한 피치(묶음 두 번째 이후). 직선으로 목표 좌표에 점프하지 않는다.
    /// </summary>
    /// <param name="pitchMultiple">한 번에 갈 피치 수(기본 1). 2 이상은 묶음 점2 의 남은 피치를 멈추지 않고 한 번에 간다(⑧ 연속 피치).</param>
    /// <param name="extraOutwardMm">면 바깥(벽에서 멀어지는) 법선 방향으로 함께 옮길 거리 [mm] — 면 평행 이동일 때만 쓸 수 있다.</param>
    public static async Task<StepResult> MoveOnePitchAsync(
        CobotService cobot, ParameterService param, ILogger logger, SequenceContext context,
        int pitchDir, bool fromBead1, CancellationToken ct, int pitchMultiple = 1, double extraOutwardMm = 0)
    {
        var pitchMm = await WeldSequenceSupport.GetPitchMmAsync(param, context);
        if (pitchMm <= 0)
            return StepResult.Fail($"'{WeldSequenceSupport.PitchMmKey}' 파라미터가 0 이하입니다.");
        if (pitchMultiple < 1)
            return StepResult.Fail($"피치 수 {pitchMultiple} 가 1 미만입니다.");

        var moveMm = pitchMm * pitchDir * pitchMultiple;
        var (progressAxis, _) = await WeldSequenceSupport.ResolveProgressAxisAsync(context, cobot, param, ct);
        var (toolAxis, axisFromParam) = await WeldSequenceSupport.GetProgressToolAxisAsync(param, progressAxis);
        if (!axisFromParam)
            logger.LogWarning(
                "'{Key}' 매핑 파라미터 없음/범위 밖 — 기본값 사용. 카메라 페이지에서 매핑을 설정·저장하세요.",
                WeldSequenceSupport.ProgressToolAxisKey(progressAxis));

        var offset = new double[6];
        FlatSurfaceCenteringService.ApplyAxis(offset, toolAxis, moveMm);

        double[] anchor;
        var unshiftNote = "";
        // 검사캠 시프트는 이동 없이 점 기록에만 반영되므로(⑦⁺⑪⁺) 역보정할 것이 없다 — 재실행 가드만 푼다.
        context.Bag.Remove(WeldSequenceSupport.BeadCenteredBagKey);
        if (fromBead1
            && context.Bag.TryGetValue(WeldSequenceSupport.Bead1CenteredPoseBagKey, out var ap)
            && ap is double[] anchorPose && anchorPose.Length == 6)
        {
            anchor = anchorPose;
            context.Bag.Remove(WeldSequenceSupport.InspectShiftedBagKey);
            unshiftNote = ", 앵커 기준(교시 이동 원복)";
        }
        else
        {
            anchor = await cobot.Rpc.GetTcpPoseInBaseAsync(context.Tool, ct);
            if (context.Bag.TryGetValue(WeldSequenceSupport.InspectShiftedBagKey, out var shifted) && shifted is true)
            {
                var (offX, offY) = await WeldSequenceSupport.GetInspectCamOffsetAsync(param);
                var (axX, _) = await WeldSequenceSupport.GetImageXAxisAsync(param);
                var (axY, _) = await WeldSequenceSupport.GetImageYAxisAsync(param);
                FlatSurfaceCenteringService.ApplyAxis(offset, axX, offX);
                FlatSurfaceCenteringService.ApplyAxis(offset, axY, offY);
                context.Bag.Remove(WeldSequenceSupport.InspectShiftedBagKey);
                unshiftNote = $", 검사캠 시프트 역보정(영상 {offX:+0.0;-0.0}/{offY:+0.0;-0.0}mm)";
            }
        }

        // 방향은 용접선이 정한다 — 툴 진행축이 끝점 반대쪽을 향하게 정렬됐으면 이동을 뒤집는다.
        var seamNote = "";
        if (context.Bag.TryGetValue(WeldSequenceSupport.SeamDirBaseBagKey, out var sd) && sd is double[] { Length: 3 } seamDir
            && WeldSequenceSupport.PitchMoveOpposesSeam(
                WeldSequenceSupport.ToolOffsetInBase(anchor, PitchOnly(toolAxis, moveMm)), seamDir, pitchDir))
        {
            // 진행축 성분(moveMm)만 뒤집는다 — 검사캠 시프트 역보정 성분은 방향과 무관하다.
            var flip = new double[6];
            FlatSurfaceCenteringService.ApplyAxis(flip, toolAxis, -2 * moveMm);
            for (var i = 0; i < 3; i++) offset[i] += flip[i];
            moveMm = -moveMm;
            seamNote = ", 용접선 방향에 맞춰 뒤집음";
            logger.LogInformation(
                "피치 이동: 툴 진행축이 용접선 끝점 반대쪽 — 이동을 뒤집습니다 (용접선 BASE 방향 [{X:+0.00;-0.00}, {Y:+0.00;-0.00}, {Z:+0.00;-0.00}])",
                seamDir[0], seamDir[1], seamDir[2]);
        }

        // 용접선 범위 — 피치 이동 목표(툴축 기준; 면 평행 이동도 용접선 방향 성분은 같다)가 용접선 끝을 넘으면 움직이지 않는다.
        var corridor = await SeamCorridor.ResolveAsync(context, param);
        if (corridor?.CheckToolOffset(anchor, offset, "피치 이동") is { } pitchOut)
            return StepResult.Fail(pitchOut + " — 움직이지 않습니다.");

        int rc;
        var wallNote = "";
        double[]? wallOut = null;
        var normalSrc = "";
        if (context.Bag.TryGetValue(WeldSequenceSupport.WallOutNormalBagKey, out var nv) && nv is double[] { Length: 3 } modelOut)
        {
            wallOut = modelOut;
            normalSrc = "도면 법선";
            // 실측 법선(앵커 광축 — 레이저 평탄면 정렬 결과)이 있으면 그쪽을 따른다. 도면 법선은 실제 면과 어긋날 수 있다.
            var (optical, opticalFromParam) = await WeldSequenceSupport.GetDepthAxisAsync(param);
            if (opticalFromParam && WeldSequenceSupport.MeasuredPitchWallOut(anchor, optical, modelOut) is { } measuredOut)
            {
                var dev = CobotInspectionMoveStep.AngleDeg(measuredOut, modelOut);
                wallOut = measuredOut;
                normalSrc = $"실측 법선(광축, 도면과 {dev:0.0}°)";
            }
            else
                logger.LogWarning("피치 이동: 실측 법선 사용 불가(광축 파라미터 없음 또는 도면과 {Max:0}° 초과) — 도면 법선 사용",
                    WeldSequenceSupport.MaxMeasuredPitchNormalDeviationDeg);
        }
        if (wallOut is not null
            && WeldSequenceSupport.ToolOffsetParallelToWall(anchor, offset, wallOut) is { } baseMove)
        {
            if (extraOutwardMm != 0)
            {
                var nLen = Math.Sqrt(wallOut[0] * wallOut[0] + wallOut[1] * wallOut[1] + wallOut[2] * wallOut[2]);
                for (var i = 0; i < 3; i++) baseMove[i] += extraOutwardMm * wallOut[i] / nLen;
                wallNote = $", 면에서 {extraOutwardMm:0.#}mm 물러남";
            }
            logger.LogInformation(
                "피치 이동: 면 평행 BASE 오프셋 [{Dx:+0.0;-0.0}, {Dy:+0.0;-0.0}, {Dz:+0.0;-0.0}]mm ({Src}{Mul}{Out})",
                baseMove[0], baseMove[1], baseMove[2], normalSrc,
                pitchMultiple > 1 ? $", 피치 {pitchMultiple}회 연속" : "",
                extraOutwardMm != 0 ? $", 법선 바깥 {extraOutwardMm:+0.#;-0.#}mm" : "");
            rc = await cobot.Rpc.MoveByOffsetAsync(anchor, user: 0,
                new[] { baseMove[0], baseMove[1], baseMove[2], 0.0, 0.0, 0.0 },
                tool: context.Tool, vel: context.Velocity, ct: ct);
            wallNote = ", 면 거리 유지" + wallNote;
        }
        else if (extraOutwardMm != 0)
            return StepResult.Fail("연속 피치의 면 거리 보정에는 면 법선이 필요합니다 — 이동하지 않습니다.");
        else
        {
            logger.LogWarning("피치 이동: ② 면 법선 없음 — 툴축 그대로 이동");
            rc = await cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
                tool: context.Tool, vel: context.Velocity, ct: ct);
        }
        if (rc != 0)
            return StepResult.Fail($"피치 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");

        await Task.Delay(500, ct);
        return StepResult.Ok(
            $"피치 이동 툴{FlatSurfaceCenteringService.AxisName(toolAxis)} {moveMm:+0.0;-0.0}mm " +
            $"(pitch={pitchMm:0.#}mm{(pitchMultiple > 1 ? $" × {pitchMultiple}" : "")}, dir={pitchDir:+0;-0}, " +
            $"진행축={progressAxis}{unshiftNote}{wallNote}{seamNote}).");
    }

    /// <summary>진행축 성분만 담은 툴 이동량(x,y,z) — 방향 판정에 검사캠 시프트 역보정이 섞이지 않게 한다.</summary>
    private static double[] PitchOnly(ToolAxisDir toolAxis, double moveMm)
    {
        var o = new double[6];
        FlatSurfaceCenteringService.ApplyAxis(o, toolAxis, moveMm);
        return new[] { o[0], o[1], o[2] };
    }

    private static double[]? TaskStartPose(SequenceContext context)
    {
        if (context.Bag.TryGetValue(WeldSequenceSupport.Bead1CenteredPoseBagKey, out var v) && v is double[] { Length: 6 } pose)
            return (double[])pose.Clone();
        return null;
    }
}
