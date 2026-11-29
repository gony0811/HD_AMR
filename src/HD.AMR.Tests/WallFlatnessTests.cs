using HD.AMR.App.Service.Inspection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HD.AMR.Tests;

/// <summary>
/// 벽면 평탄도 — 합성 데이터. 툴 자세 (0, 90°, 0) 이면 빔(툴 +Z) = BASE +X, 헤드 오프셋 (hx, hy) 는 BASE (0, hy, −hx) 로 놓인다.
/// 벽은 X = 1300 + f(y, z) 평면 근처, TCP 는 X=1000 에서 Y 또는 Z 로 이송한다.
/// </summary>
public class WallFlatnessTests
{
    private static readonly (double X, double Y)[] Heads = { (15.7, -129.1), (32.2, -158.4), (-0.3, -158.5) };

    private static List<WallFlatnessSample> Scan(Func<double, double, double> wallX, bool vertical = false,
        double noise = 0.1, int n = 2000, double from = -500, double to = 500, int seed = 1, double ry = 90)
    {
        var rnd = new Random(seed);
        var list = new List<WallFlatnessSample>();
        for (var i = 0; i < n; i++)
        {
            var s = from + (to - from) * i / (n - 1);
            double ty = vertical ? 0 : s, tz = vertical ? 800 + s : 800;
            var d = new double?[3];
            for (var ch = 0; ch < 3; ch++)
            {
                var (hx, hy) = Heads[ch];
                var (sy, sz) = (ty + hy, tz - hx);
                d[ch] = wallX(sy, sz) - 1000 + (rnd.NextDouble() - 0.5) * 2 * noise;
            }
            list.Add(new WallFlatnessSample(new[] { 1000, ty, tz, 0, ry, 0 }, d));
        }
        return list;
    }

