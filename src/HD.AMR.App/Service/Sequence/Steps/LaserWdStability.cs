using System.Globalization;

namespace HD.AMR.App.Service.Sequence.Steps;

/// <summary>④⁺ 레이저 WD 측정 안정화 설정 — DB 파라미터에서 읽고, 비거나 범위 밖이면 기본값.</summary>
public sealed record LaserWdStabilitySettings(
    double BandMm, int TimeoutMs, bool VibrationFallback, double FallbackMaxAmplitudeMm, double AverageSec)
{
    public static readonly LaserWdStabilitySettings Default =
        new(LaserWdStability.DefaultBandMm, (int)(LaserWdStability.DefaultTimeoutSec * 1000), true,
            LaserWdStability.DefaultMaxAmplitudeMm, LaserWdStability.DefaultAverageSec);
}

/// <summary>
/// ④⁺ 레이저 WD 측정 안정화 판정.
/// <para>기본 판정: 최근 연속 유효 샘플 3개의 최대−최소 폭이 <see cref="LaserWdStabilitySettings.BandMm"/> 미만이면 안정 — 그 평균을 쓴다.</para>
/// <para>진동 폴백(2026-11-30): 로봇은 멈춰 있는데 센서 헤드와 벽 사이가 흔들려 3채널이 함께 ±1~1.5mm 로 오르내리면
/// (실기 2026-11-30 08:50 L3-R02C05-1: TCP 변화 0.05mm 이내, z 347~350mm 를 8s 동안 반복) 3샘플 폭이 끝내 좁아지지 않는다.
/// 그럴 때 일정 시간(<see cref="FallbackAfterMs"/>) 뒤부터 최근 <see cref="FallbackWindowSec"/>s 구간이 <b>흐르지 않고(추세 없음)</b>
/// 진폭이 한도 안이면 그 구간의 <b>중앙값</b>을 쓴다. 대칭으로 흔들리는 값의 중앙값은 3샘플 평균보다 실제 거리에 가깝다.
/// 한쪽으로 흐르면(로봇이 아직 움직이는 중·센서 필터 수렴 중) 폴백하지 않는다.</para>
/// <para>구간 평균(2026-11-30): 위 판정(또는 폴백)이 '움직임이 끝났다'를 확인한 뒤, <see cref="LaserWdStabilitySettings.AverageSec"/>
/// 동안 더 재서 그 평균을 측정값으로 쓴다. 주기 3~4s·±1mm 의 느린 흔들림은 0.45s(3샘플)로는 평평해 보여 판정을 통과하고,
/// 그 순간값이 측정값이 돼 보정 이동이 흔들림을 따라 왔다 갔다 했다(실기 2026-11-30 11:17 L3-R02C09 H01:
/// −1.94mm 보정에 측정 +4.09mm, +2.15mm 보정에 −3.17mm → 잔차 −1.02mm 로 실패). 0 이면 종전(3샘플 평균).</para>
/// </summary>
public static class LaserWdStability
{
    public const string BandKey = "Sequence.Laser.Wd.StableBandMm";
    public const string TimeoutKey = "Sequence.Laser.Wd.StabilizeTimeoutSec";
    public const string FallbackKey = "Sequence.Laser.Wd.VibrationFallback";
    public const string MaxAmplitudeKey = "Sequence.Laser.Wd.FallbackMaxAmplitudeMm";
    public const string AverageKey = "Sequence.Laser.Wd.AverageSec";

    public const double DefaultBandMm = 0.3, MinBandMm = 0.05, MaxBandMm = 2.0;
    public const double DefaultTimeoutSec = 8, MinTimeoutSec = 2, MaxTimeoutSec = 30;
    public const double DefaultMaxAmplitudeMm = 2.0, MinMaxAmplitudeMm = 0.3, MaxMaxAmplitudeMm = 5.0;
    public const double DefaultAverageSec = 3.0, MinAverageSec = 0, MaxAverageSec = 10;

    /// <summary>구간 평균이 이보다 적은 유효 샘플로 끝나면 평균을 믿지 않고 판정 순간값을 쓴다.</summary>
    public const int AverageMinSamples = 5;

