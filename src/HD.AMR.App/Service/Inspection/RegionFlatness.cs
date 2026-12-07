using System.Globalization;
using System.Text;
using HD.AMR.App.Communication;
using HD.AMR.App.Data;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service.Inspection;

/// <summary>
/// 구역 평탄도의 측정점 하나 — 기준 자세(중앙)의 툴 좌표에서 본 레이저 점의 위치(X, Y, mm)와 그 자리의 면 깊이
/// (기준 자세 평면에서 빔 방향으로 면까지의 거리, mm — 클수록 멀다).
/// </summary>
public sealed record RegionFlatnessObs(int Position, int Channel, double X, double Y, double Depth);

/// <summary>측정점 하나의 결과 — 맞춘 평면에서 벗어난 양(mm, + = 평면보다 멀다 = 들어감).</summary>
public sealed record RegionFlatnessResidual(int Position, int Channel, double X, double Y, double DeviationMm);

/// <summary>
/// 구역 평탄도 결과. <see cref="PvMm"/> = 전체 측정점 편차의 최고−최저, <see cref="PositionPvMm"/> = 자리별 평균 편차의 최고−최저.
/// <see cref="CenterMinusCornersMm"/> = 중앙 자리 편차 − 모서리 자리 편차의 평균(+ = 가운데가 들어감, − = 가운데가 나옴).
/// </summary>
public sealed record RegionFlatnessResult(
    bool Valid,
    string? Reason,
    double PvMm,
    double RmsMm,
    double PositionPvMm,
    double? CenterMinusCornersMm,
    double TiltXDeg,
    double TiltYDeg,
    IReadOnlyList<double> PositionDeviationMm,
    IReadOnlyList<double> ChannelBiasMm,
    IReadOnlyList<RegionFlatnessResidual> Residuals)
{
    public static RegionFlatnessResult Invalid(string reason)
        => new(false, reason, double.NaN, double.NaN, double.NaN, null, double.NaN, double.NaN,
            Array.Empty<double>(), Array.Empty<double>(), Array.Empty<RegionFlatnessResidual>());
}

/// <summary>
/// 구역 평탄도 계산(순수 함수) — 여러 자리에서 잰 레이저 점들을 평면 하나에 맞추고 벗어난 양을 낸다.
/// <para>
/// 모델: 깊이 = a + b·X + c·Y + (채널별 영점 차). 레이저 헤드마다 영점이 조금씩 달라 그대로 맞추면 그 차이가
/// 굴곡으로 보인다. 툴 자세를 바꾸지 않고 옮겨 가며 재므로 채널별 영점 차는 자리와 무관한 상수다 — 미지수로 함께 푼다
/// (첫 채널 기준). 그래서 남는 편차는 면의 굴곡(과 로봇 이동 오차)뿐이다.
/// </para>
/// </summary>
public static class RegionFlatnessAnalyzer
{
    /// <summary>자리 수 최소 — 평면 3 + 채널 영점 2 를 풀고 편차를 남기려면 자리가 넉넉해야 한다.</summary>
    public const int MinPositions = 4;

