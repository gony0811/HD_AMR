using HD.AMR.App.Communication;
using HD.AMR.App.Service.Motion;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service;

/// <summary>
/// 이미지 축 이동량을 실을 로봇 툴 좌표축(부호 포함). 카메라 장착 방향·툴 정의에 따라 다르므로
/// 코드에서 확정하지 않고 설정으로 지정한다 — 조그 팝업의 툴 프레임 조그로 실측 확인 후 선택.
/// </summary>
public enum ToolAxisDir { PlusX = 0, MinusX = 1, PlusY = 2, MinusY = 3, PlusZ = 4, MinusZ = 5 }

/// <summary>평탄 중심 정렬 옵션. ROI 는 정규화([0,1]) 좌표.</summary>
public sealed class FlatCenterAlignOptions
{
    public required double RoiX { get; init; }
    public required double RoiY { get; init; }
    public required double RoiW { get; init; }
    public required double RoiH { get; init; }

    /// <summary>그리드 한 변 셀 수 (예: 5 → 5×5=25셀).</summary>
    public int GridSize { get; init; } = 5;

    /// <summary>1회 검출당 FindFlattest 샘플 횟수 (뎁스 노이즈 평활화 — 최소 σ 채택).</summary>
    public int SamplesPerDetect { get; init; } = 10;

    /// <summary>mm 수렴 기준. |Δx|,|Δy| 가 모두 이 값 이하면 수렴. 0 이면 mm 판정 비활성.</summary>
    public double ToleranceMm { get; init; } = 2.0;

    /// <summary>정규화 픽셀 데드밴드. |Δu|,|Δv| 가 모두 이 값 미만이면 이동 생략(수렴). 0 이면 비활성.</summary>
    public double DeadbandUv { get; init; }

    /// <summary>최대 이동 횟수. 이 횟수만큼 이동해도 수렴하지 못하면 실패.</summary>
    public int MaxIterations { get; init; } = 5;

    /// <summary>true=이동 후 재검출해 수렴 확인(폐루프), false=1회 이동 후 종료(개루프, 시퀀스 스텝 호환).</summary>
    public bool VerifyAfterMove { get; init; } = true;

    /// <summary>
    /// 1회 횡이동 절대 상한(mm). ≤0 = 비활성. 활성 여부와 무관하게 "ROI 물리 반크기 × 1.1" 동적 한계는
    /// 항상 적용된다 (정상 검출 잔차는 ROI 반크기를 넘을 수 없으므로 변환 이상만 걸러짐).
    /// 초과 시 이동하지 않고 실패(클램프 아님).
    /// </summary>
    public double MaxLateralMoveMm { get; init; } = 100.0;

    /// <summary>이미지 +X(화면 오른쪽) 이동량을 실을 툴축. 기본 +X (레이저 캘리브레이션 실측 180° 관계 기반 추정).</summary>
    public ToolAxisDir ImageXAxis { get; init; } = ToolAxisDir.PlusX;

    /// <summary>이미지 +Y(화면 아래) 이동량을 실을 툴축. 기본 +Y.</summary>
    public ToolAxisDir ImageYAxis { get; init; } = ToolAxisDir.PlusY;

    /// <summary>
    /// 2회차 이후 재검출에 쓸 중앙 축소 ROI 비율(0~1). 직전 이동이 타깃을 ROI 중앙으로 보냈어야 하므로
    /// 중앙 근방에서만 재검출해, ROI 내 다른 평탄 후보로 갈아타는 왕복 진동을 차단한다. 0=비활성(항상 전체 ROI).
    /// </summary>
    public double RefineFraction { get; init; } = 0.6;

    public int Tool { get; init; } = 1;

    /// <summary>이동 속도(%).</summary>
    public double Velocity { get; init; } = 20;

    /// <summary>이동 후 진동/프레임 안정화 대기(ms).</summary>
    public int SettleMs { get; init; } = 500;

    /// <summary>검출 스냅샷(<see cref="FlatDetectionMonitor"/>)에 표시할 출처 이름.</summary>
    public string Source { get; init; } = "평탄 정렬";

    /// <summary>1회차 검출에서 σ 최소 셀 대신 후보 랭킹(<see cref="FlatCandidateSelector"/>)으로 고른다. null = 종전(σ 최소).
    /// 2회차 이후 중앙 축소 재검출은 종전대로 σ 최소(타깃 갈아타기 방지).</summary>
    public FlatCandidateOptions? Candidates { get; init; }

    /// <summary>후보마다 최종 위치(셀 이동 ⊕ 레이저 보정 ⊕ 틸트 여유) 도달성을 이동 전에 판정. null = 판정 없음.
    /// <see cref="Candidates"/> 가 있을 때만 쓴다.</summary>
    public FlatReachOptions? Reach { get; init; }

    /// <summary>레이저 3점 풋프린트 판정(<see cref="LaserFootprintEvaluator"/>). null = 셀 중심(종전).
    /// <see cref="Candidates"/> 가 있을 때만 쓴다.</summary>
    public FlatFootprintContext? Footprint { get; init; }

    /// <summary>true = 횡이동을 관절 이동(MoveJ)으로 — 직선 이동이 경로 중간 J5=0 을 지나 rc=38 나는 것을 피한다.</summary>
    public bool UseJointMove { get; init; }

    /// <summary>관절 이동일 때 <see cref="Velocity"/> 에 곱할 비율(<see cref="FlatMoveSettings.JointVelocityScaleKey"/>).</summary>
    public double JointVelocityScale { get; init; } = FlatMoveSettings.DefaultJointVelocityScale;
}

/// <summary>
/// 평탄면 센터링 이동 설정 — 시퀀스 ④와 카메라 페이지 '카메라 이동·레이저 이동'이 같은 값을 쓴다.
/// </summary>
public static class FlatMoveSettings
{
    /// <summary>관절 이동(MoveJ) 속도 비율 파라미터 키. 같은 속도 % 라도 MoveJ 는 관절 최대속도 기준이라
    /// MoveL(직선 최대속도 기준)보다 짧은 횡이동에서 약 2배 빠르다(2026-10-26 현장: −75 mm 2.75 s → 1.44 s).
    /// 이 비율을 곱해 종전 MoveL 체감 속도에 맞춘다.</summary>
    public const string JointVelocityScaleKey = "Sequence.FlatSurface.JointMoveVelocityScale";
    public const double DefaultJointVelocityScale = 0.45;

    /// <summary>비율 로드 — 없거나 (0, 1] 밖이면 기본값.</summary>
    public static async Task<double> LoadJointVelocityScaleAsync(ParameterService param)
        => await param.GetDoubleAsync(JointVelocityScaleKey) is > 0 and <= 1 and var s ? s : DefaultJointVelocityScale;
}

/// <summary>
/// 평탄 후보 도달성 판정 옵션 — 이동은 '카메라 이동 → 레이저 이동' 두 단계로 나눠 하되(카메라 페이지 단계 확인과 대응),
/// 판정은 첫 이동 전에 <b>최종 위치</b>까지 한 번에 한다: 셀 이동 → 레이저 보정(툴 Y) → 틸트 보정 여유(툴 Rx/Ry ±).
/// 셀 위치만 보면 1차 이동은 통과하고 레이저 이동이나 틸트 보정에서 다시 도달 불가가 난다.
/// </summary>
public sealed class FlatReachOptions
{
    /// <summary>틸트 보정 여유(°) 파라미터 키 — ④ Phase C 가 헤드를 이만큼 돌려도 자세 한계 안이어야 후보로 인정.</summary>
    public const string TiltMarginKey = "Sequence.FlatSurface.Reach.TiltMarginDeg";
    public const double DefaultTiltMarginDeg = 3.0;

    public required PostureLimits Limits { get; init; }
    public ToolAxisDir ImageXAxis { get; init; } = ToolAxisDir.PlusX;
    public ToolAxisDir ImageYAxis { get; init; } = ToolAxisDir.PlusY;

    /// <summary>카메라 중심 → 레이저 3점 중심 툴 Y 이동량(mm) — 시퀀스 '레이저중심 Y'.</summary>
    public double CameraToLaserShiftYmm { get; init; }

    /// <summary>틸트 보정 여유(°). 0 이하 = 틸트 판정 생략.</summary>
    public double TiltMarginDeg { get; init; } = DefaultTiltMarginDeg;

    public int Tool { get; init; } = 1;

    /// <summary>도달성 판정을 시도할 최대 후보 수 — 후보 1개당 IK 6자세(각 config 0–7)라 RPC 가 많다.</summary>
    public int MaxChecks { get; init; } = 8;

    /// <summary>
    /// 위치 제한 — 후보의 카메라 이동 위치·레이저 이동 위치(BASE pose)를 받아 허용 밖이면 사유, 안이면 null.
    /// 시퀀스 ④·묶음 점2 가 용접선 범위(<see cref="Sequence.Steps.SeamCorridor"/>)를 넣는다. null = 제한 없음.
    /// </summary>
    public Func<double[], string, string?>? PositionGuard { get; init; }
}

/// <summary>
/// 평탄 후보 선택에 쓰는 레이저 풋프린트 판정 입력 — 판정 옵션, 이미지→툴 축 매핑(스팟 위치를 이미지로 옮기는 데 필요),
/// 이전 시도에서 Phase C 가 실패한 자리(정규화 좌표, 같은 시작 자세의 화면 기준).
/// </summary>
public sealed class FlatFootprintContext
{
    public required LaserFootprintOptions Options { get; init; }
    public ToolAxisDir ImageXAxis { get; init; } = ToolAxisDir.PlusX;
    public ToolAxisDir ImageYAxis { get; init; } = ToolAxisDir.PlusY;
    public IReadOnlyList<(double U, double V)> Excluded { get; init; } = Array.Empty<(double, double)>();
}