    [Fact]
    public void 평평한_벽의_볼록_1_5mm_를_P_V_로_잡는다()
    {
        var r = WallFlatnessAnalyzer.Analyze(Scan((y, _) => 1300 - 1.5 * Math.Exp(-y * y / (2 * 60.0 * 60.0))), Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.Equal("수평", r.Direction);
        Assert.InRange(r.TravelMm, 990, 1010);
        Assert.Equal(3, r.Channels.Count);
        Assert.All(r.Channels, c => Assert.False(c.Suspect));
        Assert.InRange(r.PvMm!.Value, 1.2, 1.8);
    }

    [Fact]
    public void 기울어진_벽은_기울기로_빠지고_굴곡은_0()
    {
        var r = WallFlatnessAnalyzer.Analyze(Scan((y, _) => 1300 + 0.005 * y), Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.InRange(Math.Abs(r.SlopeDeg!.Value), 0.27, 0.30);
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
    }

    [Fact]
    public void 수직_이송은_수직으로_판정()
    {
        var r = WallFlatnessAnalyzer.Analyze(Scan((_, z) => 1300, vertical: true), Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.Equal("수직", r.Direction);
        Assert.True(r.PvMm < 0.3);
    }

    [Fact]
    public void 기운_자세_샘플은_빼고_계산한다()
    {
        var samples = Scan((_, _) => 1300);
        // 코로게이션 경사점처럼 20° 기운 자세 + 엉뚱한 거리 — 기준 자세가 아니라 빠져야 한다.
        samples.AddRange(Scan((_, _) => 1340, n: 600, ry: 110, seed: 2));
        var r = WallFlatnessAnalyzer.Analyze(samples, Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.Equal(2000, r.OrientOkSamples);
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
    }

    [Fact]
    public void 기운_자세로_오래_멈춰도_기준_자세는_길게_훑은_평면_자세()
    {
        // 평면부 600 샘플을 훑고, 경사점(20° 기움)에서 촬영하느라 같은 자리에 1500 샘플 멈춰 있다.
        var samples = Scan((_, _) => 1300, n: 600, from: -170, to: 170);
        samples.AddRange(Enumerable.Range(0, 1500).Select(_ =>
            new WallFlatnessSample(new[] { 1000.0, 170, 800, 0, 110, 0 }, new double?[] { 340, 341, 342 })));
        var r = WallFlatnessAnalyzer.Analyze(samples, Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.Equal(600, r.OrientOkSamples);
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
    }

    [Fact]
    public void 같은_자세로_떠서_본_마루_윗면과_촬영_정지는_벽면을_끌지_않는다()
    {
        // 340mm 피치, 양 끝 60mm 는 마루 윗면(36mm 가까움) — 툴은 같은 자세로 떠서 지나가고, 마루 위에서 오래 멈춰 촬영한다.
        Func<double, double, double> wall = (y, _) => Math.Abs(y) > 110 ? 1300 - 36 : 1300;
        var samples = Scan(wall, n: 700, from: -170, to: 170);
        foreach (var yStop in new[] { -150.0, 150.0 })
            samples.AddRange(Enumerable.Range(0, 800).Select(k =>
                Scan(wall, n: 2, from: yStop, to: yStop + 0.01, seed: k)[0]));
        var r = WallFlatnessAnalyzer.Analyze(samples, Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.True(Math.Abs(r.SlopeDeg!.Value) < 0.1, $"기울기 {r.SlopeDeg}");
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
    }

    [Fact]
    public void 튀는_점은_이상치로_빠진다()
    {
        var samples = Scan((_, _) => 1300);
        // 7 샘플마다 65mm 튐(솎기 뒤 약 1/7).
        for (var i = 0; i < samples.Count; i += 7)
            samples[i] = samples[i] with { Distances = samples[i].Distances.Select(d => d - 65).ToArray() };
        var r = WallFlatnessAnalyzer.Analyze(samples, Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
        Assert.All(r.Channels, c => Assert.InRange(c.InlierRatio, 0.8, 0.92));
    }

    [Fact]
    public void 다른_면을_보는_채널은_의심으로_대표값에서_뺀다()
    {
        var samples = Scan((_, _) => 1300);
        var rnd = new Random(3);
        for (var i = 0; i < samples.Count; i++)   // CH1 만 계속 크게 흔들린다
            samples[i].Distances[0] = 300 + rnd.NextDouble() * 60;
        var r = WallFlatnessAnalyzer.Analyze(samples, Heads);
        Assert.True(r.Valid, r.Reason);
        Assert.True(r.Channels.Single(c => c.Channel == 1).Suspect);
        Assert.True(r.PvMm < 0.3, $"P-V {r.PvMm}");
    }

    [Fact]
    public void 이송이_짧으면_계산하지_않는다()
    {
        var r = WallFlatnessAnalyzer.Analyze(Scan((_, _) => 1300, from: 0, to: 50), Heads);
        Assert.False(r.Valid);
        Assert.Contains("이송", r.Reason);
    }

    [Fact]
    public async Task TASK_행과_묶음_행을_CSV_에_남긴다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new WallFlatnessService(dir, () => Heads, NullLogger<WallFlatnessService>.Instance);
            Func<double, double, double> wall = (y, _) => 1300 - 1.5 * Math.Exp(-y * y / (2 * 60.0 * 60.0));
            // 두 피치(각 340mm) — 묶음으로 이으면 680mm.
            var t1 = await svc.RecordTaskAsync(new("J1", Guid.NewGuid(), "W1", "B1", "LINE", false),
                Scan(wall, from: -340, to: 0, n: 700));
            var t2 = await svc.RecordTaskAsync(new("J2", null, "W1", "B1", "LINE", false),
                Scan(wall, from: 0, to: 340, n: 700, seed: 5));
            Assert.True(t1!.Valid && t2!.Valid);
            var b = await svc.FlushBundleAsync("B1");
            Assert.NotNull(b);
            Assert.InRange(b!.TravelMm, 670, 690);
            Assert.InRange(b.PvMm!.Value, 1.2, 1.8);
            Assert.Null(await svc.FlushBundleAsync("B1"));   // 두 번 마감하지 않는다

            var lines = File.ReadAllLines(svc.FilePathFor(DateTime.Now));
            Assert.Equal(WallFlatnessService.CsvHeader, lines[0].TrimStart('﻿'));
            Assert.Equal(4, lines.Length);
            var cols = WallFlatnessService.CsvHeader.Split(',').Length;
            Assert.All(lines.Skip(1), l => Assert.Equal(cols, l.Split(',').Length));
            Assert.Contains(",bundle,B1,J1|J2,", lines[3]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task 다른_묶음_TASK_가_오면_앞_묶음을_마감한다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new WallFlatnessService(dir, () => Heads, NullLogger<WallFlatnessService>.Instance);
            await svc.RecordTaskAsync(new("J1", null, "W1", "B1", "LINE", false), Scan((_, _) => 1300));
            await svc.RecordTaskAsync(new("J2", null, "W1", "B2", "LINE", false), Scan((_, _) => 1300));
            var lines = File.ReadAllLines(svc.FilePathFor(DateTime.Now));
            Assert.Contains(lines, l => l.Contains(",bundle,B1,") && l.Contains("다음 묶음 시작으로 마감"));
            Assert.DoesNotContain(lines, l => l.Contains(",bundle,B2,"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