    /// <param name="obs">측정점들.</param>
    /// <param name="centerPosition">중앙 자리 번호(가운데−모서리 비교용). 없으면 −1.</param>
    public static RegionFlatnessResult Analyze(IReadOnlyList<RegionFlatnessObs> obs, int centerPosition = 0)
    {
        if (obs.Any(o => !double.IsFinite(o.X) || !double.IsFinite(o.Y) || !double.IsFinite(o.Depth)))
            return RegionFlatnessResult.Invalid("측정값에 숫자가 아닌 값이 있습니다.");
        var positions = obs.Select(o => o.Position).Distinct().OrderBy(p => p).ToList();
        if (positions.Count < MinPositions)
            return RegionFlatnessResult.Invalid($"측정 자리 {positions.Count}곳 — {MinPositions}곳 이상 필요합니다.");
        var channels = obs.Select(o => o.Channel).Distinct().OrderBy(c => c).ToList();
        int n = 3 + (channels.Count - 1);
        if (obs.Count <= n)
            return RegionFlatnessResult.Invalid($"측정점 {obs.Count}개 — 미지수 {n}개보다 많아야 합니다.");

        // 정규방정식 AᵀA·w = Aᵀd. 열: 1, X, Y, [채널 2..] 지시값.
        var ata = new double[n, n];
        var atd = new double[n];
        var row = new double[n];
        foreach (var o in obs)
        {
            Fill(row, o, channels);
            for (int i = 0; i < n; i++)
            {
                atd[i] += row[i] * o.Depth;
                for (int j = 0; j < n; j++) ata[i, j] += row[i] * row[j];
            }
        }
        var w = Solve(ata, atd);
        if (w is null)
            return RegionFlatnessResult.Invalid("평면을 맞출 수 없습니다 — 측정 자리가 한 줄로 늘어서 있거나 한 채널만 유효합니다.");

        var residuals = new List<RegionFlatnessResidual>(obs.Count);
        foreach (var o in obs)
        {
            Fill(row, o, channels);
            double fit = 0;
            for (int i = 0; i < n; i++) fit += row[i] * w[i];
            residuals.Add(new RegionFlatnessResidual(o.Position, o.Channel, o.X, o.Y, o.Depth - fit));
        }

        var dev = residuals.Select(r => r.DeviationMm).ToList();
        double pv = dev.Max() - dev.Min();
        double rms = Math.Sqrt(dev.Sum(v => v * v) / dev.Count);
        var posDev = positions.Select(p => residuals.Where(r => r.Position == p).Average(r => r.DeviationMm)).ToList();
        double posPv = posDev.Max() - posDev.Min();
        double? centerMinusCorners = null;
        int ci = positions.IndexOf(centerPosition);
        if (ci >= 0 && positions.Count >= 2)
            centerMinusCorners = posDev[ci] - posDev.Where((_, i) => i != ci).Average();

        var bias = new double[channels.Count];
        for (int k = 1; k < channels.Count; k++) bias[k] = w[2 + k];
        return new RegionFlatnessResult(true, null, pv, rms, posPv, centerMinusCorners,
            Math.Atan(w[1]) * 180.0 / Math.PI, Math.Atan(w[2]) * 180.0 / Math.PI, posDev, bias, residuals);
    }

    private static void Fill(double[] row, RegionFlatnessObs o, List<int> channels)
    {
        Array.Clear(row);
        row[0] = 1; row[1] = o.X; row[2] = o.Y;
        int k = channels.IndexOf(o.Channel);
        if (k >= 1) row[2 + k] = 1;
    }

    /// <summary>가우스 소거(부분 피벗). 특이하면 null.</summary>
    private static double[]? Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] = a[i, j]; m[i, n] = b[i]; }
        for (int c = 0; c < n; c++)
        {
            int p = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
            if (Math.Abs(m[p, c]) < 1e-9) return null;
            if (p != c) for (int j = 0; j <= n; j++) (m[c, j], m[p, j]) = (m[p, j], m[c, j]);
            for (int r = 0; r < n; r++)
            {
                if (r == c) continue;
                double f = m[r, c] / m[c, c];
                if (f == 0) continue;
                for (int j = c; j <= n; j++) m[r, j] -= f * m[c, j];
            }
        }
        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
        return x;
    }
}

/// <summary>구역 평탄도 측정 옵션.</summary>
public sealed class RegionFlatnessOptions
{
    /// <summary>
    /// 잴 자리들 — 시작 자세(중앙)에서 툴 X·Y 로 옮길 거리(mm). 시작 자세 자체는 늘 맨 처음과 맨 끝에 잰다.
    /// 비우면 ±150mm 네 모서리.
    /// </summary>
    public IReadOnlyList<(double X, double Y)> Points { get; set; } = RegionFlatnessRoutine.Corners(150, 150);
    public int SamplesPerPoint { get; set; } = 10;
    public int SampleIntervalMs { get; set; } = 100;
    public int SettleMs { get; set; } = 500;
    public int StabilizeTimeoutMs { get; set; } = 5000;
    public double VelPct { get; set; } = 5;
    public int Tool { get; set; } = 1;
}