/// <summary>후보 선택 결과. <see cref="Selected"/> 가 null 이면 쓸 수 있는 셀이 없다(<see cref="Note"/> 에 사유).
/// <see cref="Analysis"/> 는 선택 셀이 Best 로 바뀐 분석(선택 실패 시 원본).</summary>
public sealed record FlatSelection(
    CameraService.DepthGridAnalysis Analysis, FlatCandidate? Selected, bool ReachChecked, string Note);

/// <summary>깊이 거리 접근 이동 옵션. ROI 는 거리 측정(최소 깊이 샘플 평균)에 사용.</summary>
public sealed class DepthDistanceMoveOptions
{
    public required double RoiX { get; init; }
    public required double RoiY { get; init; }
    public required double RoiW { get; init; }
    public required double RoiH { get; init; }

    /// <summary>목표 거리(mm).</summary>
    public double TargetDistanceMm { get; init; } = 400;

    /// <summary>거리 측정 샘플 횟수 (ROI 최소 깊이, 100ms 간격, 유효값 평균).</summary>
    public int Samples { get; init; } = 10;

    /// <summary>잔차가 이내면 이동 생략(mm).</summary>
    public double ToleranceMm { get; init; } = 1.0;

    /// <summary>1회 접근 이동 한계(mm). 초과 시 이동하지 않고 실패.</summary>
    public double MaxTravelMm { get; init; } = 600;

    /// <summary>광축(전방 = 대상을 향하는 방향)에 해당하는 툴축. 방향이 반대면 부호 반전 값 선택.</summary>
    public ToolAxisDir DepthAxis { get; init; } = ToolAxisDir.PlusZ;

    public int Tool { get; init; } = 1;

    /// <summary>이동 속도(%).</summary>
    public double Velocity { get; init; } = 20;

    /// <summary>이동 후 진동/프레임 안정화 대기(ms).</summary>
    public int SettleMs { get; init; } = 500;

    /// <summary>이동 전 측정 거리(카메라–면)의 기대값(mm, 예: ② 접근 거리 + 카메라–TCP 광축 거리). null 이면 검사하지 않는다.
    /// 측정이 기대 ± <see cref="ExpectedToleranceMm"/> 밖이면 ROI 안 다른 구조물·무효 픽셀·멈춘 프레임으로 보고 움직이지 않는다.</summary>
    public double? ExpectedDistanceMm { get; init; }

    /// <summary><see cref="ExpectedDistanceMm"/> 허용폭(mm).</summary>
    public double ExpectedToleranceMm { get; init; } = 200;

    /// <summary>
    /// 기대보다 <b>가깝게</b> 측정됐을 때 받아들이는 하한(mm) — 보통 목표 거리. null 이면 가까운 쪽도 기대 − 허용폭까지만(대칭).
    /// 먼 쪽(기대 + 허용폭)은 이 값과 무관하게 그대로 막는다: 멀게 잘못 재면 그만큼 벽 쪽으로 더 전진하지만,
    /// 가깝게 재면 덜 전진할 뿐이다. 벽이 모델보다 가까운 경우(캘리브레이션 오차 — 실기 2026-11-14 F: 측정 437~466 mm,
    /// 기대 680)에도 정렬을 계속할 수 있게 한다.
    /// </summary>
    public double? ExpectedNearFloorMm { get; init; }

    /// <summary>이 시간보다 오래된 depth 프레임이면 측정하지 않는다(ms) — 스트림 정체 시 같은 값으로 반복 이동 방지.</summary>
    public int MaxFrameAgeMs { get; init; } = 1000;

    /// <summary>
    /// 깊이 응답 배율 — 툴을 광축으로 1mm 옮길 때 깊이 거리가 바뀌는 양(mm). 지령 이동 = 필요한 거리 변화 ÷ 배율.
    /// 현장(2026-11-27~29)에서 ③ 의 366mm 접근에 깊이가 ~378mm 줄어(≈1.03) 매번 목표보다 ~10mm 짧게 멈췄다. 1 = 보정 없음.
    /// </summary>
    public double ResponseScale { get; init; } = 1.0;

    /// <summary>방금 같은 자리에서 잰 거리(mm) — 주면 이동 전 측정(약 1s)을 생략하고 이 값을 쓴다(예: ③ 이동 후 측정을 ③-1 이 재사용).</summary>
    public double? KnownDistanceMm { get; init; }
}

/// <summary>깊이 거리 접근 이동 결과.</summary>
/// <param name="NoResponse">이동했는데 깊이 거리가 기대만큼 변하지 않아 실패했다(<see cref="FlatSurfaceCenteringService.CheckDistanceResponse"/>).</param>
/// <param name="CommandedMm">그때 광축으로 지령한 이동량 [mm].</param>
/// <param name="ActualMovedMm">이동 전후 TCP(BASE) 실측 변위 크기 [mm] — 읽지 못했으면 null.</param>
public sealed record DepthDistanceMoveResult(
    bool Success, double? MeasuredMm, double? MovedMm, string Message,
    bool NoResponse = false, double? CommandedMm = null, double? ActualMovedMm = null)
{
    /// <summary>이동 전 측정 거리(mm) — 성공 결과에서 이동했을 때만 채운다(응답 배율 학습용).</summary>
    public double? BeforeMm { get; init; }
}

/// <summary>카메라 페이지 단계 버튼('카메라 이동'/'레이저 이동') 옵션 — 시퀀스 ④와 같은 값을 넣는다.</summary>
public sealed class LaserToFlatOptions
{
    public ToolAxisDir ImageXAxis { get; init; } = ToolAxisDir.PlusX;
    public ToolAxisDir ImageYAxis { get; init; } = ToolAxisDir.PlusY;

    /// <summary>카메라 중심 → 레이저 3점 중심 툴 Y 이동량(mm). 시퀀스 ④와 같은 파라미터 값.</summary>
    public double CameraToLaserShiftYmm { get; init; } = -75.0;

    /// <summary>평탄 셀 횡이동 절대 상한(mm). ≤0 = 비활성(기본) — "ROI 물리 반크기 × 1.1" 동적 한계는 항상 적용
    /// (시퀀스 ④·Web 카메라 페이지와 같은 규칙). 초과 시 이동하지 않고 실패.</summary>
    public double MaxLateralMoveMm { get; init; }

    /// <summary>검출 시점 대비 코봇 위치 허용 오차(mm). 넘으면 검출 결과가 현재 위치와 맞지 않아 이동하지 않는다.</summary>
    public double PoseToleranceMm { get; init; } = 1.0;

    /// <summary>검출 시점 대비 자세 허용 오차(°).</summary>
    public double PoseToleranceDeg { get; init; } = 0.5;

    /// <summary>선택 셀이 ROI 중심에서 이 값(정규화) 안이면 카메라 이동 생략 — 시퀀스 ④와 같은 0.02.</summary>
    public double DeadbandUv { get; init; } = 0.02;

    public int Tool { get; init; } = 1;
    public double Velocity { get; init; } = 10;
    public int SettleMs { get; init; } = 500;

    /// <summary>true = 관절 이동(MoveJ) — 시퀀스 ④와 같은 이동 방식.</summary>
    public bool UseJointMove { get; init; } = true;

    /// <summary>관절 이동일 때 <see cref="Velocity"/> 에 곱할 비율 — 시퀀스 ④와 같은 파라미터 값.</summary>
    public double JointVelocityScale { get; init; } = FlatMoveSettings.DefaultJointVelocityScale;
}

/// <summary>레이저 이동·측정 결과. 측정값은 3회 샘플 평균, Channels 는 채널 1~3 원시 거리(mm).</summary>
public sealed record LaserToFlatResult(
    bool Success, string Message, double? Rx = null, double? Ry = null, double? Z = null,
    IReadOnlyList<double>? Channels = null);

/// <summary>평탄 중심 정렬 결과. Success=false 는 오류/미수렴, Converged 는 잔차가 기준 이내였는지.</summary>
public sealed record FlatCenterAlignResult(
    bool Success,
    bool Converged,
    int MovesExecuted,
    double? ResidualXMm,
    double? ResidualYMm,
    double? SigmaMm,
    double? MeanDepthMm,
    double? FlatU,
    double? FlatV,
    string Message);

/// <summary>
/// 깊이 ROI 에서 가장 평평한 셀을 찾아 그 중심이 ROI 중심에 오도록 코봇을 횡이동시키는 공용 루틴.
/// <see cref="Sequence.Steps.FlatSurfaceAlignStep"/>(개루프 1회 이동)과 카메라 페이지(폐루프 반복 수렴)가 공유한다.
///
/// 이동은 <b>툴 좌표계</b>(MoveByToolOffset, offset_flag=2) 기준이다. 카메라는 툴에 강체 고정이라
/// 이미지 평면이 툴 좌표계에서 고정 축 쌍과 일치하고, 그 두 축으로만 이동하면 로봇 자세·AMR 정차
/// 방향과 무관하게 대상면과의 거리를 유지한 채 평행 이동한다 (BASE 축 이동은 헤드 방향에 따라
/// 광축 성분이 섞여 벽으로 접근하는 문제가 있었음).
///
/// 이미지 축 ↔ 툴 축 대응은 카메라 장착 방향·툴 정의에 따라 달라 코드에서 확정할 수 없으므로
/// <see cref="FlatCenterAlignOptions.ImageXAxis"/>/<see cref="FlatCenterAlignOptions.ImageYAxis"/> 설정으로
/// 지정한다. 매핑이 틀리면 반복 모드의 발산 가드가 중단시키며, 각 이동의 실측 BASE Δ·깊이 변화를
/// 진행 로그로 남겨 실제 축 방향을 확인할 수 있게 한다.
/// </summary>
public class FlatSurfaceCenteringService
{
    private readonly CobotService _cobot;
    private readonly CameraService _camera;
    private readonly FlatDetectionMonitor _monitor;
    private readonly LaserDisplacementSensorService _laser;
    private readonly ILogger<FlatSurfaceCenteringService> _logger;

    /// <summary>Z(평탄 셀 평균 깊이) 확보 실패 시 폴백 거리(mm).</summary>
    private const double FallbackDepthMm = 400.0;

