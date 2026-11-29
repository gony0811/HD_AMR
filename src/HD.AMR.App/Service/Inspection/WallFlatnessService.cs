using System.Globalization;
using System.Text;
using HD.AMR.App.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HD.AMR.App.Service.Inspection;

/// <summary>평탄도 기록 한 건의 식별 정보 — 앱 로그·CSV 에 함께 남긴다.</summary>
public sealed record WallFlatnessTaskInfo(
    string? JobRef, Guid? TaskId, string? WallCode, string? BundleId, string? ProfileName, bool DryRun);

/// <summary>
/// 벽면 평탄도 기록 — 검사 수행(⑱)이 성공할 때마다 그 TASK(1 피치) 의 단면 P-V 를, 묶음이 끝나면 묶음 전체
/// (같은 정차 위치·리프트 높이라 BASE 좌표가 같다)의 샘플을 이어 붙인 단면 P-V 를 남긴다.
/// 앱 로그에 한 줄, 로그 폴더의 <c>flatness-YYYY-MM-DD.csv</c> 에 한 행(kind=task / bundle).
/// 계산은 <see cref="WallFlatnessAnalyzer"/>. 기록 실패는 검사에 영향을 주지 않는다(경고 로그만).
/// </summary>
public sealed class WallFlatnessService
{
    public const string EnabledKey = "Inspection.Flatness.Enabled";
    public const string BinKey = "Inspection.Flatness.BinMm";
    public const string OrientTolKey = "Inspection.Flatness.OrientTolDeg";

    /// <summary>오케스트레이터가 묶음 TASK 에 넣는 묶음 id(<see cref="Sequence.SequenceContext.Bag"/>).</summary>
    public const string BundleBagKey = "flatness.bundleId";
    /// <summary>검사 수행이 남기는 이번 TASK 결과(<see cref="WallFlatnessResult"/>).</summary>
    public const string ResultBagKey = "flatness.result";

    public const string CsvHeader =
        "date,time,kind,bundleId,jobRef,taskId,wall,profile,dryRun,dir,tasks,samples,orientOk,travelMm," +
        "pvMm,pvMaxMm,sigmaMm,slopeDeg,taskPvMaxMm," +
        "ch1PvMm,ch1SigmaMm,ch1Inlier,ch1Suspect,ch2PvMm,ch2SigmaMm,ch2Inlier,ch2Suspect,ch3PvMm,ch3SigmaMm,ch3Inlier,ch3Suspect,note";

    /// <summary>묶음 하나에 모아 두는 샘플 상한 — 넘으면 오래된 것부터 버리지 않고 더 받지 않는다(메모리 보호).</summary>
    private const int MaxBundleSamples = 60_000;

    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly LaserDisplacementSensorService? _laser;
    private readonly ILogger<WallFlatnessService> _logger;
    private readonly string _dir;
    private readonly Func<IReadOnlyList<(double X, double Y)>>? _headsOverride;
    private readonly object _sync = new();
    private readonly Dictionary<string, BundleBuffer> _bundles = new(StringComparer.Ordinal);

    private sealed class BundleBuffer
    {
        public readonly List<WallFlatnessSample> Samples = new();
        public readonly List<WallFlatnessTaskInfo> Tasks = new();
        public readonly List<double> TaskPv = new();
        public bool Truncated;
    }

    public WallFlatnessService(IServiceScopeFactory scopeFactory, LaserDisplacementSensorService laser,
        ILogger<WallFlatnessService> logger)
    {
        _scopeFactory = scopeFactory;
        _laser = laser;
        _logger = logger;
        _dir = Path.Combine(SqliteConnectionResolver.AppDataDirectory, "logs");
    }

    /// <summary>테스트용 — 로그 폴더·헤드 오프셋을 직접 준다(파라미터는 기본값).</summary>
    internal WallFlatnessService(string dir, Func<IReadOnlyList<(double X, double Y)>> heads, ILogger<WallFlatnessService> logger)
    {
        _dir = dir;
        _headsOverride = heads;
        _logger = logger;
    }