    /// <summary>안정 판정 윈도우 — 최근 연속 유효 샘플 수.</summary>
    public const int StableWindow = 3;

    /// <summary>이 시간(ms) 동안 기본 판정이 안 되면 폴백을 검토하기 시작한다(대기 한도가 더 짧으면 한도에서).</summary>
    public const int FallbackAfterMs = 3000;

    /// <summary>폴백 구간 길이(s)와 최소 샘플 수.</summary>
    public const double FallbackWindowSec = 2.0;
    public const int FallbackMinSamples = 8;

    /// <summary>폴백 추세 한도 — 앞·뒤 절반 평균 차이가 max(이 값, 진폭 × <see cref="TrendAmplitudeRatio"/>) 이하여야 '흐르지 않음'.</summary>
    public const double MinTrendMm = 0.5, TrendAmplitudeRatio = 0.35;

    public static LaserWdStabilitySettings Resolve(double? bandMm, double? timeoutSec, bool? fallback, double? maxAmplitudeMm,
        double? averageSec = null)
    {
        static double Pick(double? v, double lo, double hi, double def)
            => v is { } x && double.IsFinite(x) && x >= lo && x <= hi ? x : def;
        return new LaserWdStabilitySettings(
            Pick(bandMm, MinBandMm, MaxBandMm, DefaultBandMm),
            (int)Math.Round(Pick(timeoutSec, MinTimeoutSec, MaxTimeoutSec, DefaultTimeoutSec) * 1000),
            fallback ?? true,
            Pick(maxAmplitudeMm, MinMaxAmplitudeMm, MaxMaxAmplitudeMm, DefaultMaxAmplitudeMm),
            Pick(averageSec, MinAverageSec, MaxAverageSec, DefaultAverageSec));
    }

    /// <summary>DB 에서 읽는다. 실패하면 기본값.</summary>
    public static async Task<LaserWdStabilitySettings> LoadAsync(ParameterService param)
    {
        try
        {
            return Resolve(await param.GetDoubleAsync(BandKey), await param.GetDoubleAsync(TimeoutKey),
                await param.GetBoolAsync(FallbackKey), await param.GetDoubleAsync(MaxAmplitudeKey),
                await param.GetDoubleAsync(AverageKey));
        }
        catch
        {
            return LaserWdStabilitySettings.Default;
        }
    }

    /// <summary>
    /// 진동 폴백 판정. <paramref name="samples"/> = 연속 유효 샘플(시각 s, z mm, 오래된 것부터).
    /// 최근 <see cref="FallbackWindowSec"/>s 가 추세 없이 진폭 한도 안이면 (중앙값, 설명), 아니면 (null, 사유).
    /// </summary>
    public static (double? Z, string Detail) TryVibrationFallback(IReadOnlyList<(double T, double Z)> samples, double maxAmplitudeMm)
    {
        if (samples.Count == 0) return (null, "샘플 없음");
        var tEnd = samples[^1].T;
        var w = samples.Where(s => s.T >= tEnd - FallbackWindowSec).Select(s => s.Z).ToList();
        if (w.Count < FallbackMinSamples)
            return (null, $"연속 유효 샘플 {w.Count}개 < {FallbackMinSamples}");

        var half = (w.Max() - w.Min()) / 2;
        var first = w.Take(w.Count / 2).Average();
        var last = w.Skip(w.Count - w.Count / 2).Average();
        var trend = last - first;
        var trendLimit = Math.Max(MinTrendMm, half * TrendAmplitudeRatio);
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"{FallbackWindowSec:0.#}s {w.Count}샘플, 진폭 ±{half:0.##}mm(한도 ±{maxAmplitudeMm:0.##}), 추세 {trend:+0.##;-0.##}mm(한도 ±{trendLimit:0.##})");
        if (half > maxAmplitudeMm) return (null, "진폭 초과 — " + detail);
        if (Math.Abs(trend) > trendLimit) return (null, "한쪽으로 흐름 — " + detail);
        return (Median(w), detail);
    }

    internal static double Median(IReadOnlyList<double> v)
    {
        var s = v.OrderBy(x => x).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }
}