/// <summary>한 번의 구역 평탄도 측정 결과 — 계산 결과와 자리 이름, 끝에서 다시 잰 중앙값과의 차이.</summary>
public sealed record RegionFlatnessRun(
    bool Success,
    string Message,
    RegionFlatnessResult? Result,
    IReadOnlyList<string> PositionNames,
    double? CenterRepeatMm,
    bool ReturnedToStart,
    string? CsvPath)
{
    public static RegionFlatnessRun Fail(string message, bool returned = true)
        => new(false, message, null, Array.Empty<string>(), null, returned, null);
}

/// <summary>수동 측정의 한 자리 — 그때의 TCP 자세(베이스)와 레이저 3채널 중앙값(mm, 범위 밖이면 null).</summary>
public sealed record RegionFlatnessManualPoint(int Number, double[] Pose, double?[] Distances);

/// <summary>
/// 구역 평탄도 측정 루틴 — 지금 자세(평탄면 정렬·거리 조정을 마친 중앙)를 기준으로, 툴 자세를 그대로 둔 채
/// 툴 X/Y 로 옮겨 가며 <b>중앙 → 모서리 4곳 → 중앙</b>에서 레이저 3채널을 재고, 모은 점들을 평면 하나에 맞춰
/// 벗어난 양(<see cref="RegionFlatnessAnalyzer"/>)을 낸다. 끝나면 시작 자세로 돌아온다.
/// <para>
/// 결과는 앱 로그와 로그 폴더의 <c>region-flatness-YYYY-MM-DD.csv</c> 에 남긴다. ACS 없이 Laser 화면에서 실행한다.
/// </para>
/// <para>
/// <b>한계.</b> 레이저가 주름·비드에 걸린 자리는 그대로 굴곡으로 잡힌다 — 다섯 자리가 모두 평평한 면에 놓이게 거리를 정할 것.
/// 로봇이 300mm 옮겨 가며 생기는 직선 오차(수 0.1mm)도 편차에 들어간다. 끝의 중앙 재측정값 차이가 그 크기의 참고가 된다.
/// </para>
/// </summary>
public sealed class RegionFlatnessRoutine
{
    public const string CsvHeader =
        "date,time,samples,pvMm,rmsMm,positionPvMm,centerMinusOthersMm,tiltXDeg,tiltYDeg,centerRepeatMm," +
        "devCenter,p1X,p1Y,dev1,p2X,p2Y,dev2,p3X,p3Y,dev3,p4X,p4Y,dev4," +
        "biasCh2,biasCh3,points,anchorX,anchorY,anchorZ,anchorRx,anchorRy,anchorRz,note";

    /// <summary>한 번에 잴 수 있는 자리 수(시작 자세 제외).</summary>
    public const int MaxPoints = 4;

    /// <summary>자리 하나의 이동 한계(mm) — 입력 실수로 멀리 가지 않게 막는다.</summary>
    public const double MaxOffsetMm = 400;

    private readonly CobotService _cobot;
    private readonly LaserDisplacementSensorService _laser;
    private readonly ILogger<RegionFlatnessRoutine> _logger;
    private readonly string _dir;

    public RegionFlatnessRoutine(CobotService cobot, LaserDisplacementSensorService laser, ILogger<RegionFlatnessRoutine> logger)
    {
        _cobot = cobot;
        _laser = laser;
        _logger = logger;
        _dir = Path.Combine(SqliteConnectionResolver.AppDataDirectory, "logs");
    }

    /// <summary>±<paramref name="halfX"/>·±<paramref name="halfY"/> 네 모서리(한 바퀴 순서).</summary>
    public static IReadOnlyList<(double X, double Y)> Corners(double halfX, double halfY) => new[]
    {
        (halfX, halfY), (halfX, -halfY), (-halfX, -halfY), (-halfX, halfY),
    };

    /// <summary>측정 순서(툴 X/Y 오프셋, mm) — 시작 자세, 입력한 자리들, 다시 시작 자세.</summary>
    public static IReadOnlyList<(double X, double Y)> Offsets(IReadOnlyList<(double X, double Y)> points)
    {
        var list = new List<(double, double)>(points.Count + 2) { (0.0, 0.0) };
        list.AddRange(points);
        list.Add((0.0, 0.0));
        return list;
    }