    /// <summary>이번 RunAsync 가 스냅샷을 발행했는지 — 발행 전 실패(미연결 등)가 이전 실행의 스냅샷을
    /// '실패'로 덮어쓰지 않게 한다.</summary>
    private bool _publishedThisRun;

    /// <summary>발산 판정 배율 — 이동 후 잔차 크기가 직전 대비 이 배율을 넘으면 축 매핑 오류로 보고 중단.</summary>
    private const double DivergenceFactor = 1.2;

    private static readonly string[] AxisNames = { "+X", "-X", "+Y", "-Y", "+Z", "-Z" };

    /// <summary>매핑 축의 표시명("+X" 등) — 진행 로그·오류 메시지용.</summary>
    public static string AxisName(ToolAxisDir dir) => AxisNames[(int)dir];

    /// <summary>이동량(mm)을 매핑된 툴축 성분에 더한다. enum 값/2 = 축 인덱스, 짝수=+/홀수=−.
    /// 툴 프레임 이동을 쓰는 다른 스텝(⑥⑧⑩ 등)도 공유한다.</summary>
    public static void ApplyAxis(double[] offset, ToolAxisDir dir, double mm)
        => offset[(int)dir / 2] += ((int)dir % 2 == 0 ? 1.0 : -1.0) * mm;

    public FlatSurfaceCenteringService(
        CobotService cobot, CameraService camera, FlatDetectionMonitor monitor,
        LaserDisplacementSensorService laser, ILogger<FlatSurfaceCenteringService> logger)
    {
        _cobot = cobot;
        _camera = camera;
        _monitor = monitor;
        _laser = laser;
        _logger = logger;
    }