    public static IEnumerable<(string Name, string Value, string Desc)> SeedDefaults()
    {
        yield return (EnabledKey, "true",
            "벽면 평탄도 기록(true/false) — 검사 수행 중 레이저 3채널 거리와 코봇 TCP 를 모아, 성공한 TASK(피치)마다와 " +
            "묶음이 끝날 때 단면 P-V(기울기를 뺀 굴곡의 최고−최저)를 앱 로그와 로그 폴더의 flatness-YYYY-MM-DD.csv 에 남긴다. 비우면 true.");
        yield return (BinKey, WallFlatnessAnalyzer.DefaultBinMm.ToString(CultureInfo.InvariantCulture),
            "벽면 평탄도 프로파일 구간 길이(mm) — 구간마다 중앙값을 써서 센서 노이즈를 줄인다. 작게 하면 짧은 요철까지 보지만 노이즈가 커진다. 비우면 25.");
        yield return (OrientTolKey, WallFlatnessAnalyzer.DefaultOrientTolDeg.ToString(CultureInfo.InvariantCulture),
            "벽면 평탄도 기준 자세 허용 편차(°) — 이보다 기운 샘플(코로게이션 경사점·교차부 회전)은 계산에서 뺀다. 비우면 1.");
    }

    public string FilePathFor(DateTime local) => Path.Combine(_dir, $"flatness-{local:yyyy-MM-dd}.csv");

    /// <summary>기록을 켰는가(파라미터). 읽기 실패면 켬.</summary>
    public async Task<bool> IsEnabledAsync()
    {
        var (enabled, _, _) = await ReadOptionsAsync();
        return enabled;
    }