    /// <summary>입력한 자리 검사 — 문제가 있으면 사유, 없으면 null.</summary>
    public static string? ValidatePoints(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < RegionFlatnessAnalyzer.MinPositions - 1)
            return $"자리를 {RegionFlatnessAnalyzer.MinPositions - 1}곳 이상 입력하세요(시작 자세 포함 {RegionFlatnessAnalyzer.MinPositions}곳 이상 필요).";
        if (points.Count > MaxPoints) return $"자리는 {MaxPoints}곳까지입니다.";
        for (int i = 0; i < points.Count; i++)
        {
            var (x, y) = points[i];
            if (!double.IsFinite(x) || !double.IsFinite(y)) return $"점{i + 1} 값이 숫자가 아닙니다.";
            if (Math.Abs(x) > MaxOffsetMm || Math.Abs(y) > MaxOffsetMm) return $"점{i + 1} ({x:0}, {y:0}) 이 한계 ±{MaxOffsetMm:0}mm 를 넘습니다.";
            if (Math.Abs(x) < 1 && Math.Abs(y) < 1) return $"점{i + 1} 이 시작 자세와 같습니다.";
        }
        return null;
    }

    /// <summary>
    /// 한 자리의 레이저 점들 → 측정점. <paramref name="rel"/> = 기준 자세 툴 좌표에서 본 지금 TCP 위치(mm),
    /// 깊이 = 거리 + (빔 방향으로 TCP 가 물러난 만큼 보정): 빔이 툴 +Z 면 거리 + rel.Z, 툴 −Z 면 거리 − rel.Z.
    /// </summary>
    public static IEnumerable<RegionFlatnessObs> ToObs(int position, double[] rel, IReadOnlyList<(double X, double Y)> heads,
        IReadOnlyList<double?> distances, bool beamAlongPlusZ)
    {
        double s = beamAlongPlusZ ? 1.0 : -1.0;
        for (int ch = 0; ch < heads.Count && ch < distances.Count; ch++)
            if (distances[ch] is { } d && double.IsFinite(d))
                yield return new RegionFlatnessObs(position, ch + 1, rel[0] + heads[ch].X, rel[1] + heads[ch].Y, d + s * rel[2]);
    }

    /// <summary>
    /// 한 자리의 레이저 점들 → 측정점(자세가 달라도 되는 판). 레이저가 닿은 점을 지금 TCP 자세(<paramref name="here"/>)에서
    /// 베이스로 옮긴 뒤 기준 자세(<paramref name="anchor"/>) 툴 좌표로 다시 본다 — 손으로 옮기다 툴이 조금 돌아가도 맞는다.
    /// 툴 자세가 같으면 <see cref="ToObs"/> 와 같은 값이다.
    /// </summary>
    public static IEnumerable<RegionFlatnessObs> ToObsFromPose(int position, double[] here, double[] anchor,
        IReadOnlyList<(double X, double Y)> heads, IReadOnlyList<double?> distances, bool beamAlongPlusZ)
    {
        double s = beamAlongPlusZ ? 1.0 : -1.0;
        for (int ch = 0; ch < heads.Count && ch < distances.Count; ch++)
            if (distances[ch] is { } d && double.IsFinite(d))
            {
                var hitBase = FrameMath.FromFrame(new[] { heads[ch].X, heads[ch].Y, s * d, 0.0, 0.0, 0.0 }, here);
                var hit = FrameMath.ToFrame(hitBase, anchor);
                yield return new RegionFlatnessObs(position, ch + 1, hit[0], hit[1], s * hit[2]);
            }
    }

    /// <summary>수동 측정의 자리 수 한계.</summary>
    public const int MaxManualPoints = 12;

    /// <summary>
    /// 수동 측정 한 자리 — 로봇은 움직이지 않는다. 지금 TCP 자세와 레이저 3채널 중앙값을 읽어 돌려준다(실패면 Point=null).
    /// 사용자가 코봇을 직접 옮긴 뒤 자리마다 한 번씩 부른다.
    /// </summary>
    public async Task<(RegionFlatnessManualPoint? Point, string Message)> MeasureHereAsync(int number, RegionFlatnessManualPoint? first,
        int samplesPerPoint, int tool, Action<string>? progress, CancellationToken ct)
    {
        if (!_laser.IsConnected) return (null, "레이저 변위센서 미연결.");
        if (!_cobot.IsConnected) return (null, "코봇 RPC 미연결.");
        int samples = Math.Clamp(samplesPerPoint, 3, 50);
        try
        {
            if (!await _laser.WaitForStableReadingsAsync(100, 3000, ct))
                Log(progress, $"점{number}: 판독이 아직 흔들립니다 — 그대로 측정합니다.");
            var before = await _cobot.Rpc.GetTcpPoseInBaseAsync(tool, ct);
            var noise = LaserNoiseAnalyzer.Analyze(await _laser.CaptureSamplesAsync(samples, 100, ct), 3);
            var dist = new double?[3];
            foreach (var c in noise.Channels)
                if (c.Channel is >= 1 and <= 3 && c.ValidSamples * 2 >= Math.Max(1, c.Samples))
                    dist[c.Channel - 1] = c.Median;
            var here = await _cobot.Rpc.GetTcpPoseInBaseAsync(tool, ct);
            double moved = Math.Sqrt(Math.Pow(here[0] - before[0], 2) + Math.Pow(here[1] - before[1], 2) + Math.Pow(here[2] - before[2], 2));
            if (moved > 0.5) return (null, $"점{number}: 재는 동안 코봇이 {moved:0.0}mm 움직였습니다 — 멈춘 뒤 다시 누르세요.");
            if (dist.All(v => v is null)) return (null, $"점{number}: 레이저 3채널 모두 측정 범위 밖입니다.");

            var p = new RegionFlatnessManualPoint(number, here, dist);
            var rel = FrameMath.ToFrame(here, first?.Pose ?? here);
            double turn = first is null ? 0 : AngleBetweenDeg(first.Pose, here);
            var msg = $"점{number}: CH1={F(dist[0])}, CH2={F(dist[1])}, CH3={F(dist[2])} mm — 베이스 [{here[0]:0.0}, {here[1]:0.0}, {here[2]:0.0}]"
                + (first is null ? " (기준 자리)" : $", 점1 기준 툴 X {rel[0]:+0.0;-0.0}, Y {rel[1]:+0.0;-0.0}, Z {rel[2]:+0.0;-0.0}")
                + (turn > 1.0 ? $" ⚠ 툴 자세가 점1과 {turn:0.0}° 다릅니다(계산에는 반영)" : "");
            Log(progress, msg);
            return (p, msg);
        }
        catch (OperationCanceledException) { return (null, "중단."); }
        catch (Exception ex) { return (null, $"점{number} 측정 실패: {ex.Message}"); }

        static string F(double? v) => v is { } x ? x.ToString("0.000", CultureInfo.InvariantCulture) : "—";
    }

    /// <summary>수동으로 모은 자리들 → 측정점(점1 자세의 툴 좌표 기준).</summary>
    public static List<RegionFlatnessObs> ManualObs(IReadOnlyList<RegionFlatnessManualPoint> points,
        IReadOnlyList<(double X, double Y)> heads, bool beamAlongPlusZ)
    {
        var obs = new List<RegionFlatnessObs>();
        if (points.Count == 0) return obs;
        for (int i = 0; i < points.Count; i++)
            obs.AddRange(ToObsFromPose(i, points[i].Pose, points[0].Pose, heads, points[i].Distances, beamAlongPlusZ));
        return obs;
    }

    /// <summary>수동으로 모은 자리들로 평탄도를 계산해 로그·CSV 에 남긴다.</summary>
    public RegionFlatnessRun ComputeManual(IReadOnlyList<RegionFlatnessManualPoint> points, int samplesPerPoint, Action<string>? progress)
    {
        if (points.Count < RegionFlatnessAnalyzer.MinPositions)
            return RegionFlatnessRun.Fail($"측정한 자리 {points.Count}곳 — {RegionFlatnessAnalyzer.MinPositions}곳 이상 재야 계산됩니다.");
        var anchor = points[0].Pose;
        var rels = points.Select(p => FrameMath.ToFrame(p.Pose, anchor)).ToList();
        var names = points.Select((p, i) => i == 0 ? "점1(기준)" : $"점{p.Number}({rels[i][0]:+0;-0;0}, {rels[i][1]:+0;-0;0})").ToList();
        var obs = ManualObs(points, _laser.HeadOffsetsMm, _laser.Settings.BeamAlongPlusZ);
        var result = RegionFlatnessAnalyzer.Analyze(obs, centerPosition: -1);
        if (!result.Valid)
        {
            Log(progress, $"계산 불가 — {result.Reason}");
            return new RegionFlatnessRun(false, result.Reason ?? "계산 불가", result, names, null, true, null);
        }
        var summary =
            $"평탄도 P-V {result.PvMm:0.000}mm (RMS {result.RmsMm:0.000}mm, 자리별 P-V {result.PositionPvMm:0.000}mm), " +
            $"면 기울기 X {result.TiltXDeg:+0.000;-0.000}° · Y {result.TiltYDeg:+0.000;-0.000}° — 수동 {points.Count}자리";
        Log(progress, "결과 — " + summary);
        Log(progress, "자리별 편차(+ = 들어감): " + string.Join(", ",
            result.PositionDeviationMm.Select((v, i) => $"{names[Math.Min(i, names.Count - 1)]} {v:+0.000;-0.000}")));

        string? csv = null;
        try
        {
            var offsets = rels.Skip(1).Select(r => (Math.Round(r[0], 1), Math.Round(r[1], 1))).ToList();
            var note = $"manual {points.Count}pts: " + string.Join(" ", names.Select((nm, i) =>
                $"{nm}={(i < result.PositionDeviationMm.Count ? result.PositionDeviationMm[i].ToString("+0.000;-0.000", CultureInfo.InvariantCulture) : "")}"));
            csv = AppendCsv(offsets, Math.Clamp(samplesPerPoint, 3, 50), anchor, result, null, obs.Count, note);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[구역 평탄도] CSV 기록 실패"); }
        return new RegionFlatnessRun(true, summary, result, names, null, true, csv);
    }

    private void Log(Action<string>? progress, string msg)
    {
        _logger.LogInformation("[구역 평탄도] {Msg}", msg);
        progress?.Invoke(msg);
    }

    /// <summary>두 자세의 툴 방향 차이(도).</summary>
    public static double AngleBetweenDeg(double[] a, double[] b)
    {
        var r = FrameMath.ToFrame(b, a);
        var m = FrameMath.PoseToMatrix(new[] { 0.0, 0.0, 0.0, r[3], r[4], r[5] });
        double c = Math.Clamp((m[0, 0] + m[1, 1] + m[2, 2] - 1.0) / 2.0, -1.0, 1.0);
        return Math.Acos(c) * 180.0 / Math.PI;
    }

    public async Task<RegionFlatnessRun> RunAsync(RegionFlatnessOptions options, Action<string>? progress, CancellationToken ct)
    {
        var points = options.Points ?? Corners(150, 150);
        if (ValidatePoints(points) is { } bad) return RegionFlatnessRun.Fail(bad);
        var names = new List<string> { "시작 자세" };
        names.AddRange(points.Select((p, i) => $"점{i + 1}({p.X:+0;-0;0}, {p.Y:+0;-0;0})"));
        int samples = Math.Clamp(options.SamplesPerPoint, 3, 50);
        int intervalMs = Math.Max(50, options.SampleIntervalMs);
        int settleMs = Math.Max(100, options.SettleMs);
        int stabilizeMs = Math.Clamp(options.StabilizeTimeoutMs, 0, 15000);
        double vel = Math.Clamp(options.VelPct, 1, 30);
        int tool = options.Tool;

        void Report(string msg)
        {
            _logger.LogInformation("[구역 평탄도] {Msg}", msg);
            progress?.Invoke(msg);
        }

        if (!_laser.IsConnected) return RegionFlatnessRun.Fail("레이저 변위센서 미연결.");
        if (!_cobot.IsConnected) return RegionFlatnessRun.Fail("코봇 RPC 미연결.");
        if (!_cobot.IsServoEnabled) return RegionFlatnessRun.Fail("서보 OFF — 서보 ON 후 실행하세요.");

        var heads = _laser.HeadOffsetsMm;
        bool beamPlusZ = _laser.Settings.BeamAlongPlusZ;
        double[]? anchor = null;
        bool away = false, returned = true;
        string? error = null;
        var obs = new List<RegionFlatnessObs>();
        double?[]? centerFirst = null, centerLast = null;

        try
        {
            anchor = await _cobot.Rpc.GetTcpPoseInBaseAsync(tool, ct);
            Report($"시작 — 기준 자세 [{anchor[0]:0.0}, {anchor[1]:0.0}, {anchor[2]:0.0}], 자리 {string.Join(" ", names.Skip(1))} (툴 X, Y mm), 자리당 {samples}회, 속도 {vel:0}%. 정렬·거리 조정은 하지 않고 지금 자세 그대로 잽니다.");
            var offsets = Offsets(points);
            for (int k = 0; k < offsets.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                var (ox, oy) = offsets[k];
                bool repeat = k == offsets.Count - 1;
                string name = repeat ? "시작 자세(재측정)" : names[k];
                if (k > 0)
                {
                    away = !repeat;
                    var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, new[] { ox, oy, 0.0, 0.0, 0.0, 0.0 }, tool: tool, vel: vel, ct: ct);
                    if (rc != 0)
                        throw new InvalidOperationException($"{name} 자리 이동 실패 (rc={rc}){FairinoErrorCodes.Suffix(rc)}.");
                    if (repeat) away = false;
                }
                await Task.Delay(settleMs, ct);
                if (stabilizeMs > 0 && !await _laser.WaitForStableReadingsAsync(intervalMs, stabilizeMs, ct))
                    Report($"{name}: 판독 안정화 한도({stabilizeMs}ms) 초과 — 그대로 측정합니다.");

                var noise = LaserNoiseAnalyzer.Analyze(await _laser.CaptureSamplesAsync(samples, intervalMs, ct), 3);
                var dist = new double?[3];
                foreach (var c in noise.Channels)
                    if (c.Channel is >= 1 and <= 3 && c.ValidSamples * 2 >= Math.Max(1, c.Samples))
                        dist[c.Channel - 1] = c.Median;
                var here = await _cobot.Rpc.GetTcpPoseInBaseAsync(tool, ct);
                var rel = FrameMath.ToFrame(here, anchor);
                Report($"{name}: CH1={Fmt(dist[0])}, CH2={Fmt(dist[1])}, CH3={Fmt(dist[2])} mm (실제 이동 X {rel[0]:+0.00;-0.00}, Y {rel[1]:+0.00;-0.00}, Z {rel[2]:+0.00;-0.00})");

                if (repeat) centerLast = dist;
                else
                {
                    if (k == 0) centerFirst = dist;
                    obs.AddRange(ToObs(k, rel, heads, dist, beamPlusZ));
                }
            }
        }
        catch (OperationCanceledException)
        {
            error = "사용자 중단.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            if (away && anchor is not null)
            {
                try
                {
                    Report("시작 자세로 복귀…");
                    var rc = await _cobot.Rpc.MoveByToolOffsetAsync(anchor, user: 0, new double[6], tool: tool, vel: vel, ct: CancellationToken.None);
                    returned = rc == 0;
                }
                catch (Exception ex)
                {
                    returned = false;
                    _logger.LogWarning(ex, "[구역 평탄도] 시작 자세 복귀 실패");
                }
            }
        }

        if (error is not null)
        {
            Report($"중단 — {error}{(returned ? "" : " (시작 자세 복귀 실패 — 수동으로 확인하세요)")}");
            return RegionFlatnessRun.Fail(error, returned);
        }

        var result = RegionFlatnessAnalyzer.Analyze(obs, centerPosition: 0);
        if (!result.Valid)
        {
            Report($"계산 불가 — {result.Reason}");
            return new RegionFlatnessRun(false, result.Reason ?? "계산 불가", result, names, null, returned, null);
        }

        double? repeatMm = CenterRepeat(centerFirst, centerLast);
        var summary =
            $"평탄도 P-V {result.PvMm:0.000}mm (RMS {result.RmsMm:0.000}mm, 자리별 P-V {result.PositionPvMm:0.000}mm), " +
            $"시작 자세−나머지 {(result.CenterMinusCornersMm is { } cm ? cm.ToString("+0.000;-0.000", CultureInfo.InvariantCulture) : "—")}mm, " +
            $"면 기울기 X {result.TiltXDeg:+0.000;-0.000}° · Y {result.TiltYDeg:+0.000;-0.000}°, " +
            $"시작 자세 재측정 차이 {(repeatMm is { } rp ? rp.ToString("0.000", CultureInfo.InvariantCulture) : "—")}mm";
        Report("결과 — " + summary);
        Report("자리별 편차(+ = 들어감): " + string.Join(", ",
            result.PositionDeviationMm.Select((v, i) => $"{names[Math.Min(i, names.Count - 1)]} {v:+0.000;-0.000}")));

        string? csv = null;
        try { csv = AppendCsv(points, samples, anchor!, result, repeatMm, obs.Count); }
        catch (Exception ex) { _logger.LogWarning(ex, "[구역 평탄도] CSV 기록 실패"); }
        return new RegionFlatnessRun(true, summary, result, names, repeatMm, returned, csv);

        static string Fmt(double? v) => v is { } x ? x.ToString("0.000", CultureInfo.InvariantCulture) : "—";
    }

    /// <summary>처음과 끝에 잰 중앙 거리의 채널별 차이 중 최대(mm). 비교할 채널이 없으면 null.</summary>
    public static double? CenterRepeat(double?[]? first, double?[]? last)
    {
        if (first is null || last is null) return null;
        double? max = null;
        for (int i = 0; i < Math.Min(first.Length, last.Length); i++)
            if (first[i] is { } a && last[i] is { } b)
                max = Math.Max(max ?? 0, Math.Abs(b - a));
        return max;
    }

    /// <summary>CSV 한 줄(<see cref="CsvHeader"/> 순서).</summary>
    public static string FormatCsvLine(DateTime now, IReadOnlyList<(double X, double Y)> offsets, int samples, double[] anchor,
        RegionFlatnessResult r, double? centerRepeatMm, int points, string? note = null)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(256);
        sb.Append(now.ToString("yyyy-MM-dd", ci)).Append(',').Append(now.ToString("HH:mm:ss.fff", ci))
          .Append(',').Append(samples.ToString(ci))
          .Append(',').Append(r.PvMm.ToString("0.000", ci)).Append(',').Append(r.RmsMm.ToString("0.000", ci))
          .Append(',').Append(r.PositionPvMm.ToString("0.000", ci))
          .Append(',').Append(r.CenterMinusCornersMm is { } cm ? cm.ToString("0.000", ci) : "")
          .Append(',').Append(r.TiltXDeg.ToString("0.0000", ci)).Append(',').Append(r.TiltYDeg.ToString("0.0000", ci))
          .Append(',').Append(centerRepeatMm is { } rp ? rp.ToString("0.000", ci) : "");
        sb.Append(',').Append(r.PositionDeviationMm.Count > 0 ? r.PositionDeviationMm[0].ToString("0.000", ci) : "");
        for (int i = 0; i < MaxPoints; i++)
        {
            bool has = i < offsets.Count;
            sb.Append(',').Append(has ? offsets[i].X.ToString("0.#", ci) : "")
              .Append(',').Append(has ? offsets[i].Y.ToString("0.#", ci) : "")
              .Append(',').Append(has && i + 1 < r.PositionDeviationMm.Count ? r.PositionDeviationMm[i + 1].ToString("0.000", ci) : "");
        }
        for (int i = 1; i <= 2; i++)
            sb.Append(',').Append(i < r.ChannelBiasMm.Count ? r.ChannelBiasMm[i].ToString("0.000", ci) : "");
        sb.Append(',').Append(points.ToString(ci));
        for (int i = 0; i < 6; i++) sb.Append(',').Append(i < anchor.Length ? anchor[i].ToString("0.00", ci) : "");
        sb.Append(',').Append((note ?? "").Replace(',', ';'));
        return sb.ToString();
    }

    private string AppendCsv(IReadOnlyList<(double X, double Y)> offsets, int samples, double[] anchor, RegionFlatnessResult r, double? repeatMm, int points, string? note = null)
    {
        var now = DateTime.Now;
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, $"region-flatness-{now:yyyy-MM-dd}.csv");
        bool isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var w = new StreamWriter(fs, new UTF8Encoding(false));
        if (isNew) w.WriteLine(CsvHeader);
        w.WriteLine(FormatCsvLine(now, offsets, samples, anchor, r, repeatMm, points, note));
        return path;
    }
}