    /// <summary>정렬 실행. 예외를 던지지 않고 항상 결과를 반환한다(취소 포함).</summary>
    public async Task<FlatCenterAlignResult> RunAsync(
        FlatCenterAlignOptions o, Action<string>? progress, CancellationToken ct)
    {
        _publishedThisRun = false;
        if (!_cobot.IsConnected)
            return Fail("코봇 RPC 미연결");
        if (!_camera.IsConnected)
            return Fail("카메라 미연결");
        if (_camera.LatestDepth is null)
            return Fail("깊이 프레임 없음 — 스트림을 먼저 시작하세요.");
        if (o.RoiW <= 0 || o.RoiH <= 0)
            return Fail("ROI 영역이 비어 있습니다.");
        if ((int)o.ImageXAxis / 2 == (int)o.ImageYAxis / 2)
            return Fail(
                $"이미지 X/Y 매핑이 같은 툴축입니다 (X→{AxisNames[(int)o.ImageXAxis]}, Y→{AxisNames[(int)o.ImageYAxis]}) — 설정을 확인하세요.");

        double centerU = o.RoiX + o.RoiW / 2.0;
        double centerV = o.RoiY + o.RoiH / 2.0;
        double prevMagnitude = double.MaxValue;
        double prevDx = 0, prevDy = 0;
        int moves = 0;

        // 시작 진단: ROI 깊이 분포 — 거리대가 넓으면 여러 면이 섞인 것(타깃 불안정의 흔한 원인).
        var startStats = _camera.ComputeDepthRoiStats(o.RoiX, o.RoiY, o.RoiW, o.RoiH);
        if (startStats is { ValidCount: > 0 })
        {
            Report(progress,
                $"ROI 깊이 {startStats.MinMm}~{startStats.MaxMm}mm (평균 {startStats.AvgMm:0}mm, 유효율 {startStats.ValidRatio:P0})");
            if (startStats.MaxMm - startStats.MinMm > 300)
                Report(progress, "⚠ ROI 에 거리가 다른 면이 섞여 있습니다 — 대상 면 하나만 포함하도록 ROI 를 좁히면 안정적입니다.");
        }

        try
        {
            for (var iter = 0; ; iter++)
            {
                ct.ThrowIfCancellationRequested();

                // ── 검출: N회 샘플 중 σ 최소 셀 채택 (뎁스 노이즈 평활화) ──
                // 2회차부터는 중앙 축소 영역에서만 재검출 — 직전 이동이 타깃을 ROI 중앙으로 보냈어야
                // 하므로, 다른 평탄 후보로 갈아타는 것(왕복 진동 원인)을 차단한다. 셀 크기 유지 위해 grid 도 축소.
                double dRx = o.RoiX, dRy = o.RoiY, dRw = o.RoiW, dRh = o.RoiH;
                int dGrid = o.GridSize;
                bool refined = iter > 0 && o.RefineFraction is > 0 and < 1;
                if (refined)
                {
                    dRw = o.RoiW * o.RefineFraction;
                    dRh = o.RoiH * o.RefineFraction;
                    dRx = centerU - dRw / 2;
                    dRy = centerV - dRh / 2;
                    dGrid = Math.Max(3, (int)Math.Round(o.GridSize * o.RefineFraction));
                }

                CameraService.DepthGridAnalysis? bestAnalysis = null;
                for (var i = 0; i < o.SamplesPerDetect; i++)
                {
                    var a = _camera.AnalyzeFlatness(dRx, dRy, dRw, dRh, dGrid);
                    if (a is not null && (bestAnalysis is null || a.Best.SigmaMm < bestAnalysis.Best.SigmaMm))
                        bestAnalysis = a;
                    if (i < o.SamplesPerDetect - 1) await Task.Delay(100, ct);
                }
                if (bestAnalysis is null)
                    return Fail(refined
                        ? "중앙 재검출 실패 — 타깃이 중앙에 오지 않았거나 ROI 내 평탄면이 불안정합니다."
                        : "깊이 프레임에서 유효한 평탄영역을 찾을 수 없습니다.", moves);

                // 1회차: σ 최소 셀 대신 후보 랭킹 + 최종 위치 도달성으로 고른다(2안). 재검출은 종전대로.
                string? selectNote = null;
                if (!refined && o.Candidates is not null)
                {
                    var sel = await SelectReachableAsync(bestAnalysis, o.RoiX, o.RoiY, o.RoiW, o.RoiH,
                        o.Candidates, o.Reach, progress, ct, o.Footprint);
                    if (sel.Selected is null)
                    {
                        // 히트맵은 남긴다 — 왜 아무 셀도 못 썼는지 화면에서 확인하도록.
                        _monitor.Publish(new FlatDetectionSnapshot(
                            o.Source, DateTime.Now, bestAnalysis,
                            o.RoiX, o.RoiY, o.RoiW, o.RoiH, null, null, FlatDetectionStage.Failed, sel.Note));
                        _publishedThisRun = true;
                        return Fail(sel.Note, moves);
                    }
                    bestAnalysis = sel.Analysis;
                    selectNote = sel.Note;
                }
                var best = bestAnalysis.Best;

                // ── 잔차: 평탄 셀 중심 − ROI 중심 (정규화) ──
                double deltaU = best.U - centerU;   // 양수 = 오른쪽
                double deltaV = best.V - centerV;   // 양수 = 아래쪽

                Report(progress,
                    $"검출 {iter + 1}: 셀 u={best.U:0.###}, v={best.V:0.###}, σ={best.SigmaMm:0.##}mm, " +
                    $"Δuv=({deltaU:+0.###;-0.###}, {deltaV:+0.###;-0.###})");

                double z = best.MeanMm > 0 ? best.MeanMm : FallbackDepthMm;
                var (dxMm, dyMm) = _camera.PixelDeltaToMm(deltaU, deltaV, z);

                // 검출 스냅샷 발행 — 이동하면 라이브 영상이 바뀌므로 검출 순간 프레임·전체 셀을 남긴다.
                _monitor.Publish(new FlatDetectionSnapshot(
                    o.Source, DateTime.Now, bestAnalysis,
                    o.RoiX, o.RoiY, o.RoiW, o.RoiH, dxMm, dyMm, FlatDetectionStage.Moving,
                    selectNote is null ? $"검출 {iter + 1}회차" : $"검출 {iter + 1}회차 · {selectNote}"));
                _publishedThisRun = true;

                if (o.DeadbandUv > 0 && Math.Abs(deltaU) < o.DeadbandUv && Math.Abs(deltaV) < o.DeadbandUv)
                {
                    _monitor.UpdateStage(FlatDetectionStage.MoveSkipped, "선택 셀이 이미 ROI 중심 근방");
                    return Ok(best, converged: true, moves, null, null,
                        "평탄 셀이 이미 ROI 중심 근방 — 이동 생략");
                }

                if (o.ToleranceMm > 0 && Math.Abs(dxMm) <= o.ToleranceMm && Math.Abs(dyMm) <= o.ToleranceMm)
                {
                    _monitor.UpdateStage(FlatDetectionStage.MoveSkipped, $"잔차 {o.ToleranceMm}mm 이내 — 수렴");
                    return Ok(best, converged: true, moves, dxMm, dyMm,
                        $"수렴 완료: 잔차 ({dxMm:0.#}, {dyMm:0.#})mm ≤ {o.ToleranceMm}mm ({moves}회 이동)");
                }

                if (iter >= o.MaxIterations)
                    return FailWithResult(moves, dxMm, dyMm,
                        best.SigmaMm, best.MeanMm, best.U, best.V,
                        $"{o.MaxIterations}회 이동 후에도 잔차 ({dxMm:0.#}, {dyMm:0.#})mm > 기준 {o.ToleranceMm}mm");

                // ── 가드: 과대 이동은 이동하지 않고 실패 (클램프 아님) ──
                // ROI 물리 반크기(현재 z 기준) — 정상 검출이면 잔차가 이를 넘을 수 없다. 1.1 = 노이즈 여유.
                var (roiHalfX, roiHalfY) = _camera.PixelDeltaToMm(o.RoiW / 2.0, o.RoiH / 2.0, z);
                double limX = Math.Abs(roiHalfX) * 1.1, limY = Math.Abs(roiHalfY) * 1.1;
                if (o.MaxLateralMoveMm > 0)   // 절대 상한(옵션) — 자동 시퀀스의 추가 안전벽.
                {
                    limX = Math.Min(limX, o.MaxLateralMoveMm);
                    limY = Math.Min(limY, o.MaxLateralMoveMm);
                }
                if (Math.Abs(dxMm) > limX || Math.Abs(dyMm) > limY)
                    return Fail(
                        $"횡이동량 ({dxMm:0.#}, {dyMm:0.#})mm가 한계 (X±{limX:0.#}, Y±{limY:0.#})mm 초과.", moves);

                // ── 발산 가드: 이동했는데 잔차가 커지면 축 매핑/장착 방향 불일치 ──
                double mag = Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
                if (moves > 0 && mag > prevMagnitude * DivergenceFactor)
                    return Fail(
                        $"발산 감지: 잔차 {mag:0.#}mm > 직전 {prevMagnitude:0.#}mm — 축 매핑/카메라 장착 방향을 확인하세요.",
                        moves);

                // ── 진동 가드: 직전과 반대 방향으로 비슷한 거리 왕복 = 반복마다 타깃이 갈아타는 중 ──
                if (moves > 0
                    && dxMm * prevDx + dyMm * prevDy < 0
                    && mag > 0.6 * prevMagnitude && mag < 1.4 * prevMagnitude)
                    return Fail(
                        "진동 감지: 반복마다 반대 방향으로 유사 거리를 왕복합니다 — ROI 안에 유사한 평탄면 " +
                        "후보가 여러 개일 가능성이 큽니다. ROI 를 대상 면 하나만 포함하도록 좁혀 주세요.",
                        moves);

                prevMagnitude = mag;
                prevDx = dxMm;
                prevDy = dyMm;

                // ── 이동: 툴 프레임 오프셋 — 설정된 축 매핑으로 이미지 평면과 평행 이동 ──
                var offset = new double[6];
                ApplyAxis(offset, o.ImageXAxis, dxMm);
                ApplyAxis(offset, o.ImageYAxis, dyMm);
                var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
                var zBefore = _camera.ComputeDepthRoiStats(o.RoiX, o.RoiY, o.RoiW, o.RoiH)?.AvgMm;
                Report(progress,
                    $"이동 {moves + 1}: Δ=({dxMm:+0.#;-0.#}, {dyMm:+0.#;-0.#})mm, " +
                    $"매핑 X→툴{AxisNames[(int)o.ImageXAxis]}/Y→툴{AxisNames[(int)o.ImageYAxis]} → " +
                    $"툴 오프셋 [{offset[0]:0.#}, {offset[1]:0.#}, {offset[2]:0.#}]");
                var move = await MoveToolOffsetAsync(anchor, offset, o.Tool, o.Velocity, o.UseJointMove, ct,
                    o.JointVelocityScale);
                if (!move.Ok)
                    return Fail($"횡이동 실패 {move.Describe()}.", moves);
                moves++;

                // 이동 후 진동/프레임 안정화 대기
                await Task.Delay(o.SettleMs, ct);
                _monitor.UpdateStage(FlatDetectionStage.Moved,
                    $"Δ=({dxMm:+0.#;-0.#}, {dyMm:+0.#;-0.#})mm 이동 완료");

                // 진단: 실측 BASE 변위·ROI 평균 깊이 변화 — 축 매핑/평행 이동 여부를 로그로 검증 가능하게.
                try
                {
                    var after = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
                    var zAfter = _camera.ComputeDepthRoiStats(o.RoiX, o.RoiY, o.RoiW, o.RoiH)?.AvgMm;
                    Report(progress,
                        $"이동 {moves} 실측: BASE Δ=[{after[0] - anchor[0]:+0.#;-0.#}, " +
                        $"{after[1] - anchor[1]:+0.#;-0.#}, {after[2] - anchor[2]:+0.#;-0.#}]mm, " +
                        $"ROI 평균깊이 {(zBefore is > 0 ? $"{zBefore:0}" : "?")}→{(zAfter is > 0 ? $"{zAfter:0}" : "?")}mm");
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 진단 실패는 정렬을 막지 않음 */ }

                if (!o.VerifyAfterMove)
                    return Ok(best, converged: false, moves, dxMm, dyMm,
                        $"횡이동 1회 완료: Δ=({dxMm:0.#}, {dyMm:0.#})mm (개루프)");
            }
        }
        catch (OperationCanceledException)
        {
            return Fail("사용자 취소", moves);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "평탄 중심 정렬 중 오류");
            return Fail($"정렬 오류: {ex.Message}", moves);
        }
    }

    /// <summary>
    /// ① 카메라 이동 — 검출 스냅샷의 평탄 셀이 ROI 중심에 오도록 코봇을 셀 Δ 만큼 툴 평행이동한다.
    /// 시퀀스 ④ Phase B(<see cref="RunAsync"/>, 1회 개루프)와 같은 계산·가드·데드밴드를 쓴다.
    /// 검출 이후 코봇이 움직였으면 Δ 가 현재 위치 기준이 아니므로 이동하지 않는다(두 번 눌러 이중 이동하는 것도 차단).
    /// 예외를 던지지 않고 항상 결과를 반환한다(취소 포함). 결과는 <see cref="FlatDetectionMonitor"/> 에도 반영.
    /// </summary>
    public async Task<LaserToFlatResult> MoveCameraToFlatAsync(
        FlatDetectionSnapshot snap, LaserToFlatOptions o, Action<string>? progress, CancellationToken ct)
    {
        if (!_cobot.IsConnected)
            return LaserFail("코봇 RPC 미연결", publish: false);
        if (snap.Stage != FlatDetectionStage.DetectOnly)
            return LaserFail("'평탄 검증' 직후에만 카메라 이동을 할 수 있습니다 — '평탄 검증'을 다시 하세요.", publish: false);
        if (snap.DeltaXmm is not { } dx || snap.DeltaYmm is not { } dy)
            return LaserFail("검출 결과에 이동량이 없습니다.", publish: false);
        if (snap.TcpPoseAtDetect is not { Length: >= 6 } detectPose)
            return LaserFail("검출 시점 코봇 위치가 기록되지 않았습니다 — 코봇 연결 상태에서 '평탄 검증'을 다시 하세요.", publish: false);
        if ((int)o.ImageXAxis / 2 == (int)o.ImageYAxis / 2)
            return LaserFail(
                $"이미지 X/Y 매핑이 같은 툴축입니다 (X→{AxisNames[(int)o.ImageXAxis]}, Y→{AxisNames[(int)o.ImageYAxis]}) — 설정을 확인하세요.",
                publish: false);
        // 과대 이동 가드 — 시퀀스 ④(RunAsync)와 같은 규칙: ROI 물리 반크기 × 1.1 동적 한계(정상 검출이면 셀 Δ 가
        // 이를 넘을 수 없다 → 변환 이상만 걸러짐) + 선택적 절대 상한(MaxLateralMoveMm > 0 일 때만).
        double limX = double.PositiveInfinity, limY = double.PositiveInfinity;
        if (snap.Analysis.Best.MeanMm > 0)
        {
            var (roiHalfX, roiHalfY) = _camera.PixelDeltaToMm(snap.FullRoiW / 2.0, snap.FullRoiH / 2.0, snap.Analysis.Best.MeanMm);
            limX = Math.Abs(roiHalfX) * 1.1;
            limY = Math.Abs(roiHalfY) * 1.1;
        }
        if (o.MaxLateralMoveMm > 0)
        {
            limX = Math.Min(limX, o.MaxLateralMoveMm);
            limY = Math.Min(limY, o.MaxLateralMoveMm);
        }
        if (Math.Abs(dx) > limX || Math.Abs(dy) > limY)
            return LaserFail($"평탄 셀 이동량 ({dx:0.#}, {dy:0.#})mm 가 한계 (X±{limX:0.#}, Y±{limY:0.#})mm 초과.", publish: false);

        try
        {
            var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
            if (PoseMismatch(anchor, detectPose, o) is { } moved)
                return LaserFail($"검출 이후 코봇이 움직였습니다 ({moved}) — '평탄 검증'을 다시 하세요.", publish: false);

            // 시퀀스와 같은 데드밴드 — 선택 셀이 이미 ROI 중심 근방이면 이동하지 않는다.
            double du = snap.Analysis.Best.U - (snap.FullRoiX + snap.FullRoiW / 2.0);
            double dv = snap.Analysis.Best.V - (snap.FullRoiY + snap.FullRoiH / 2.0);
            if (o.DeadbandUv > 0 && Math.Abs(du) < o.DeadbandUv && Math.Abs(dv) < o.DeadbandUv)
            {
                _monitor.UpdateStage(FlatDetectionStage.MoveSkipped, "선택 셀이 이미 ROI 중심 근방 — 카메라 이동 생략");
                _monitor.SetStepPose(anchor, null);
                _monitor.SetCenteredFrame(_camera.LatestDepth);
                const string skip = "카메라 이동 생략 — 선택 셀이 이미 ROI 중심 근방 (시퀀스와 같은 데드밴드)";
                Report(progress, skip);
                return new LaserToFlatResult(true, skip);
            }

            var offset = new double[6];
            ApplyAxis(offset, o.ImageXAxis, dx);
            ApplyAxis(offset, o.ImageYAxis, dy);
            Report(progress,
                $"카메라 이동: 셀 Δ=({dx:+0.#;-0.#}, {dy:+0.#;-0.#})mm, 매핑 X→툴{AxisNames[(int)o.ImageXAxis]}/Y→툴{AxisNames[(int)o.ImageYAxis]} → " +
                $"툴 오프셋 [{offset[0]:0.#}, {offset[1]:0.#}, {offset[2]:0.#}]");
            _monitor.UpdateStage(FlatDetectionStage.Moving, "카메라를 평탄 셀 위로 이동 중");

            var move = await MoveToolOffsetAsync(anchor, offset, o.Tool, o.Velocity, o.UseJointMove, ct,
                o.JointVelocityScale);
            if (!move.Ok)
                return LaserFail($"카메라 이동 실패 {move.Describe()}.");
            await Task.Delay(o.SettleMs, ct);

            var after = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
            _monitor.SetStepPose(after, null);
            _monitor.SetCenteredFrame(_camera.LatestDepth);   // 센터링 직후 화면 — 레이저 예상 측정 위치 확인용
            _monitor.UpdateStage(FlatDetectionStage.Moved, $"카메라 이동 완료 Δ=({dx:+0.#;-0.#}, {dy:+0.#;-0.#})mm");
            var msg = $"카메라 이동 완료: Δ=({dx:+0.#;-0.#}, {dy:+0.#;-0.#})mm, BASE 실측 " +
                      $"[{after[0] - anchor[0]:+0.#;-0.#}, {after[1] - anchor[1]:+0.#;-0.#}, {after[2] - anchor[2]:+0.#;-0.#}]mm";
            Report(progress, msg);
            return new LaserToFlatResult(true, msg);
        }
        catch (OperationCanceledException)
        {
            return LaserFail("사용자 취소");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "카메라 이동 중 오류");
            return LaserFail($"카메라 이동 오류: {ex.Message}");
        }
    }

    /// <summary>
    /// ② 레이저 이동 — '카메라 이동'을 마친 자리에서 카메라→레이저 장착 오프셋(툴 Y, 시퀀스 '레이저중심 Y' 파라미터)만큼
    /// 옮겨 레이저 3점 중심을 평탄 셀 위에 놓고 측정만 한다(틸트 보정 없음). 시퀀스 ④의 레이저 중심 보정 이동과 같다.
    /// (예상 측정 위치 확인용 화면은 '카메라 이동' 직후에 남긴다 — <see cref="FlatDetectionMonitor.SetCenteredFrame"/>.)
    /// </summary>
    public async Task<LaserToFlatResult> MoveLaserOntoFlatAsync(
        FlatDetectionSnapshot snap, LaserToFlatOptions o, Action<string>? progress, CancellationToken ct)
    {
        if (!_cobot.IsConnected)
            return LaserFail("코봇 RPC 미연결", publish: false);
        if (!_laser.IsConnected)
            return LaserFail("레이저 변위센서 미연결", publish: false);
        if (snap.TcpPoseAfterCameraMove is not { Length: >= 6 } cameraPose)
            return LaserFail("'카메라 이동'을 먼저 하세요.", publish: false);
        if (snap.TcpPoseAfterLaserMove is not null)
            return LaserFail("이미 레이저 이동을 했습니다 — 다시 하려면 '평탄 검증'부터 하세요.", publish: false);
        if (Math.Abs(o.CameraToLaserShiftYmm) > 200)
            return LaserFail($"카메라→레이저 보정량 {o.CameraToLaserShiftYmm:0.#}mm 가 한계 ±200mm 초과 — 시퀀스 '레이저중심 Y'를 확인하세요.", publish: false);

        try
        {
            var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
            if (PoseMismatch(anchor, cameraPose, o) is { } moved)
                return LaserFail($"카메라 이동 이후 코봇이 움직였습니다 ({moved}) — '평탄 검증'부터 다시 하세요.", publish: false);

            var offset = new double[6];
            offset[1] = o.CameraToLaserShiftYmm;
            Report(progress, $"레이저 이동: 카메라→레이저 보정 툴 Y {o.CameraToLaserShiftYmm:+0.#;-0.#}mm");
            _monitor.UpdateStage(FlatDetectionStage.Moving, "레이저를 평탄 셀 위로 이동 중");

            var move = await MoveToolOffsetAsync(anchor, offset, o.Tool, o.Velocity, o.UseJointMove, ct,
                o.JointVelocityScale);
            if (!move.Ok)
                return LaserFail($"레이저 이동 실패 {move.Describe()}.");
            await Task.Delay(o.SettleMs, ct);

            var after = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
            _monitor.SetStepPose(null, after);

            // ── 측정: 3회 샘플 평균 (시퀀스 ④ Phase C 와 같은 방식) ──
            _monitor.UpdateStage(FlatDetectionStage.LaserMeasuring, "레이저 3점 측정");
            double rx = 0, ry = 0, z = 0;
            var ch = new double[3];
            int n = 0;
            string? note = null;
            for (var i = 0; i < 3; i++)
            {
                var p = _laser.GetPlanePose();
                var r = _laser.GetReadings();
                if (p.Valid && r.Count >= 3)
                {
                    rx += p.Rx; ry += p.Ry; z += p.Z;
                    for (var c = 0; c < 3; c++) ch[c] += r[c].Value;
                    n++;
                }
                else note = p.Note;
                if (i < 2) await Task.Delay(100, ct);
            }
            if (n == 0)
                return LaserFail($"레이저 측정 실패: {note ?? "3회 모두 무효"} — 레이저 점이 평탄면을 벗어났거나 측정 범위 밖일 수 있습니다.");

            rx /= n; ry /= n; z /= n;
            var channels = ch.Select(v => v / n).ToArray();
            _monitor.SetLaser(rx, ry, z, channels);
            _monitor.UpdateStage(FlatDetectionStage.LaserMeasured, "레이저 이동·측정 완료 (틸트 보정 전)");
            var msg = $"레이저 측정: rx={rx:0.###}°, ry={ry:0.###}°, z={z:0.#}mm " +
                      $"(채널 {channels[0]:0.##}/{channels[1]:0.##}/{channels[2]:0.##}mm)";
            Report(progress, msg);
            return new LaserToFlatResult(true, msg, rx, ry, z, channels);
        }
        catch (OperationCanceledException)
        {
            return LaserFail("사용자 취소");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "레이저 이동 중 오류");
            return LaserFail($"레이저 이동 오류: {ex.Message}");
        }
    }

    /// <summary>
    /// 평탄 후보를 점수순(<see cref="FlatCandidateSelector.Rank"/>)으로 보며 <b>최종 위치</b>가 도달 가능한 첫 셀을 고른다.
    /// 시퀀스 ④(<see cref="RunAsync"/>)와 카메라 페이지 '평탄 검증'이 같이 쓴다 — 두 화면이 같은 셀을 고르도록.
    /// <paramref name="reach"/> 가 null 이거나 코봇 위치를 못 읽으면 도달성 없이 1순위 후보를 고른다(노트에 표시).
    ///
    /// <paramref name="footprint"/> 가 있으면 셀 중심 대신 <b>레이저 3점이 떨어질 자리</b>를 깊이로 평가한다
    /// (<see cref="LaserFootprintEvaluator.Search"/>): 셀마다 주변을 탐색해 예측 틸트 오차가 가장 작은 자리로 옮기고,
    /// 기준을 통과한 자리부터 도달성을 본다. 통과 자리가 하나도 도달 불가면 예측 오차가 작은 순으로 다시 본다(경고).
    /// 예외를 던지지 않는다(취소 제외).
    /// </summary>
    public async Task<FlatSelection> SelectReachableAsync(
        CameraService.DepthGridAnalysis analysis, double roiX, double roiY, double roiW, double roiH,
        FlatCandidateOptions candidates, FlatReachOptions? reach, Action<string>? progress, CancellationToken ct,
        FlatFootprintContext? footprint = null)
    {
        double centerU = roiX + roiW / 2.0, centerV = roiY + roiH / 2.0;
        var rank = FlatCandidateSelector.Rank(analysis, centerU, centerV, candidates,
            _camera.PixelDeltaToMm, FallbackDepthMm);
        var minCell = analysis.Cells[analysis.BestIndex];
        var minLabel = $"({minCell.Gx + 1},{minCell.Gy + 1})";

        if (rank.Candidates.Count == 0)
        {
            var why = rank.Excluded.Where(e => analysis.Cells[e.CellIndex].Valid)
                .Select(e => $"({analysis.Cells[e.CellIndex].Gx + 1},{analysis.Cells[e.CellIndex].Gy + 1}) {e.Reason}")
                .Take(3);
            var note = $"평탄 후보 없음 — 유효 셀이 모두 기준 밖 (잔차 ≤ {candidates.MaxResidualMm:0.##}mm, " +
                       $"σ ≤ 최소+{candidates.MaxSigmaAboveBestMm:0.##}mm): {string.Join(" / ", why)}";
            Report(progress, note);
            return new FlatSelection(analysis, null, false, note);
        }

        // ── 레이저 풋프린트 판정 → 시도 순서 ──
        // 통과 자리(점수순) → 미통과 자리(예측 오차순, 경고). 판정 불가(깊이 없음 등)면 종전 셀 중심 순서.
        var order = new List<(int RankIndex, FlatCandidate C, FootprintEval? E)>();
        int passCount = 0;
        if (footprint is { Options.Enabled: true } fp)
        {
            var spots = LaserFootprintEvaluator.SpotOffsetsInImageMm(_laser.HeadOffsetsMm, fp.ImageXAxis, fp.ImageYAxis);
            var frame = analysis.Frame;
            (double X, double Y) MmPerPx(double z) => _camera.PixelDeltaToMm(1.0 / frame.Width, 1.0 / frame.Height, z);

            var evals = new List<(int RankIndex, FlatCandidate C, FootprintEval? E)>();
            for (var k = 0; k < rank.Candidates.Count; k++)
            {
                var c = rank.Candidates[k];
                var e = LaserFootprintEvaluator.Search(frame, (c.Cell.U0 + c.Cell.U1) / 2, (c.Cell.V0 + c.Cell.V1) / 2,
                    roiX, roiY, roiW, roiH, spots, fp.Options, MmPerPx, fp.Excluded);
                if (e is null) continue;
                double z = c.Cell.MeanMm > 0 ? c.Cell.MeanMm : FallbackDepthMm;
                var (dx, dy) = _camera.PixelDeltaToMm(e.U - centerU, e.V - centerV, z);
                evals.Add((k, c with { DxMm = dx, DyMm = dy, DistanceMm = Math.Sqrt(dx * dx + dy * dy) }, e));
            }

            if (evals.Count == 0)
                Report(progress, "⚠ 레이저 풋프린트 판정 불가(깊이 유효 자리 없음" +
                                 (fp.Excluded.Count > 0 ? "/실패 자리 제외" : "") + ") — 셀 중심으로 고릅니다.");
            else
            {
                var pass = evals.Where(t => t.E!.Passes(fp.Options)).ToList();
                passCount = pass.Count;
                order.AddRange(pass);
                order.AddRange(evals.Where(t => !t.E!.Passes(fp.Options)).OrderBy(t => t.E!.WorstTiltDeg));
                Report(progress,
                    $"레이저 풋프린트: 후보 {rank.Candidates.Count}개 중 {evals.Count}개 판정, " +
                    $"{passCount}개 통과(예측 틸트 오차 ≤ {fp.Options.MaxPredictedTiltDeg:0.##}°, 여유 {fp.Options.MarginMm:0.#}mm)" +
                    (fp.Excluded.Count > 0 ? $", 실패 자리 {fp.Excluded.Count}곳 제외" : ""));
            }
        }
        if (order.Count == 0)
            order.AddRange(rank.Candidates.Select((c, k) => (k, c, (FootprintEval?)null)));

        string FpText(FootprintEval? e) => e is null ? "" : $" · {e.ShortText()}";
        string FpWarn(int idx) => order[idx].E is { } e && footprint is { } f && !e.Passes(f.Options)
            ? $" ⚠ 풋프린트 기준 미달 — 최소 예측 오차 자리로 진행({e.WorstTiltDeg:0.00}° > {f.Options.MaxPredictedTiltDeg:0.##}°)"
            : "";

        // 도달성 판정 기준 — 현재 TCP·관절. 못 읽으면 판정 없이 진행(읽기 한 번 실패로 검사를 죽이지 않는다).
        double[]? anchor = null, joints0 = null;
        string? skipReach = reach is null ? "도달성 판정 옵션 없음" : null;
        if (reach is not null)
        {
            if (!_cobot.IsConnected) skipReach = "코봇 미연결";
            else
            {
                try
                {
                    anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(reach.Tool, ct);
                    joints0 = await _cobot.Rpc.GetActualJointPosAsync(ct: ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { skipReach = $"코봇 위치 조회 실패: {ex.Message}"; }
            }
        }

        if (skipReach is not null)
        {
            var first = order[0].C;
            var note = $"후보 {first.Label} σ {first.Cell.SigmaMm:0.00}mm 선택{FpText(order[0].E)} — 도달성 미확인({skipReach})" +
                       FpWarn(0);
            _logger.LogWarning("평탄 후보 도달성 판정 생략: {Why}", skipReach);
            Report(progress, note);
            return new FlatSelection(Select(analysis, order, 0), first, false, note);
        }

        // 설정된 자세 한계가 현재 자세조차 포함하지 않으면(미설정 기본값 등) 모든 후보가 '출발 자세 위반'으로 떨어진다 —
        // 그때는 한계 판정 대신 IK 해 존재 + 손목 여유(|J5|)·J5 부호 유지만 본다.
        var limits = reach!.Limits.Normalized();
        var start = limits.Evaluate(joints0!);
        bool usePosture = start.Feasible;
        if (!usePosture)
            Report(progress, $"⚠ 현재 자세가 자세 허용 범위 밖({start.Limiting}) — 관절 한계 없이 IK·손목 여유로만 판정합니다. " +
                             "시험 화면 ③ 카드에서 허용 범위를 실제 값으로 맞추세요.");

        var tried = new List<string>();
        int checks = Math.Min(order.Count, Math.Max(1, reach.MaxChecks));
        // 통과 자리는 MaxChecks 안에서 모두 보고, 남은 예산으로 미통과 자리를 본다.
        // 위치 제한(용접선 범위)으로 떨어진 후보는 IK 를 부르지 않으므로 예산에서 빼고 다음 후보를 더 본다.
        for (var k = 0; k < checks; k++)
        {
            ct.ThrowIfCancellationRequested();
            var (_, c, e) = order[k];
            var reason = await CheckReachAsync(c, anchor!, joints0!, reach, limits, usePosture, ct);
            if (reason is not null && reach.PositionGuard is not null && IsGuardReason(c, anchor!, reach))
                checks = Math.Min(order.Count, checks + 1);
            var line = $"후보 {k + 1} {c.Label} σ {c.Cell.SigmaMm:0.00} · 잔차 {c.Cell.ResidualMm:0.00} · " +
                       $"이동 {c.DistanceMm:0}mm · 점수 {c.Score:0.00}{FpText(e)} → {(reason is null ? "도달 가능" : $"불가: {reason}")}";
            Report(progress, line);
            if (reason is null)
            {
                var note = (c.CellIndex == analysis.BestIndex
                    ? $"σ 최소 셀 {c.Label} 선택 (최종 위치 도달 확인)"
                    : $"σ 최소 셀 {minLabel} 대신 후보 {k + 1} {c.Label} 선택 (σ {c.Cell.SigmaMm:0.00}mm, 최종 위치 도달 확인)")
                    + FpText(e) + FpWarn(k);
                return new FlatSelection(Select(analysis, order, k), c, true, note);
            }
            tried.Add($"{c.Label} {reason}");
        }

        var fail = $"도달 가능한 평탄 셀 없음 — 후보 {order.Count}개 중 {checks}개 판정 모두 불가: " +
                   string.Join(" / ", tried.Take(3)) +
                   " — AMR 정차 위치를 판재 안쪽으로 옮기거나 ROI 를 좁히세요.";
        Report(progress, fail);
        return new FlatSelection(analysis, null, true, fail);
    }

    /// <summary>시도 순서의 k 번째를 선택 셀로 바꿔 끼운다. 풋프린트 판정이 있으면 Best 좌표를 셀 중심이 아니라
    /// 판정한 자리로 바꾼다 — 이동량(Best − ROI 중심)이 그 자리를 레이저 아래로 가져오도록.</summary>
    private static CameraService.DepthGridAnalysis Select(
        CameraService.DepthGridAnalysis a, IReadOnlyList<(int RankIndex, FlatCandidate C, FootprintEval? E)> order, int k)
    {
        var sel = FlatCandidateSelector.WithSelected(a, order[k].C.CellIndex,
            k + 1 < order.Count ? order[k + 1].C.CellIndex : -1);
        return order[k].E is { } e ? sel with { Best = sel.Best with { U = e.U, V = e.V } } : sel;
    }

    /// <summary>후보 하나의 도달성 — 셀 이동 → 레이저 보정 → 틸트 여유(툴 Rx/Ry ±) 순으로 IK 를 이어 풀며
    /// 자세 한계를 본다. 가능하면 null, 불가면 사유.</summary>
    /// <summary>이 후보가 위치 제한(<see cref="FlatReachOptions.PositionGuard"/>)에 걸리는지 — IK 없이 판정.</summary>
    private static bool IsGuardReason(FlatCandidate c, double[] anchor, FlatReachOptions r)
    {
        var (pCam, pLaser) = CandidatePoses(c, anchor, r);
        return r.PositionGuard!(pCam, "") is not null || r.PositionGuard!(pLaser, "") is not null;
    }

    /// <summary>후보로 갈 때의 카메라 이동 위치·레이저 이동 위치(BASE pose).</summary>
    private static (double[] Cam, double[] Laser) CandidatePoses(FlatCandidate c, double[] anchor, FlatReachOptions r)
    {
        var camOffset = new double[6];
        ApplyAxis(camOffset, r.ImageXAxis, c.DxMm);
        ApplyAxis(camOffset, r.ImageYAxis, c.DyMm);
        var pCam = FrameMath.FromFrame(camOffset, anchor);
        return (pCam, FrameMath.FromFrame(new[] { 0.0, r.CameraToLaserShiftYmm, 0, 0, 0, 0 }, pCam));
    }

    private async Task<string?> CheckReachAsync(FlatCandidate c, double[] anchor, double[] joints0,
        FlatReachOptions r, PostureLimits limits, bool usePosture, CancellationToken ct)
    {
        var (pCam, pLaser) = CandidatePoses(c, anchor, r);

        // 위치 제한(용접선 범위)은 IK 보다 먼저 — RPC 없이 판정된다.
        if (r.PositionGuard?.Invoke(pCam, "카메라 이동") is { } camOut) return camOut;
        if (r.PositionGuard?.Invoke(pLaser, "레이저 이동") is { } laserOut) return laserOut;

        var jCam = await SolveAsync(pCam, joints0);
        if (jCam is null) return "카메라 이동 위치 IK 해 없음";
        if (Judge(joints0, jCam) is { } camWhy) return $"카메라 이동 — {camWhy}";

        var jLaser = await SolveAsync(pLaser, jCam);
        if (jLaser is null) return "레이저 이동 위치 IK 해 없음";
        if (Judge(jCam, jLaser) is { } laserWhy) return $"레이저 이동 — {laserWhy}";

        if (r.TiltMarginDeg > 0)
        {
            foreach (var (axis, name) in new[] { (3, "Rx"), (4, "Ry") })
            foreach (var sign in new[] { 1.0, -1.0 })
            {
                var rot = new double[6];
                rot[axis] = sign * r.TiltMarginDeg;
                var jTilt = await SolveAsync(FrameMath.FromFrame(rot, pLaser), jLaser);
                var tag = $"틸트 여유 툴 {name}{(sign > 0 ? "+" : "−")}{r.TiltMarginDeg:0.#}°";
                if (jTilt is null) return $"{tag} IK 해 없음";
                if (Judge(jLaser, jTilt) is { } tiltWhy) return $"{tag} — {tiltWhy}";
            }
        }
        return null;

        async Task<double[]?> SolveAsync(double[] pose, double[] reference)
        {
            try { return await _cobot.Rpc.GetInverseKinNearestAsync(pose, reference, r.Tool, user: 0, ct); }
            catch (OperationCanceledException) { throw; }
            catch (InvalidOperationException) { return null; }
        }

        string? Judge(double[] from, double[] to) => JudgeJointStep(limits, from, to, usePosture);
    }

    /// <summary>
    /// 관절 한 구간(from → to)의 판정 — 가능하면 null, 불가면 사유.
    ///
    /// 이동량·J5 부호는 <b>IK 원값</b>(현재 관절 쪽으로 감긴 해)으로 본다. <see cref="PostureLimits.CheckJointPath"/> 는
    /// 두 끝을 따로 ±360 정규화한 뒤 차이를 재므로, 한계 경계(J6 ±180) 양쪽에 걸친 2.5° 회전(−180.4 → −177.9)을
    /// −180.4 → +179.6 로 바꿔 357.5° 로 잘못 계산한다(2026-10-26 14:26 현장 — 도달 가능한 1순위 셀 탈락).
    /// 관절 한계·특이점 여유만 정규화한 값으로 본다(<see cref="PostureLimits.Evaluate"/>).
    /// </summary>
    internal static string? JudgeJointStep(PostureLimits limits, double[] from, double[] to, bool usePosture)
    {
        if (usePosture)
        {
            var target = limits.Evaluate(to);
            if (!target.Feasible)
                return $"목표 자세가 허용 범위 밖입니다 — {target.Limiting}";

            var travel = 0.0;
            for (var i = 0; i < 6; i++) travel = Math.Max(travel, Math.Abs(to[i] - from[i]));
            if (travel > limits.MaxJointTravelDeg)
                return $"관절 이동량 과다 (최대 {travel:0.0}° > 허용 {limits.MaxJointTravelDeg:0}°)";
        }
        else
        {
            var wrist = Math.Abs(to[4]);
            if (wrist < limits.WristMarginDeg)
                return $"손목 특이점 (|J5| {wrist:0.0}° < 여유 {limits.WristMarginDeg:0}°)";
        }

        // 관절 보간이 J5=0(손목 특이점)을 지나지 않으려면 양 끝 J5 부호가 같아야 한다.
        if (Math.Sign(from[4]) != Math.Sign(to[4]) || Math.Sign(to[4]) == 0)
            return $"J5 부호 반전 ({from[4]:0.0}° → {to[4]:0.0}°) — 손목 특이점 통과";
        return null;
    }

    /// <summary>툴 좌표 오프셋 이동 결과 — rc 또는 (관절 이동의) IK 실패 메시지.</summary>
    public readonly record struct ToolMoveResult(int Rc, string? Error)
    {
        public bool Ok => Rc == 0 && Error is null;
        public string Describe() => Error is not null ? $"({Error})" : $"(rc={Rc}){FairinoErrorCodes.Suffix(Rc)}";
    }

    /// <summary>
    /// 툴 좌표 오프셋 이동 — <paramref name="joint"/> 면 관절 이동(현재 관절에 가장 가까운 IK 해로 MoveJ), 아니면 직선 이동.
    /// 관절 이동은 각 축이 단조로 움직여 경로 중간에 J5=0(손목 특이점, rc=38)을 지나지 않는다. 짧은 횡이동이라
    /// TCP 궤적 편차는 무시할 수준이고 도착 자세는 같다. ④ 센터링·레이저 보정과 카메라 페이지 단계 버튼이 공유한다.
    /// 관절 이동은 속도 % 기준이 관절 최대속도라 같은 값이면 직선 이동보다 빠르다 — <paramref name="jointVelocityScale"/>
    /// 를 곱해 맞춘다(<see cref="FlatMoveSettings.JointVelocityScaleKey"/>).
    /// </summary>
    public async Task<ToolMoveResult> MoveToolOffsetAsync(double[] anchor, double[] offset, int tool, double velocity,
        bool joint, CancellationToken ct, double jointVelocityScale = 1.0)
    {
        if (!joint)
            return new(await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset, tool: tool, vel: velocity, ct: ct), null);
        try
        {
            var joints = await _cobot.Rpc.GetActualJointPosAsync(ct: ct);
            var vel = Math.Max(1.0, velocity * jointVelocityScale);
            return new(await _cobot.Rpc.MoveJByToolOffsetNearestAsync(anchor, user: 0, offset, joints,
                tool: tool, vel: vel, ct: ct), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidOperationException ex) { return new(-1, ex.Message); }
    }

    /// <summary>기준 자세와 현재 자세가 허용 오차를 넘게 다르면 설명 문자열, 같으면 null.</summary>
    private static string? PoseMismatch(double[] current, double[] reference, LaserToFlatOptions o)
    {
        double posErr = Math.Sqrt(
            Math.Pow(current[0] - reference[0], 2) + Math.Pow(current[1] - reference[1], 2) + Math.Pow(current[2] - reference[2], 2));
        double rotErr = Enumerable.Range(3, 3).Max(i => Math.Abs(WrapDeg(current[i] - reference[i])));
        return posErr > o.PoseToleranceMm || rotErr > o.PoseToleranceDeg
            ? $"위치 {posErr:0.#}mm, 자세 {rotErr:0.##}°"
            : null;
    }

    private static double WrapDeg(double d) => ((d + 180) % 360 + 360) % 360 - 180;

    /// <summary>publish=false: 이동 전 사전 검사 실패 — 스냅샷(검출 결과)은 그대로 두고 메시지만 반환.</summary>
    private LaserToFlatResult LaserFail(string msg, bool publish = true)
    {
        _logger.LogWarning("레이저 이동·측정 실패: {Msg}", msg);
        if (publish) _monitor.UpdateStage(FlatDetectionStage.Failed, msg);
        return new LaserToFlatResult(false, msg);
    }

    /// <summary>
    /// 깊이 ROI 측정 거리 — ROI 최소 깊이(가장 가까운 물체, 충돌 안전 기준) N회 샘플 평균. 유효값이 없으면 null.
    /// <see cref="MoveToDistanceAsync"/> 와 ③-1 재정렬의 최종 검증이 같은 기준을 쓴다.
    /// </summary>
    public async Task<double?> MeasureRoiDistanceAsync(DepthDistanceMoveOptions o, CancellationToken ct)
    {
        if (DepthFrameAgeMs > o.MaxFrameAgeMs) return null;   // 멈춘 프레임 — 측정 불가로 본다
        var samples = new List<int>(o.Samples);
        for (var i = 0; i < o.Samples; i++)
        {
            var mm = _camera.ComputeDepthRoiStats(o.RoiX, o.RoiY, o.RoiW, o.RoiH)?.MinMm ?? 0;
            if (mm > 0) samples.Add(mm);
            if (i < o.Samples - 1) await Task.Delay(100, ct);
        }
        return samples.Count == 0 ? null : samples.Average();
    }

    /// <summary>
    /// 깊이 ROI 측정 거리(최소 깊이 N회 샘플 평균)가 목표가 되도록 툴 광축(<see cref="DepthDistanceMoveOptions.DepthAxis"/>)
    /// 방향으로 1회 접근 이동한다. 예외를 던지지 않고 항상 결과를 반환한다(취소 포함).
    /// </summary>
    public async Task<DepthDistanceMoveResult> MoveToDistanceAsync(
        DepthDistanceMoveOptions o, Action<string>? progress, CancellationToken ct)
    {
        if (!_cobot.IsConnected)
            return DistFail("코봇 RPC 미연결");
        if (!_camera.IsConnected)
            return DistFail("카메라 미연결");
        if (_camera.LatestDepth is null)
            return DistFail("깊이 프레임 없음 — 스트림을 먼저 시작하세요.");
        if (o.RoiW <= 0 || o.RoiH <= 0)
            return DistFail("ROI 영역이 비어 있습니다.");

        try
        {
            // ── 측정: ROI 최소 깊이 N회 샘플 평균 (시퀀스 ③ 기존 방식 유지) ──
            if (DepthFrameAgeMs > o.MaxFrameAgeMs)
                return DistFail($"depth 프레임이 {DepthFrameAgeMs:0}ms 동안 갱신되지 않았습니다(한계 {o.MaxFrameAgeMs}ms) — " +
                                "카메라 스트림을 확인하세요. 움직이지 않습니다.");
            var measured = o.KnownDistanceMm ?? await MeasureRoiDistanceAsync(o, ct);
            if (measured is not { } d)
                return DistFail("유효한 깊이 측정값이 없습니다.");
            if (CheckExpectedDistance(d, o.ExpectedDistanceMm, o.ExpectedToleranceMm, o.ExpectedNearFloorMm) is { } expectedFail)
                return DistFail(expectedFail, d);
            if (CloserThanModelMm(d, o.ExpectedDistanceMm, o.ExpectedToleranceMm) is { } closerMm)
            {
                _logger.LogWarning(
                    "거리 접근: 면이 모델보다 {Closer:0}mm 가깝습니다 (측정 {D:0}mm, 기대 {E:0}±{T:0}mm) — 측정값 기준으로 정렬을 계속합니다. " +
                    "맵 캘리브레이션(도면↔맵)을 확인하세요.", closerMm, d, o.ExpectedDistanceMm, o.ExpectedToleranceMm);
                Report(progress, $"면이 모델보다 {closerMm:0}mm 가까움 — 측정값 기준으로 정렬 (캘리브레이션 확인 필요)");
            }

            double delta = d - o.TargetDistanceMm;
            Report(progress, $"거리 측정 {d:0.#}mm (목표 {o.TargetDistanceMm:0}mm, Δ={delta:+0.#;-0.#}mm)");

            if (Math.Abs(delta) > o.MaxTravelMm)
                return DistFail($"보정량 {Math.Abs(delta):0.#}mm가 한계({o.MaxTravelMm:0}mm) 초과.", d);
            if (Math.Abs(delta) < o.ToleranceMm)
                return DistOk(d, 0,
                    $"측정 {d:0.#}mm — 이미 목표 {o.TargetDistanceMm:0}mm 범위(이동 생략, 광축 툴{AxisNames[(int)o.DepthAxis]}).");

            // ── 이동: 툴 광축(전방) 방향 — d > 목표면 +Δ 전진해 거리가 목표로 줄어든다 ──
            var scale = double.IsFinite(o.ResponseScale) && o.ResponseScale is >= 0.9 and <= 1.1 ? o.ResponseScale : 1.0;
            var move = delta / scale;
            var offset = new double[6];
            ApplyAxis(offset, o.DepthAxis, move);
            var anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
            Report(progress,
                $"광축 접근: 툴{AxisNames[(int)o.DepthAxis]} 방향 {move:+0.#;-0.#}mm" +
                (scale != 1.0 ? $" (거리 변화 {delta:+0.#;-0.#}mm ÷ 응답 배율 {scale:0.000})" : "") + " → " +
                $"툴 오프셋 [{offset[0]:0.#}, {offset[1]:0.#}, {offset[2]:0.#}]");
            var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, offset,
                tool: o.Tool, vel: o.Velocity, ct: ct);
            if (rc == 112)
                return DistFail(
                    $"접근 이동 실패 (rc=112: 목표 자세 도달 불가) — 광축 매핑(툴{AxisNames[(int)o.DepthAxis]})/방향을 확인하세요.", d);
            if (rc != 0)
                return DistFail($"접근 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.", d);

            var movedAt = DateTime.UtcNow;
            await Task.Delay(o.SettleMs, ct);

            // 이동 후 새 프레임을 기다린다 — 이동 전 프레임으로 재측정하면 응답 검증이 무의미하다.
            for (var waited = 0; _camera.LastFrameAt <= movedAt && waited < 1500; waited += 50)
                await Task.Delay(50, ct);

            // 재측정(N회 평균)·실측 BASE 변위 — 광축 매핑·프레임이 맞는지 응답으로 검증한다.
            var d2 = _camera.LastFrameAt > movedAt ? await MeasureRoiDistanceAsync(o, ct) : null;
            double? actualMoved = null;
            try
            {
                var after = await _cobot.Rpc.GetTcpPoseInBaseAsync(o.Tool, ct);
                actualMoved = Math.Sqrt(Math.Pow(after[0] - anchor[0], 2) + Math.Pow(after[1] - anchor[1], 2) + Math.Pow(after[2] - anchor[2], 2));
                Report(progress,
                    $"접근 실측: BASE Δ=[{after[0] - anchor[0]:+0.#;-0.#}, {after[1] - anchor[1]:+0.#;-0.#}, " +
                    $"{after[2] - anchor[2]:+0.#;-0.#}]mm, 거리 {d:0}→{(d2 is not null ? $"{d2:0}" : "?")}mm");
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 진단 실패는 결과에 영향 없음 */ }

            if (CheckDistanceResponse(d, d2, delta, o.TargetDistanceMm, o.ToleranceMm) is { } responseFail)
                return DistFail(responseFail, d2 ?? d) with { NoResponse = true, CommandedMm = delta, ActualMovedMm = actualMoved };

            return DistOk(d2 ?? d, move,
                $"거리 접근 완료: {d:0.#}→{(d2 is not null ? $"{d2:0.#}" : "?")}mm " +
                $"(목표 {o.TargetDistanceMm:0}mm, 이동 {move:+0.#;-0.#}mm{(scale != 1.0 ? $", 응답 배율 {scale:0.000}" : "")}, " +
                $"광축 툴{AxisNames[(int)o.DepthAxis]})") with { BeforeMm = d };
        }
        catch (OperationCanceledException)
        {
            return DistFail("사용자 취소");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "거리 접근 이동 중 오류");
            return DistFail($"거리 접근 오류: {ex.Message}");
        }
    }

    private double DepthFrameAgeMs => (DateTime.UtcNow - _camera.LastFrameAt).TotalMilliseconds;

    /// <summary>응답 검증을 생략하는 최소 이동량(mm) — 이보다 작으면 depth 잡음에 묻힌다.</summary>
    internal const double ResponseCheckMinMoveMm = 10.0;

    /// <summary>이동량 대비 실제 거리 변화가 이 비율보다 작으면 응답 없음으로 본다.</summary>
    internal const double ResponseMinRatio = 0.3;

    /// <summary>
    /// 이동 전 측정이 허용 구간 밖이면 실패 사유. 구간 = [기대 − 허용폭, 기대 + 허용폭]이고,
    /// <paramref name="nearFloorMm"/> 를 주면 가까운 쪽 하한만 그 값까지 넓힌다(비대칭 — 먼 쪽은 그대로).
    /// </summary>
    internal static string? CheckExpectedDistance(double measuredMm, double? expectedMm, double toleranceMm, double? nearFloorMm = null)
    {
        if (expectedMm is not { } e || toleranceMm <= 0) return null;
        var lower = nearFloorMm is { } nf ? Math.Min(e - toleranceMm, nf) : e - toleranceMm;
        var upper = e + toleranceMm;
        if (measuredMm >= lower && measuredMm <= upper) return null;
        var range = nearFloorMm is null ? $"기대 {e:0}±{toleranceMm:0}mm" : $"허용 {lower:0}~{upper:0}mm(기대 {e:0}mm)";
        return $"측정 거리 {measuredMm:0}mm 가 {range}(검사위치 이동 접근 거리 + 카메라–툴 끝 거리) 밖입니다 — " +
               "ROI 안 다른 구조물·무효 픽셀(최소 측정거리 미만)·멈춘 프레임일 수 있어 움직이지 않습니다. ROI·카메라를 확인하세요.";
    }

    /// <summary>측정이 기대 − 허용폭보다 가까우면 모델보다 가까운 양(기대 − 측정, mm). 아니면 null.</summary>
    internal static double? CloserThanModelMm(double measuredMm, double? expectedMm, double toleranceMm)
        => expectedMm is { } e && toleranceMm > 0 && measuredMm < e - toleranceMm ? e - measuredMm : null;

    /// <summary>
    /// 광축 방향 <paramref name="commandedMm"/> 이동 뒤 거리 변화가 지령과 같은 부호·충분한 크기인지 검사한다.
    /// 지령 +면 거리가 줄어야 한다(전진). 반대로 변하거나 거의 안 변하면 광축 매핑 부호 오류·멈춘 프레임으로 본다.
    /// 단, 변화가 작아도 <b>지령과 같은 방향으로 변했고 이동 후 거리가 목표 ± 허용 안</b>이면 통과시킨다 — 이동 후 측정은
    /// 항상 새 프레임이라(호출부가 새 프레임을 기다린다) 멈춘 프레임이 아니고, 부호가 반대면 거리가 반대로 변해 여기 걸리지 않는다.
    /// 작은 이동(10 mm 남짓)은 ROI 최소 깊이의 잡음·요철(주름 교차부)에 묻힌다(실기 2026-11-14 F L4-R01C04-2 CROSS4:
    /// 10.3 mm 이동에 310.3→308 mm, 목표 300±10 안인데 실패). 통과시켜도 추가 이동은 하지 않는다.
    /// </summary>
    internal static string? CheckDistanceResponse(double beforeMm, double? afterMm, double commandedMm,
        double? targetMm = null, double toleranceMm = 0)
    {
        if (Math.Abs(commandedMm) < ResponseCheckMinMoveMm) return null;
        if (afterMm is not { } after)
            return $"광축 {commandedMm:+0.#;-0.#}mm 이동 후 유효한 깊이 측정값이 없습니다(새 프레임 없음 또는 무효 픽셀) — " +
                   "카메라 스트림·ROI 를 확인하세요. 추가 이동하지 않습니다.";
        var change = beforeMm - after;   // 줄어든 거리
        if (change * commandedMm > 0 && targetMm is { } target && toleranceMm > 0 && Math.Abs(after - target) <= toleranceMm)
            return null;
        if (change * commandedMm <= 0 || Math.Abs(change) < ResponseMinRatio * Math.Abs(commandedMm))
            return $"광축 {commandedMm:+0.#;-0.#}mm 이동했는데 거리가 {beforeMm:0}→{after:0}mm 로 기대만큼 변하지 않았습니다 — " +
                   $"광축 매핑('{Sequence.Steps.WeldSequenceSupport.DepthAxisKey}') 부호나 depth 프레임 정체를 확인하세요. 추가 이동하지 않습니다.";
        return null;
    }

    private DepthDistanceMoveResult DistFail(string msg, double? measured = null)
    {
        _logger.LogWarning("거리 접근 실패: {Msg}", msg);
        return new DepthDistanceMoveResult(false, measured, null, msg);
    }

    private DepthDistanceMoveResult DistOk(double measured, double moved, string msg)
    {
        _logger.LogInformation("거리 접근: {Msg}", msg);
        return new DepthDistanceMoveResult(true, measured, moved, msg);
    }

    private void Report(Action<string>? progress, string msg)
    {
        _logger.LogInformation("평탄 중심 정렬: {Msg}", msg);
        progress?.Invoke(msg);
    }

    private FlatCenterAlignResult FailWithResult(
        int moves, double dx, double dy, double sigma, double mean, double u, double v, string msg)
    {
        _logger.LogWarning("평탄 중심 정렬 실패: {Msg}", msg);
        if (_publishedThisRun) _monitor.UpdateStage(FlatDetectionStage.Failed, msg);
        return new FlatCenterAlignResult(false, false, moves, dx, dy, sigma, mean, u, v, msg);
    }

    private FlatCenterAlignResult Fail(string msg, int moves = 0)
    {
        _logger.LogWarning("평탄 중심 정렬 실패: {Msg}", msg);
        if (_publishedThisRun) _monitor.UpdateStage(FlatDetectionStage.Failed, msg);
        return new FlatCenterAlignResult(false, false, moves, null, null, null, null, null, null, msg);
    }

    private FlatCenterAlignResult Ok(
        CameraService.DepthFlatnessResult best, bool converged, int moves,
        double? residualX, double? residualY, string msg)
    {
        _logger.LogInformation("평탄 중심 정렬 완료: {Msg}", msg);
        return new FlatCenterAlignResult(true, converged, moves, residualX, residualY,
            best.SigmaMm, best.MeanMm, best.U, best.V, msg);
    }
}