    /// <summary>
    /// 성공한 검사 TASK 한 건을 계산·기록하고 결과를 돌려준다. 묶음 TASK 면 샘플을 묶음에 모은다.
    /// 다른 묶음의 샘플이 남아 있으면(앞 묶음의 끝을 놓친 경우) 먼저 그 묶음을 마감한다.
    /// </summary>
    public async Task<WallFlatnessResult?> RecordTaskAsync(WallFlatnessTaskInfo info, IReadOnlyList<WallFlatnessSample> samples)
    {
        try
        {
            var (_, bin, tol) = await ReadOptionsAsync();
            var heads = Heads();
            var result = WallFlatnessAnalyzer.Analyze(samples, heads, bin, tol);
            _logger.LogInformation("[평탄도] TASK {Who} — {Summary}", Who(info), Describe(result));
            AppendCsv(FormatLine(DateTime.Now, "task", info.BundleId, info.JobRef, info.TaskId?.ToString(), info.WallCode,
                info.ProfileName, info.DryRun, 1, result, null, null));

            if (info.BundleId is { } bid)
            {
                List<string> stale;
                lock (_sync)
                {
                    stale = _bundles.Keys.Where(k => k != bid).ToList();
                }
                foreach (var k in stale) await FlushBundleAsync(k, "다음 묶음 시작으로 마감");
                lock (_sync)
                {
                    if (!_bundles.TryGetValue(bid, out var buf)) _bundles[bid] = buf = new BundleBuffer();
                    var room = MaxBundleSamples - buf.Samples.Count;
                    if (room < samples.Count) buf.Truncated = true;
                    buf.Samples.AddRange(samples.Take(Math.Max(0, room)));
                    buf.Tasks.Add(info);
                    if (result.Valid && result.PvMm is { } pv) buf.TaskPv.Add(pv);
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[평탄도] TASK 기록 실패 — 검사에는 영향 없음");
            return null;
        }
    }

    /// <summary>묶음 하나를 마감 — 모은 샘플 전체로 단면 P-V 를 계산·기록하고 버퍼를 비운다. 모은 TASK 가 없으면 아무것도 안 한다.</summary>
    public async Task<WallFlatnessResult?> FlushBundleAsync(string bundleId, string? note = null)
    {
        BundleBuffer? buf;
        lock (_sync)
        {
            if (!_bundles.Remove(bundleId, out buf)) return null;
        }
        try
        {
            var (_, bin, tol) = await ReadOptionsAsync();
            var result = WallFlatnessAnalyzer.Analyze(buf.Samples, Heads(), bin, tol);
            var jobs = string.Join("|", buf.Tasks.Select(t => t.JobRef ?? "-"));
            var first = buf.Tasks[0];
            double? taskPvMax = buf.TaskPv.Count > 0 ? buf.TaskPv.Max() : null;
            var fullNote = string.Join("; ", new[] { note, buf.Truncated ? $"샘플 상한 {MaxBundleSamples} 초과분 제외" : null }
                .Where(s => !string.IsNullOrEmpty(s)));
            _logger.LogInformation("[평탄도] 묶음 {Id} ({N} TASK: {Jobs}) — {Summary}{TaskMax}{Note}",
                bundleId, buf.Tasks.Count, jobs, Describe(result),
                taskPvMax is { } tm ? $" · TASK별 P-V 최대 {tm:0.00}mm" : "",
                fullNote.Length > 0 ? $" ({fullNote})" : "");
            AppendCsv(FormatLine(DateTime.Now, "bundle", bundleId, jobs, null, first.WallCode, first.ProfileName,
                buf.Tasks.Any(t => t.DryRun), buf.Tasks.Count, result, taskPvMax, fullNote));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[평탄도] 묶음 {Id} 기록 실패 — 검사에는 영향 없음", bundleId);
            return null;
        }
    }

    /// <summary>남은 묶음을 모두 마감(새 노드의 묶음 계획 시작 등).</summary>
    public async Task FlushAllAsync(string? note = null)
    {
        List<string> keys;
        lock (_sync) keys = _bundles.Keys.ToList();
        foreach (var k in keys) await FlushBundleAsync(k, note);
    }

    /// <summary>앱 로그용 요약. 예: "수평 이송 340mm — P-V 1.21mm (최대 1.48), σ 0.52mm, 기울기 +0.18° | CH1 1.10/0.48 · CH2 1.48/0.55 · CH3 1.21/0.52"</summary>
    public static string Describe(WallFlatnessResult r)
    {
        if (!r.Valid)
            return $"계산 안 함: {r.Reason} (샘플 {r.Samples}, 기준 자세 {r.OrientOkSamples})";
        var ci = CultureInfo.InvariantCulture;
        var head = r.PvMm is { } pv
            ? string.Format(ci, "{0} 이송 {1:0}mm — P-V {2:0.00}mm (최대 {3:0.00}), σ {4:0.00}mm, 기울기 {5:+0.00;-0.00;0.00}°",
                r.Direction, r.TravelMm, pv, r.PvMaxMm, r.SigmaMm, r.SlopeDeg)
            : string.Format(ci, "{0} 이송 {1:0}mm — 믿을 만한 채널 없음", r.Direction, r.TravelMm);
        var chs = string.Join(" · ", r.Channels.Select(c => string.Format(ci, "CH{0} {1:0.00}/{2:0.00}{3}",
            c.Channel, c.PvMm, c.SigmaMm, c.Suspect ? "(의심)" : "")));
        return $"{head} | P-V/σ {chs}";
    }

    internal static string FormatLine(DateTime now, string kind, string? bundleId, string? jobRef, string? taskId,
        string? wall, string? profile, bool dryRun, int tasks, WallFlatnessResult r, double? taskPvMax, string? note)
    {
        var ci = CultureInfo.InvariantCulture;
        string F(double? v, string fmt = "0.000") => v is { } x && double.IsFinite(x) ? x.ToString(fmt, ci) : "";
        var cols = new List<string>
        {
            now.ToString("yyyy-MM-dd", ci), now.ToString("HH:mm:ss.fff", ci), kind, Csv(bundleId), Csv(jobRef), Csv(taskId),
            Csv(wall), Csv(profile), dryRun ? "1" : "0", r.Valid ? r.Direction : "", tasks.ToString(ci),
            r.Samples.ToString(ci), r.OrientOkSamples.ToString(ci), F(r.TravelMm, "0.0"),
            F(r.PvMm), F(r.PvMaxMm), F(r.SigmaMm), F(r.SlopeDeg, "0.000"), F(taskPvMax),
        };
        for (var ch = 1; ch <= 3; ch++)
        {
            var c = r.Channels.FirstOrDefault(x => x.Channel == ch);
            cols.Add(F(c?.PvMm));
            cols.Add(F(c?.SigmaMm));
            cols.Add(F(c?.InlierRatio, "0.00"));
            cols.Add(c is null ? "" : c.Suspect ? "1" : "0");
        }
        cols.Add(Csv(r.Valid ? note : string.Join("; ", new[] { r.Reason, note }.Where(s => !string.IsNullOrEmpty(s)))));
        return string.Join(",", cols);

        static string Csv(string? s)
            => string.IsNullOrEmpty(s) ? "" : s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    private void AppendCsv(string line)
    {
        lock (_sync)
        {
            Directory.CreateDirectory(_dir);
            var path = FilePathFor(DateTime.Now);
            var isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var w = new StreamWriter(fs, new UTF8Encoding(isNew));   // 새 파일은 BOM — 엑셀에서 한글이 깨지지 않게
            if (isNew) w.WriteLine(CsvHeader);
            w.WriteLine(line);
        }
    }

    private IReadOnlyList<(double X, double Y)> Heads()
        => _headsOverride?.Invoke() ?? _laser!.HeadOffsetsMm;

    private async Task<(bool Enabled, double BinMm, double OrientTolDeg)> ReadOptionsAsync()
    {
        if (_scopeFactory is null)
            return (true, WallFlatnessAnalyzer.DefaultBinMm, WallFlatnessAnalyzer.DefaultOrientTolDeg);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var p = scope.ServiceProvider.GetRequiredService<ParameterService>();
            var bin = await p.GetDoubleAsync(BinKey);
            var tol = await p.GetDoubleAsync(OrientTolKey);
            return (await p.GetBoolAsync(EnabledKey) ?? true,
                bin is > 0 and <= 500 ? bin.Value : WallFlatnessAnalyzer.DefaultBinMm,
                tol is > 0 and <= 30 ? tol.Value : WallFlatnessAnalyzer.DefaultOrientTolDeg);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[평탄도] 파라미터 읽기 실패 — 기본값 사용");
            return (true, WallFlatnessAnalyzer.DefaultBinMm, WallFlatnessAnalyzer.DefaultOrientTolDeg);
        }
    }

    private static string Who(WallFlatnessTaskInfo i)
        => $"jobRef={i.JobRef ?? "-"}" + (i.TaskId is { } t ? $" task={t}" : "") +
           (i.BundleId is { } b ? $" bundle={b}" : "") + (i.DryRun ? " [드라이런]" : "");
}

/// <summary>
/// 검사 순회 동안 50ms 마다 레이저 3채널과 코봇 상태 패킷 TCP 를 모으는 백그라운드 수집기.
/// 상태 패킷이 오래됐거나(200ms 초과) 레이저·코봇이 끊기면 그 순간은 건너뛴다.
/// </summary>
public sealed class WallFlatnessSampler : IAsyncDisposable
{
    public const int IntervalMs = 50;
    private static readonly TimeSpan MaxStateAge = TimeSpan.FromMilliseconds(200);

    private readonly List<WallFlatnessSample> _samples = new();
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;

    public WallFlatnessSampler(LaserDisplacementSensorService laser, CobotService cobot, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(laser, cobot, _cts.Token));
    }

    private async Task RunAsync(LaserDisplacementSensorService laser, CobotService cobot, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (laser.IsConnected && cobot.IsStateConnected && cobot.State is { } st
                    && DateTime.UtcNow - st.UpdatedAt <= MaxStateAge && st.TcpPose is { Length: >= 6 })
                {
                    var readings = laser.GetReadings();
                    var d = new double?[3];
                    foreach (var r in readings)
                        if (r.Channel is >= 1 and <= 3 && r.Enabled && double.IsFinite(r.Value))
                            d[r.Channel - 1] = r.Value;
                    if (d.Any(v => v is not null))
                        lock (_samples) _samples.Add(new WallFlatnessSample(st.TcpPose.ToArray(), d));
                }
                await Task.Delay(IntervalMs, ct);
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // 센서 순간 오류는 그 샘플만 건너뛴다.
                try { await Task.Delay(IntervalMs, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>수집을 멈추고 모은 샘플을 돌려준다.</summary>
    public async Task<IReadOnlyList<WallFlatnessSample>> StopAsync()
    {
        _cts.Cancel();
        try { await _loop; } catch (OperationCanceledException) { }
        lock (_samples) return _samples.ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
