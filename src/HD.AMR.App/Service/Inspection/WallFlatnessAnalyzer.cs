using HD.AMR.App.Communication;

namespace HD.AMR.App.Service.Inspection;

/// <summary>검사 순회 중 한 순간의 코봇 TCP(BASE, [x,y,z,rx,ry,rz] mm·도)와 레이저 3채널 거리(mm, 무효면 null).</summary>
public sealed record WallFlatnessSample(double[] TcpPose, double?[] Distances);

/// <summary>채널 하나의 단면 결과. <see cref="PvMm"/> = 기준 직선을 뺀 구간 중앙값 프로파일의 최고−최저.</summary>
public sealed record WallFlatnessChannelResult(
    int Channel, int Points, double InlierRatio, double SlopeDeg, double SigmaMm, double PvMm, bool Suspect)
{
    /// <summary>센서 노이즈 추정(mm) — 구간 중앙값 선에서의 흩어짐(1.4826·MAD). 굴곡은 들어가지 않는다.</summary>
    public double NoiseMm { get; init; } = double.NaN;
}

/// <summary>
/// 단면 평탄도 결과. <see cref="Valid"/>=false 면 <see cref="Reason"/> 에 사유.
/// <see cref="PvMm"/> 은 의심 표시가 없는 채널 P-V 의 중앙값(대표값), <see cref="PvMaxMm"/> 은 그중 최대.
/// </summary>
public sealed record WallFlatnessResult(
    bool Valid,
    string? Reason,
    string Direction,
    double TravelMm,
    int Samples,
    int OrientOkSamples,
    IReadOnlyList<WallFlatnessChannelResult> Channels)
{
    public IEnumerable<WallFlatnessChannelResult> GoodChannels => Channels.Where(c => !c.Suspect);

    public double? PvMm => Median(GoodChannels.Select(c => c.PvMm));
    public double? PvMaxMm => GoodChannels.Any() ? GoodChannels.Max(c => c.PvMm) : null;
    public double? SigmaMm => Median(GoodChannels.Select(c => c.SigmaMm));
    public double? SlopeDeg => Median(GoodChannels.Select(c => c.SlopeDeg));

    public static WallFlatnessResult Invalid(string reason, int samples = 0, int orientOk = 0)
        => new(false, reason, "-", 0, samples, orientOk, Array.Empty<WallFlatnessChannelResult>());

    private static double? Median(IEnumerable<double> values)
    {
        var l = values.OrderBy(v => v).ToList();
        if (l.Count == 0) return null;
        return l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;
    }
}

/// <summary>
/// 벽면 단면 평탄도 계산 — <c>tools/wall_flatness.py</c> 와 같은 방법.
///
/// 1) 레이저 점을 BASE 좌표로: P = TCP + R·[headX, headY, 거리] (R = <see cref="PoseMath.FromPose"/>, 빔 = 툴 +Z).
/// 2) 기준 자세(가장 많은 샘플이 모인 자세)에서 <c>orientTolDeg</c> 넘게 벗어난 샘플은 뺀다 — 코로게이션 경사점·교차부 회전.
/// 3) 이송 방향 = 남은 TCP 위치의 주축, 깊이 = 빔 방향 성분(+ = 로봇 쪽).
/// 4) 솎기(TCP 1mm 이동마다 1점) 뒤 채널마다 이상치를 두 단계로 뺀다 — ① 벽면 기준선(RANSAC, ±3mm 합의)에서 5mm 밖
///    (마루·교차부 윗면·다른 판·비드), ② 잘게 묶은 구간 중앙값
///    선에서 튀는 점(스파이크). 매끄러운 굴곡은 남는다(직선 3·MAD 하나로 거르면 노이즈가 작을 때 굴곡까지 버려 P-V 가 작게 나온다).
/// 5) 남은 점에 직선을 맞추고 잔차를 <c>binMm</c> 구간 중앙값으로 묶어 최고−최저 = P-V.
///
/// 측정값은 벽 굴곡 + 코봇 직선 경로 오차 + AMR 흔들림이다. 인라이어 50% 미만이거나 노이즈 2mm 초과 채널은
/// 다른 판·비드를 본 것으로 보고 <see cref="WallFlatnessChannelResult.Suspect"/> 로 표시해 대표값에서 뺀다.
/// </summary>
public static class WallFlatnessAnalyzer
{
    public const double DefaultBinMm = 25.0;
    public const double DefaultOrientTolDeg = 1.0;
    public const double MinValidMm = 150.0, MaxValidMm = 500.0;
    public const double MinTravelMm = 100.0;
    public const int MinChannelPoints = 30;
    /// <summary>솎기 간격(mm) — TCP 가 이만큼 움직여야 다음 샘플을 쓴다.</summary>
    public const double ThinMm = 1.0;
    /// <summary>벽면 기준선 찾기(RANSAC)의 합의 폭(±mm).</summary>
    public const double ConsensusMm = 3.0;
    private const int MinBinPoints = 4;
    /// <summary>큰 이상치 문턱 하한(mm) — 직선에서 이보다 멀면 다른 면을 본 점. 실제 벽 굴곡은 이보다 작다고 본다.</summary>
    public const double GrossGateMm = 5.0;
    /// <summary>스파이크 문턱 하한(mm) — 구간 중앙값 선에서 max(4·노이즈, 이 값) 밖이면 버린다.</summary>
    private const double SpikeMinCutMm = 0.5;
    private const double SuspectInlierRatio = 0.5, SuspectNoiseMm = 2.0;

