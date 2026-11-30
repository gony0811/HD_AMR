using System.Globalization;
using HD.AMR.App.Communication;

namespace HD.AMR.App.Service.Sequence.Steps;

/// <summary>
/// 용접선 범위(용접선 방향) — 평탄면 탐색·레이저 중심 보정·피치 이동·Peak·Bead 센터링이 TCP 를 용접선(묶음이면 묶음 전체)
/// 시작~끝 밖으로 옮기지 않게 이동 전에 목표 위치를 본다.
/// <para>실기 2026-11-30 22:40 SL L2-R01C06 묶음 점2: 점2 = 용접선 끝(509mm, SM 쪽 꺾인 선 근처)에서 평탄면 탐색 재시도가
/// 끝점보다 SM 쪽으로 ~104mm 더 올라가 틸트 보정 회전 중 SM 벽과 부딪힐 뻔해 EMO.</para>
/// <para>용접선 방향 좌표 s = (P − 기준점)·d 만 본다(d = ② 가 남긴 용접선 방향 BASE 단위벡터). 기준점은 점1 을 실측했으면
/// 비드1 센터링 자세(실제 용접선 시작), 아니면 도면 용접선 점 S — 도면 기준은 맵 위치 오차·가장 가까운 Peak 선택만큼
/// <see cref="StartToleranceKey"/> 를 더 준다. 허용 범위 = [−여유, L·(1+피치 배율 허용) + 여유] (피치 방향 −1 이면 뒤집음).
/// 용접선과 직각 방향은 보지 않는다 — 카메라·레이저 오프셋 때문에 TCP 가 용접선 옆 ~200mm 에 서는 것이 정상이다.</para>
/// </summary>
/// <param name="ShiftBase">판정 전에 위치에서 뺄 BASE 벡터 [mm] — depth 카메라 센터 평행이동으로 TCP 가 카메라 시야 중심에서
/// 비켜 서 있을 때(도면 기준일 때만). 가로 정렬을 하면 이 이동은 용접선과 직각이라 영향이 없지만, 가로 정렬 없이(J6 −180°)
/// 수평 용접선을 보면 용접선 방향으로 ~200mm 다(실기 2026-12-01 02:42 SM L2-R01C05-2: Peak1 센터링 목표 −272mm 로 거부,
/// 카메라가 보는 자리는 −69mm).</param>
public sealed record SeamCorridor(double[] Origin, double[] Dir, double MinMm, double MaxMm, double LengthMm, string Basis,
    double[]? ShiftBase = null)
{
    /// <summary>depth 카메라 센터 평행이동으로 TCP 를 옮긴 BASE 벡터(double[3]) — 이번 실행에서 그 이동을 했으면 있다.</summary>
    public const string CameraShiftBaseBagKey = "seamCorridor.cameraShiftBase";

    /// <summary>툴 오프셋 이동 <paramref name="toolOffset"/>(자세 <paramref name="pose"/>)의 BASE 병진 벡터.</summary>
    public static double[] ShiftInBase(double[] pose, double[] toolOffset)
    {
        var to = FrameMath.FromFrame(new[] { toolOffset[0], toolOffset[1], toolOffset[2], 0, 0, 0 }, pose);
        return new[] { to[0] - pose[0], to[1] - pose[1], to[2] - pose[2] };
    }

    public const string EnabledKey = "Sequence.SeamCorridor.Enabled";
    public const string MarginKey = "Sequence.SeamCorridor.MarginMm";
    public const string StartToleranceKey = "Sequence.SeamCorridor.MapToleranceMm";

    public const double DefaultMarginMm = 50, MinMarginMm = 0, MaxMarginMm = 300;
    public const double DefaultMapToleranceMm = 150, MinMapToleranceMm = 0, MaxMapToleranceMm = 500;

    public static IEnumerable<(string Name, string Value, string Desc)> SeedDefaults() =>
    [
        (EnabledKey, "true",
            "용접선 범위 제한 — 평탄면 탐색·레이저 중심 보정·피치 이동·Peak/Bead 센터링이 TCP 를 용접선(묶음이면 묶음 전체) 시작~끝 밖으로 " +
            "옮기지 않는다(용접선 방향만, 이동 전 판정). 평탄면 탐색은 범위 밖 후보를 건너뛰고, 나머지는 움직이지 않고 실패한다. 비우면 true."),
        (MarginKey, DefaultMarginMm.ToString(CultureInfo.InvariantCulture),
            "용접선 범위 여유 [mm] — 점1 실측 뒤(비드1 센터링 자세 기준) 용접선 시작·끝 밖으로 이만큼까지 허용. 0~300, 비거나 밖이면 50."),
        (StartToleranceKey, DefaultMapToleranceMm.ToString(CultureInfo.InvariantCulture),
            "용접선 범위 도면 오차 [mm] — 점1 실측 전(도면 용접선 점 기준)에는 여유에 이만큼 더 준다(맵 위치 오차·가장 가까운 Peak). " +
            "0~500, 비거나 밖이면 150."),
    ];

    /// <summary>피치 배율 허용(<see cref="BundleTeach.MaxPitchScaleDeviation"/>) — 실측 피치가 도면보다 길 수 있다.</summary>
    internal const double LengthSlack = BundleTeach.MaxPitchScaleDeviation;

    /// <summary>용접선 방향 좌표 [mm].</summary>
    public double AlongMm(IReadOnlyList<double> p)
    {
        double sx = 0, sy = 0, sz = 0;
        if (ShiftBase is { Length: 3 } sb) (sx, sy, sz) = (sb[0], sb[1], sb[2]);
        return (p[0] - sx - Origin[0]) * Dir[0] + (p[1] - sy - Origin[1]) * Dir[1] + (p[2] - sz - Origin[2]) * Dir[2];
    }

    /// <summary>위치 <paramref name="p"/>(BASE, [x,y,z,…])가 범위 밖이면 사유, 안이면 null.</summary>
    public string? Check(IReadOnlyList<double> p, string what)
    {
        var s = AlongMm(p);
        if (s >= MinMm && s <= MaxMm) return null;
        var over = s > MaxMm ? s - MaxMm : MinMm - s;
        return $"{what} 목표가 용접선 범위 밖 — 용접선 방향 {s:+0;-0}mm (허용 {MinMm:+0;-0}~{MaxMm:+0;-0}mm, {over:0}mm 초과, " +
               $"용접선 {LengthMm:0}mm, 기준 {Basis})";
    }

    /// <summary>툴 오프셋 이동(<paramref name="anchor"/> 기준 <paramref name="toolOffset"/>)의 목표 위치를 판정한다.</summary>
    public string? CheckToolOffset(double[] anchor, double[] toolOffset, string what)
        => Check(FrameMath.FromFrame(toolOffset, anchor), what);

    /// <summary>
    /// 순수 계산 — 범위를 만든다. 방향·길이·기준점이 없으면 null(제한 없음).
    /// </summary>
    /// <param name="measuredOrigin">점1 실측 자세(비드1 센터링) 위치 — 있으면 이것을 기준으로 여유만 준다.</param>
    /// <param name="mapOrigin">도면 용접선 점 S — 실측이 없을 때 기준(여유 + 도면 오차).</param>
    /// <param name="pitchDir">+1 = 점2 가 끝점 쪽, −1 = 반대쪽.</param>
    internal static SeamCorridor? Build(double[]? dir, double lengthMm, double[]? measuredOrigin, double[]? mapOrigin,
        int pitchDir, double marginMm, double mapToleranceMm)
    {
        if (dir is not { Length: >= 3 } || !(lengthMm > 0) || !double.IsFinite(lengthMm)) return null;
        var n = Math.Sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
        if (!(n > 1e-9)) return null;
        var d = new[] { dir[0] / n, dir[1] / n, dir[2] / n };

        double[] origin;
        double m;
        string basis;
        if (measuredOrigin is { Length: >= 3 })
            (origin, m, basis) = (measuredOrigin.Take(3).ToArray(), marginMm, "점1 실측");
        else if (mapOrigin is { Length: >= 3 })
            (origin, m, basis) = (mapOrigin.Take(3).ToArray(), marginMm + mapToleranceMm, "도면 용접선 점");
        else return null;

        var far = lengthMm * (1 + LengthSlack);
        return pitchDir < 0
            ? new SeamCorridor(origin, d, -far - m, m, lengthMm, basis)
            : new SeamCorridor(origin, d, -m, far + m, lengthMm, basis);
    }

    /// <summary>
    /// 지금 컨텍스트의 범위. 끄여 있거나(파라미터) 재료(② 용접선 방향, 용접선 길이, 기준점)가 없으면 null — 제한 없이 종전대로.
    /// 묶음 리더(묶음 살아 있음)면 묶음 첫 시작점 → 점2(마지막 끝점) 길이, 아니면 이 용접선 길이.
    /// </summary>
    public static async Task<SeamCorridor?> ResolveAsync(SequenceContext context, ParameterService param)
    {
        double? marginRaw = null, tolRaw = null;
        bool? enabled = null;
        int pitchDir = 1;
        try
        {
            enabled = await param.GetBoolAsync(EnabledKey);
            marginRaw = await param.GetDoubleAsync(MarginKey);
            tolRaw = await param.GetDoubleAsync(StartToleranceKey);
            pitchDir = await WeldSequenceSupport.GetSignAsync(param, WeldSequenceSupport.PitchDirKey);
        }
        catch { /* DB 미준비 — 기본값 */ }
        if (enabled == false) return null;

        var dir = context.Bag.TryGetValue(WeldSequenceSupport.SeamDirBaseBagKey, out var sd) && sd is double[] { Length: 3 } v ? v : null;
        var measured = context.Bag.TryGetValue(WeldSequenceSupport.Bead1CenteredPoseBagKey, out var bp) && bp is double[] { Length: 6 } b ? b : null;
        var map = context.Bag.TryGetValue(WeldSequenceSupport.InspectAnchorSeamPointBagKey, out var sp) && sp is double[] { Length: >= 3 } s ? s : null;
        var corridor = Build(dir, LengthOf(context), measured, map, pitchDir,
            Pick(marginRaw, MinMarginMm, MaxMarginMm, DefaultMarginMm),
            Pick(tolRaw, MinMapToleranceMm, MaxMapToleranceMm, DefaultMapToleranceMm));
        // 점1 실측 기준(비드1 센터링 자세)은 카메라 평행이동이 이미 들어간 TCP 라 그대로 비교한다. 도면 점 기준일 때만 뺀다.
        if (corridor is not null && measured is null
            && context.Bag.TryGetValue(CameraShiftBaseBagKey, out var cs) && cs is double[] { Length: 3 } shift)
            corridor = corridor with { ShiftBase = shift };
        return corridor;
    }

    /// <summary>용접선 길이 [mm] — 묶음 리더면 묶음 첫 시작점 → 점2, 아니면 이 용접선. 모르면 0.</summary>
    internal static double LengthOf(SequenceContext context)
    {
        if (BundleTeach.IsActive(context)
            && context.Bag.TryGetValue(BundleTeach.FirstStartKey, out var f) && f is double[] { Length: 3 } first
            && context.Bag.TryGetValue(BundleTeach.Point2Key, out var p) && p is double[] { Length: 3 } p2)
            return DistMm(first, p2);
        return context.SeamStartW is { Length: 3 } a && context.SeamEndW is { Length: 3 } e ? DistMm(a, e) : 0;
    }

    /// <summary>맵 좌표(m) 두 점 거리 [mm].</summary>
    private static double DistMm(double[] a, double[] b)
        => 1000.0 * Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2]));

    private static double Pick(double? v, double lo, double hi, double def)
        => v is { } x && double.IsFinite(x) && x >= lo && x <= hi ? x : def;
}
