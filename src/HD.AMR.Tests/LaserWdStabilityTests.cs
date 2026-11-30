using HD.AMR.App.Service.Sequence.Steps;

namespace HD.AMR.Tests;

/// <summary>④⁺ 레이저 WD 안정화 — 파라미터 해석과 진동 폴백(실기 2026-11-30 08:50 L3-R02C05-1).</summary>
public class LaserWdStabilityTests
{
    private static List<(double T, double Z)> Series(params double[] z)
        => z.Select((v, i) => (i * 0.15, v)).ToList();

    [Fact]
    public void Resolve_UsesDefaultsWhenMissingOrOutOfRange()
    {
        var d = LaserWdStability.Resolve(null, null, null, null);
        Assert.Equal(0.3, d.BandMm);
        Assert.Equal(8000, d.TimeoutMs);
        Assert.True(d.VibrationFallback);
        Assert.Equal(2.0, d.FallbackMaxAmplitudeMm);

        var bad = LaserWdStability.Resolve(5, 100, false, 0.1);
        Assert.Equal(0.3, bad.BandMm);
        Assert.Equal(8000, bad.TimeoutMs);
        Assert.False(bad.VibrationFallback);
        Assert.Equal(2.0, bad.FallbackMaxAmplitudeMm);

        var ok = LaserWdStability.Resolve(0.6, 12, true, 3);
        Assert.Equal(0.6, ok.BandMm);
        Assert.Equal(12000, ok.TimeoutMs);
        Assert.Equal(3, ok.FallbackMaxAmplitudeMm);
    }

    [Theory]
    [InlineData(null, 3.0)]
    [InlineData(0.0, 0.0)]     // 0 = 종전(구간 평균 끔)
    [InlineData(5.0, 5.0)]
    [InlineData(-1.0, 3.0)]
    [InlineData(11.0, 3.0)]
    public void Resolve_AverageSec(double? raw, double expected)
        => Assert.Equal(expected, LaserWdStability.Resolve(null, null, null, null, raw).AverageSec);

    [Fact]
    public void FieldVibration_FallsBackToMedian()
    {
        // 08:49:57~08:50:00 실측 z(약 0.34s 간격 표본을 이어 붙임) — 347~350mm 를 대칭으로 오감
        var s = Series(348.98, 348.30, 349.92, 347.87, 349.85, 348.50, 348.73, 350.15, 347.34, 350.33, 348.48,
                       349.26, 348.34, 349.01, 349.64);
        var (z, why) = LaserWdStability.TryVibrationFallback(s, 2.0);
        Assert.NotNull(z);
        Assert.InRange(z!.Value, 348.5, 349.3);
        Assert.Contains("진폭", why);
    }

    [Fact]
    public void Drift_DoesNotFallBack()
    {
        // 로봇이 아직 움직이는 중 — 2초 동안 한쪽으로 3mm 흐름
        var s = Series(Enumerable.Range(0, 14).Select(i => 320.0 - i * 0.22).ToArray());
        var (z, why) = LaserWdStability.TryVibrationFallback(s, 2.0);
        Assert.Null(z);
        Assert.StartsWith("한쪽으로 흐름", why);
    }

    [Fact]
    public void LargeAmplitude_DoesNotFallBack()
    {
        var s = Series(Enumerable.Range(0, 14).Select(i => i % 2 == 0 ? 345.0 : 351.0).ToArray());
        var (z, why) = LaserWdStability.TryVibrationFallback(s, 2.0);
        Assert.Null(z);
        Assert.StartsWith("진폭 초과", why);
    }

    [Fact]
    public void TooFewSamples_DoesNotFallBack()
    {
        var (z, _) = LaserWdStability.TryVibrationFallback(Series(348, 349, 348, 349), 2.0);
        Assert.Null(z);
    }

    [Fact]
    public void OnlyRecentWindowIsUsed()
    {
        // 앞쪽의 큰 이동 잔여(330→)는 2s 창 밖 — 최근 구간은 대칭 진동
        var early = Enumerable.Range(0, 10).Select(i => 330.0 - i).ToList();
        var recent = Enumerable.Range(0, 14).Select(i => i % 2 == 0 ? 318.6 : 319.4).ToList();
        var s = early.Concat(recent).Select((v, i) => (i * 0.15, v)).ToList();
        var (z, _) = LaserWdStability.TryVibrationFallback(s, 2.0);
        Assert.NotNull(z);
        Assert.InRange(z!.Value, 318.6, 319.4);
    }
}