    public static WallFlatnessResult Analyze(
        IReadOnlyList<WallFlatnessSample> samples,
        IReadOnlyList<(double X, double Y)> heads,
        double binMm = DefaultBinMm,
        double orientTolDeg = DefaultOrientTolDeg)
    {
        if (binMm <= 0) binMm = DefaultBinMm;
        if (orientTolDeg <= 0) orientTolDeg = DefaultOrientTolDeg;
        var usable = samples.Where(s => s.TcpPose is { Length: >= 6 } && s.TcpPose.Take(6).All(double.IsFinite)).ToList();
        if (usable.Count < MinChannelPoints)
            return WallFlatnessResult.Invalid($"샘플 부족({usable.Count})", usable.Count);

        var rots = usable.Select(s => Rotation(s.TcpPose)).ToList();
        var pos = usable.Select(s => new[] { s.TcpPose[0], s.TcpPose[1], s.TcpPose[2] }).ToList();
        var rref = ReferenceRotation(rots, pos, orientTolDeg);
        var ok = rots.Select(r => AngleDeg(rref, r) < orientTolDeg).ToArray();
        var okCount = ok.Count(b => b);
        // 솎기 — 기준 자세 샘플 중 TCP 가 ThinMm 이상 움직였을 때만 쓴다. 멈춰 촬영하는 동안 쌓인 샘플이
        // 그 자리(마루·교차부 윗면 등)에 무게를 몰아주지 않게 한다.
        var use = new bool[usable.Count];
        double[]? lastKept = null;
        for (var i = 0; i < usable.Count; i++)
        {
            if (!ok[i]) continue;
            if (lastKept is not null && Norm(Sub(pos[i], lastKept)) < ThinMm) continue;
            use[i] = true;
            lastKept = pos[i];
        }
        if (okCount < MinChannelPoints)
            return WallFlatnessResult.Invalid($"기준 자세 샘플 부족({okCount}/{usable.Count})", usable.Count, okCount);

        var beam = new[] { rref[0, 2], rref[1, 2], rref[2, 2] };
        var okPos = pos.Where((_, i) => ok[i]).ToList();
        var c0 = Mean(okPos);
        var tdir = PrincipalAxis(okPos, c0);
        var horizontal = Math.Abs(tdir[2]) < 0.3;
        if (tdir[2] < 0 && !horizontal) tdir = Neg(tdir);   // 수직: 위가 +
        if (horizontal)
        {
            var big = Math.Abs(tdir[0]) >= Math.Abs(tdir[1]) ? 0 : 1;
            if (tdir[big] < 0) tdir = Neg(tdir);              // 수평: 큰 축의 + 방향
        }
        var direction = horizontal ? "수평" : Math.Abs(tdir[2]) > 0.9 ? "수직" : "사선";
        var along = okPos.Select(p => Dot(Sub(p, c0), tdir)).ToList();
        var travel = along.Max() - along.Min();
        if (travel < MinTravelMm)
            return new WallFlatnessResult(false, $"이송 길이 부족({travel:0}mm)", direction, travel, usable.Count, okCount,
                Array.Empty<WallFlatnessChannelResult>());

        var channels = new List<WallFlatnessChannelResult>();
        for (var ch = 0; ch < Math.Min(3, heads.Count); ch++)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            for (var i = 0; i < usable.Count; i++)
            {
                if (!use[i]) continue;
                var d = usable[i].Distances;
                if (d.Length <= ch || d[ch] is not { } v || !(v > MinValidMm && v < MaxValidMm)) continue;
                var local = new[] { heads[ch].X, heads[ch].Y, v };
                var p = Add(pos[i], MulVec(rots[i], local));
                var rel = Sub(p, c0);
                xs.Add(Dot(rel, tdir));
                ys.Add(-Dot(rel, beam));
            }
            if (xs.Count < MinChannelPoints) continue;
            channels.Add(AnalyzeChannel(ch + 1, xs.ToArray(), ys.ToArray(), binMm));
        }
        if (channels.Count == 0)
            return new WallFlatnessResult(false, "유효 레이저 점 부족", direction, travel, usable.Count, okCount, channels);
        return new WallFlatnessResult(true, null, direction, travel, usable.Count, okCount, channels);
    }

    internal static WallFlatnessChannelResult AnalyzeChannel(int channel, double[] x, double[] y, double binMm)
    {
        var n = x.Length;
        // ① 큰 이상치 — 벽면 기준선(가장 많은 점이 ±ConsensusMm 안에 모이는 직선, RANSAC)에서 GrossGateMm 밖.
        //    마루·교차부 윗면(같은 자세로 30mm 넘게 떠서 본 점)·다른 판·비드가 많이 섞여도 벽면을 고른다. 실제 굴곡(수 mm)은 남긴다.
        var (k0, r0, gross) = WallLine(x, y);

        // ② 스파이크 — 잔차를 잘게(binMm/2) 묶은 구간 중앙값을 이은 선에서 튀는 점. 매끄러운 굴곡은 이 선이 따라간다.
        var fine = Math.Max(binMm / 2, 1.0);
        var refLine = BinMedians(x, r0, gross, fine, 3);
        var dev = new double[n];
        var devAbs = new List<double>(n);
        for (var i = 0; i < n; i++)
        {
            if (!gross[i] || refLine.Count == 0) continue;
            dev[i] = r0[i] - Interpolate(refLine, x[i]);
            devAbs.Add(Math.Abs(dev[i]));
        }
        var noise = devAbs.Count > 0 ? Median(devAbs) * 1.4826 : double.NaN;
        var spikeCut = Math.Max(4 * (double.IsFinite(noise) ? noise : 0), SpikeMinCutMm);
        var inl = new bool[n];
        var kept = 0;
        for (var i = 0; i < n; i++)
        {
            inl[i] = gross[i] && refLine.Count > 0 && Math.Abs(dev[i]) < spikeCut;
            if (inl[i]) kept++;
        }
        if (kept < 2) inl = gross;

        // ③ 남은 점으로 최소제곱 직선 → 잔차를 binMm 구간 중앙값으로 묶어 최고−최저.
        var (k, b) = FitLine(x, y, inl);
        var res = new double[n];
        for (var i = 0; i < n; i++) res[i] = y[i] - (k * x[i] + b);
        var inRes = res.Where((_, i) => inl[i]).ToArray();
        var mean = inRes.Average();
        var sigma = Math.Sqrt(inRes.Sum(r => (r - mean) * (r - mean)) / inRes.Length);
        var meds = BinMedians(x, res, inl, binMm, MinBinPoints).Select(t => t.Median).ToList();
        var pv = meds.Count > 0 ? meds.Max() - meds.Min() : double.NaN;
        var ratio = inl.Count(v => v) / (double)n;
        var suspect = ratio < SuspectInlierRatio || !(noise <= SuspectNoiseMm) || meds.Count < 2;
        return new WallFlatnessChannelResult(channel, n, ratio, Math.Atan(k) * 180 / Math.PI, sigma, pv, suspect)
        {
            NoiseMm = noise,
        };
    }

    /// <summary>
    /// 벽면 기준선 — 결정적 RANSAC(고정 시드): 이송 길이의 1/10 이상 떨어진 두 점으로 직선을 만들어 ±<see cref="ConsensusMm"/>
    /// 안의 점 수가 가장 많은 것을 고르고, 그 점들로 최소제곱 → <see cref="GrossGateMm"/> 안 점으로 한 번 더 맞춘다.
    /// </summary>
    internal static (double Slope, double[] Residuals, bool[] Inliers) WallLine(double[] x, double[] y)
    {
        var n = x.Length;
        var span = x.Max() - x.Min();
        var rnd = new Random(20261129);
        double bestK = 0, bestB = y.OrderBy(v => v).ElementAt(n / 2);
        var bestCount = -1;
        for (var it = 0; it < 400; it++)
        {
            int a = rnd.Next(n), c = rnd.Next(n);
            var dx = x[c] - x[a];
            if (Math.Abs(dx) < span / 10) continue;
            var k = (y[c] - y[a]) / dx;
            var b = y[a] - k * x[a];
            var cnt = 0;
            for (var i = 0; i < n; i++)
                if (Math.Abs(y[i] - (k * x[i] + b)) < ConsensusMm) cnt++;
            if (cnt > bestCount) { bestCount = cnt; bestK = k; bestB = b; }
        }
        var m = new bool[n];
        for (var i = 0; i < n; i++) m[i] = Math.Abs(y[i] - (bestK * x[i] + bestB)) < ConsensusMm;
        var (k1, b1) = FitLine(x, y, m);
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < n; i++) m[i] = Math.Abs(y[i] - (k1 * x[i] + b1)) < GrossGateMm;
            if (m.Count(v => v) < 2) break;
            (k1, b1) = FitLine(x, y, m);
        }
        var res = new double[n];
        for (var i = 0; i < n; i++) res[i] = y[i] - (k1 * x[i] + b1);
        return (k1, res, m);
    }

    /// <summary>x 를 <paramref name="width"/> 구간으로 나눠 구간마다(점 <paramref name="minPoints"/>개 이상) 중앙값 — (구간 중심, 중앙값) x 오름차순.</summary>
    internal static List<(double Center, double Median)> BinMedians(double[] x, double[] v, bool[] use, double width, int minPoints)
    {
        var bins = new SortedDictionary<int, List<double>>();
        var xmin = double.MaxValue;
        for (var i = 0; i < x.Length; i++) if (use[i] && x[i] < xmin) xmin = x[i];
        for (var i = 0; i < x.Length; i++)
        {
            if (!use[i]) continue;
            var key = (int)Math.Floor((x[i] - xmin) / width);
            if (!bins.TryGetValue(key, out var l)) bins[key] = l = new List<double>();
            l.Add(v[i]);
        }
        return bins.Where(kv => kv.Value.Count >= minPoints)
            .Select(kv => (xmin + (kv.Key + 0.5) * width, Median(kv.Value))).ToList();
    }

    /// <summary>구간 중앙값 선을 x 에서 선형 보간(양 끝 밖은 끝값).</summary>
    private static double Interpolate(List<(double Center, double Median)> line, double x)
    {
        if (x <= line[0].Center) return line[0].Median;
        if (x >= line[^1].Center) return line[^1].Median;
        int lo = 0, hi = line.Count - 1;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (line[mid].Center <= x) lo = mid; else hi = mid;
        }
        var (x0, y0) = line[lo];
        var (x1, y1) = line[hi];
        return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
    }

    private static (double K, double B) FitLine(double[] x, double[] y, bool[] use)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0; var c = 0;
        for (var i = 0; i < x.Length; i++)
        {
            if (!use[i]) continue;
            sx += x[i]; sy += y[i]; sxx += x[i] * x[i]; sxy += x[i] * y[i]; c++;
        }
        var den = c * sxx - sx * sx;
        if (c < 2 || Math.Abs(den) < 1e-12) return (0, c > 0 ? sy / c : 0);
        var k = (c * sxy - sx * sy) / den;
        return (k, (sy - k * sx) / c);
    }

    /// <summary>
    /// 기준 자세 — 후보(최대 200개) 중 허용각 안의 자세로 <b>가장 긴 거리를 이동한</b> 자세를 고른 뒤, 그 이웃의 회전을
    /// 평균해 다듬는다. 샘플 수로 고르면 코로게이션 경사점에서 촬영하느라 오래 멈춘 기운 자세가 뽑힌다(실데이터) —
    /// 평면부는 같은 자세로 길게 훑고, 경사점은 제자리에 멈춰 있다. 이동 거리가 같으면 샘플 수로 가린다.
    /// 오일러 평균은 ry≈90° 짐벌락에서 깨지므로 회전행렬로 비교한다.
    /// </summary>
    internal static double[,] ReferenceRotation(IReadOnlyList<double[,]> rots, IReadOnlyList<double[]> pos, double tolDeg)
    {
        var step = Math.Max(1, rots.Count / 200);
        var best = rots[0];
        (double Path, int Count) bestScore = (-1, -1);
        var near = new bool[rots.Count];
        for (var i = 0; i < rots.Count; i += step)
        {
            var cnt = 0;
            double path = 0;
            for (var j = 0; j < rots.Count; j++)
            {
                near[j] = AngleDeg(rots[i], rots[j]) < tolDeg;
                if (!near[j]) continue;
                cnt++;
                if (j > 0 && near[j - 1]) path += Norm(Sub(pos[j], pos[j - 1]));
            }
            if (path > bestScore.Path + 1e-6 || (Math.Abs(path - bestScore.Path) <= 1e-6 && cnt > bestScore.Count))
            {
                bestScore = (path, cnt);
                best = rots[i];
            }
        }
        // 이웃 평균(행렬 합 → 그람-슈미트 직교화). 이웃은 허용각 안이라 근사로 충분하다.
        var sum = new double[3, 3];
        foreach (var r in rots)
        {
            if (AngleDeg(best, r) >= tolDeg) continue;
            for (var a = 0; a < 3; a++)
                for (var c = 0; c < 3; c++)
                    sum[a, c] += r[a, c];
        }
        return Orthonormalize(sum) ?? best;
    }

    private static double[,]? Orthonormalize(double[,] m)
    {
        var z = new[] { m[0, 2], m[1, 2], m[2, 2] };
        var x = new[] { m[0, 0], m[1, 0], m[2, 0] };
        var zn = Norm(z);
        if (zn < 1e-9) return null;
        z = Scale(z, 1 / zn);
        x = Sub(x, Scale(z, Dot(x, z)));
        var xn = Norm(x);
        if (xn < 1e-9) return null;
        x = Scale(x, 1 / xn);
        var y = Cross(z, x);
        return new[,] { { x[0], y[0], z[0] }, { x[1], y[1], z[1] }, { x[2], y[2], z[2] } };
    }

    internal static double[,] Rotation(double[] pose)
    {
        var t = PoseMath.FromPose(new[] { 0.0, 0, 0, pose[3], pose[4], pose[5] });
        return new[,] { { t[0, 0], t[0, 1], t[0, 2] }, { t[1, 0], t[1, 1], t[1, 2] }, { t[2, 0], t[2, 1], t[2, 2] } };
    }

    /// <summary>두 회전의 사이각(°) — acos((tr(AᵀB)−1)/2).</summary>
    internal static double AngleDeg(double[,] a, double[,] b)
    {
        double tr = 0;
        for (var i = 0; i < 3; i++)
            for (var k = 0; k < 3; k++)
                tr += a[k, i] * b[k, i];
        return Math.Acos(Math.Clamp((tr - 1) / 2, -1, 1)) * 180 / Math.PI;
    }

    /// <summary>점 집합 공분산의 최대 고유벡터(거듭제곱법).</summary>
    private static double[] PrincipalAxis(IReadOnlyList<double[]> pts, double[] c)
    {
        var cov = new double[3, 3];
        foreach (var p in pts)
        {
            var d = Sub(p, c);
            for (var a = 0; a < 3; a++)
                for (var b = 0; b < 3; b++)
                    cov[a, b] += d[a] * d[b];
        }
        var v = new[] { 1.0, 0.7, 0.3 };
        for (var it = 0; it < 100; it++)
        {
            var w = MulVec(cov, v);
            var n = Norm(w);
            if (n < 1e-12) return new[] { 1.0, 0, 0 };
            v = Scale(w, 1 / n);
        }
        return v;
    }

    private static double Median(IReadOnlyCollection<double> values)
    {
        var l = values.OrderBy(v => v).ToList();
        return l.Count == 0 ? 0 : l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;
    }
    private static double Median(List<double> values) => Median((IReadOnlyCollection<double>)values);

    private static double[] Mean(IReadOnlyList<double[]> pts)
    {
        var m = new double[3];
        foreach (var p in pts) { m[0] += p[0]; m[1] += p[1]; m[2] += p[2]; }
        return Scale(m, 1.0 / pts.Count);
    }
    private static double[] MulVec(double[,] r, double[] v) => new[]
    {
        r[0, 0] * v[0] + r[0, 1] * v[1] + r[0, 2] * v[2],
        r[1, 0] * v[0] + r[1, 1] * v[1] + r[1, 2] * v[2],
        r[2, 0] * v[0] + r[2, 1] * v[1] + r[2, 2] * v[2],
    };
    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double[] Add(double[] a, double[] b) => new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
    private static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
    private static double[] Scale(double[] a, double s) => new[] { a[0] * s, a[1] * s, a[2] * s };
    private static double[] Neg(double[] a) => Scale(a, -1);
    private static double Norm(double[] a) => Math.Sqrt(Dot(a, a));
    private static double[] Cross(double[] a, double[] b) => new[]
    {
        a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0],
    };
}
