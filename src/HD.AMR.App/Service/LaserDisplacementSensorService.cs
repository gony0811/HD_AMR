using HD.AMR.App.Communication;
using HD.AMR.App.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HD.AMR.App.Service;

/// <summary>
/// 레이저 변위 센서(EtherNet/IP) 연결을 유지하는 백그라운드 서비스. <see cref="CameraService"/>·
/// <see cref="AMRService"/> 와 동일하게 호스트 기동과 동시에 상시 자동 접속하며, 연결이 끊기면
/// <see cref="LaserDisplacementSensorSettings.ReconnectDelayMs"/> 간격으로 자동 재접속한다.
/// </summary>
public class LaserDisplacementSensorService : BackgroundService
{
    /// <summary>
    /// 평행 기준(센서 장착 틸트 바이어스, 도). 툴이 물리적으로 평행한 자세에서 캡처한 원시 Rx/Ry.
    /// null = 미설정(보정 없음).
    /// </summary>
    public sealed record TiltReference(double RxDeg, double RyDeg, DateTime CapturedAtUtc);

    private const string RefRxKey = "Laser.TiltRef.RxDeg";
    private const string RefRyKey = "Laser.TiltRef.RyDeg";
    private const string RefAtKey = "Laser.TiltRef.CapturedAt";

    // 헤드 XY 오프셋 DB 오버라이드 — 헤드 캘리브레이션 '설정에 적용'이 저장, 시작 시 appsettings 를 덮어쓴다.
    private static string HeadKey(int head, char axis) => $"Laser.Head{head}.Offset{axis}mm";

    private readonly LaserDisplacementSensorSettings _settings;
    private readonly LaserDisplacementSensorClient _client;
    private readonly ILogger<LaserDisplacementSensorService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;

    // 참조 대입은 원자적이므로 폴링 루프(읽기)/UI(쓰기) 간 별도 락 불필요.
    private TiltReference? _tiltRef;

    public LaserDisplacementSensorService(
        IOptions<LaserDisplacementSensorSettings> options,
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory)
    {
        _settings = options.Value;
        _logger = loggerFactory.CreateLogger<LaserDisplacementSensorService>();
        _scopeFactory = scopeFactory;
        _client = new LaserDisplacementSensorClient(
            _settings, loggerFactory.CreateLogger<LaserDisplacementSensorClient>());
    }

    public bool IsConnected => _client.IsConnected;

    /// <summary>마지막 생존 확인 성공 시각(UTC) — 접속 성공·도달성 점검 성공 때 갱신. 장치 알람 판정용.</summary>
    public DateTime? LastAliveUtc { get; private set; }

    private int _aliveFails;

    public LaserDisplacementSensorSettings Settings => _settings;

    /// <summary>마지막 접속 실패 메시지. 성공 시 null. 페이지에 표시.</summary>
    public string? LastError { get; private set; }

    // 연결 실패 warn을 끊김당 1회만 남기기 위한 플래그(재연결 성공 시 리셋).
    private bool _retryWarned;

    /// <summary>저장된 평행 기준. UI 배지/진단 표시용.</summary>
    public TiltReference? TiltRef => _tiltRef;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("LaserDisplacementSensorService 시작 (상시 자동 접속)");

        await LoadHeadOffsetsAsync(stoppingToken);
        await LoadTiltReferenceAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_client.IsConnected)
                {
                    await _client.ConnectAsync(stoppingToken);
                    if (_client.IsConnected)
                    {
                        LastAliveUtc = DateTime.UtcNow;
                        _aliveFails = 0;
                    }
                    LastError = null;
                    _retryWarned = false;
                }
                else if (await _client.ProbeAliveAsync(stoppingToken))
                {
                    LastAliveUtc = DateTime.UtcNow;
                    _aliveFails = 0;
                }
                else if (++_aliveFails >= Math.Max(1, _settings.AliveFailLimit))
                {
                    _logger.LogWarning("레이저 변위 센서 생존 확인 {Fails}회 연속 실패 — 세션을 닫고 재접속", _aliveFails);
                    LastError = "생존 확인 실패(도달 불가)";
                    _aliveFails = 0;
                    await _client.DisconnectAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (!_retryWarned)
                {
                    _logger.LogWarning("레이저 변위 센서 연결 실패, 이후 자동 재시도 — {Err}", ex.Message);
                    _retryWarned = true;
                }
            }

            // 연결 중에는 생존 확인 주기로, 끊김 중에는 재접속 주기로 돈다.
            var delayMs = _client.IsConnected ? _settings.AliveProbeMs : _settings.ReconnectDelayMs;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(200, delayMs)), stoppingToken);
        }
    }

    /// <summary>채널 1..ChannelCount 의 최신 측정 스냅샷. 미연결이면 빈 목록.</summary>
    public IReadOnlyList<LaserChannelReading> GetReadings()
        => _client.IsConnected ? _client.ReadChannels(_settings.ChannelCount) : Array.Empty<LaserChannelReading>();

    /// <summary>최신 Input Assembly 원본 바이트 스냅샷(진단용). 미연결이면 null.</summary>
    public byte[]? SnapshotInputAssembly() => _client.SnapshotInputAssembly();

    /// <summary>
    /// 최신 3채널 측정으로 삼각형 평면 중심의 <b>툴 좌표계</b> pose(x,y,z,rx,ry,rz)를 계산한다.
    /// 3채널이 모두 존재·유효(Enabled)할 때만 계산하며, 아니면 <see cref="PlanePose.Valid"/>=false.
    /// 헤드 기하·standoff·부호·법선방향은 <see cref="Settings"/> 값을 사용한다.
    /// 평행 기준 보정이 없는 <b>원시</b> pose — 기준 캡처·진단용.
    /// </summary>
    public PlanePose GetRawPlanePose() => ComputeRawPlanePose(GetReadings());

    /// <summary><see cref="GetRawPlanePose"/> 를 주어진 스냅샷으로 계산(노이즈 통계에서 샘플별 틸트용).</summary>
    public PlanePose ComputeRawPlanePose(IReadOnlyList<LaserChannelReading> r)
    {
        if (r.Count < 3)
            return PlanePose.Invalid("연결/측정 대기 중 — 3채널이 필요합니다.");
        if (!(r[0].Enabled && r[1].Enabled && r[2].Enabled))
            return PlanePose.Invalid("3채널 모두 측정중(범위 내)이어야 중심 pose를 계산할 수 있습니다.");

        return ComputeRawPlanePose(new[] { r[0].Value, r[1].Value, r[2].Value });
    }

    /// <summary>3채널 거리값(mm, CH1..3)으로 원시 pose 계산 — 채널별 중앙값 등 집계값용.</summary>
    public PlanePose ComputeRawPlanePose(IReadOnlyList<double> d)
    {
        if (d.Count < 3)
            return PlanePose.Invalid("3채널 거리값이 필요합니다.");
        var hx = new[] { _settings.Head1OffsetXmm, _settings.Head2OffsetXmm, _settings.Head3OffsetXmm };
        var hy = new[] { _settings.Head1OffsetYmm, _settings.Head2OffsetYmm, _settings.Head3OffsetYmm };
        return PlanePoseCalculator.ComputePose(
            hx, hy, new[] { d[0], d[1], d[2] }, _settings.TiltStandoffMm, _settings.TiltReadingSignForUp);
    }

    /// <summary>헤드 3점 XY 오프셋(툴 좌표, mm, CH1..3) — ④ 풋프린트 판정(<see cref="LaserFootprintEvaluator"/>)용.</summary>
    public IReadOnlyList<(double X, double Y)> HeadOffsetsMm => new[]
    {
        (_settings.Head1OffsetXmm, _settings.Head1OffsetYmm),
        (_settings.Head2OffsetXmm, _settings.Head2OffsetYmm),
        (_settings.Head3OffsetXmm, _settings.Head3OffsetYmm),
    };

    /// <summary>헤드 3점 XY 오프셋의 중심(툴 좌표, mm) — 틸트 보정의 회전 중심(<see cref="LaserTiltCorrector"/>).</summary>
    public (double X, double Y) HeadCenterMm =>
        ((_settings.Head1OffsetXmm + _settings.Head2OffsetXmm + _settings.Head3OffsetXmm) / 3.0,
         (_settings.Head1OffsetYmm + _settings.Head2OffsetYmm + _settings.Head3OffsetYmm) / 3.0);

    /// <summary>
    /// <see cref="GetRawPlanePose"/> 에 평행 기준(<see cref="TiltRef"/>)이 있으면 Rx/Ry 에서
    /// 바이어스를 빼서 반환한다. 위치 X/Y/Z(절대 거리)는 불변 — working distance 로직 안전.
    /// </summary>
    public PlanePose GetPlanePose() => ApplyTiltReference(GetRawPlanePose());

    /// <summary>
    /// WD(광축 거리) 측정용 평면 pose — <see cref="GetPlanePose"/> 와 같되, 한 채널만 튀면
    /// (<see cref="LaserWdOutlierFilter"/>) 그 채널을 빼고 나머지 두 채널 평균 거리로 Z 를 계산한다.
    /// 세 채널 모두 유효(Enabled)해야 하는 조건은 그대로다.
    /// </summary>
    /// <returns>Pose, 뺀 채널(0-based, 없으면 −1), 그 편차(mm), 원래 세 채널 거리.</returns>
    public (PlanePose Pose, int ExcludedChannel, double DeviationMm, double[] Channels) GetWorkingDistancePose()
    {
        var r = GetReadings();
        var raw = ComputeRawPlanePose(r);
        if (!raw.Valid)
            return (raw, -1, 0, Array.Empty<double>());
        var channels = new[] { r[0].Value, r[1].Value, r[2].Value };
        var (values, ch, dev) = LaserWdOutlierFilter.Apply(channels);
        var pose = ch < 0 ? raw : ComputeRawPlanePose(values);
        return (ApplyTiltReference(pose), ch, dev, channels);
    }

    /// <summary>원시 pose 에 평행 기준(<see cref="TiltRef"/>) 바이어스를 뺀다 — <see cref="GetPlanePose"/> 와 같은 규약.</summary>
    public PlanePose ApplyTiltReference(PlanePose p)
    {
        var r = _tiltRef;
        if (!p.Valid || r is null) return p;

        double rx = p.Rx - r.RxDeg;
        double ry = p.Ry - r.RyDeg;
        // 보정 각으로부터 법선 재구성 — PlanePoseCalculator 분해(Rx=atan2(ny,nz), Ry=atan2(nx,nz))의 역.
        double nx = Math.Tan(ry * Math.PI / 180.0);
        double ny = Math.Tan(rx * Math.PI / 180.0);
        double m = Math.Sqrt(nx * nx + ny * ny + 1.0);
        return p with { Rx = rx, Ry = ry, Normal = new[] { nx / m, ny / m, 1.0 / m } };
    }

    /// <summary>
    /// 현재(물리적으로 평행하게 맞춘) 자세의 원시 틸트 평균을 평행 기준으로 저장한다.
    /// 헤드 지오메트리(Head*Offset*) 를 재캘리브레이션한 뒤에는 기준도 재캡처해야 한다.
    /// </summary>
    /// <returns>Ok=성공 여부, Message=결과 메시지, Warning=성공했지만 주의가 필요한 경우 경고문.</returns>
    public async Task<(bool Ok, string Message, string? Warning)> CaptureTiltReferenceAsync(
        int samples = 5, CancellationToken ct = default)
    {
        double sumRx = 0, sumRy = 0;
        int valid = 0;
        string? lastNote = null;

        for (int i = 0; i < samples; i++)
        {
            if (i > 0) await Task.Delay(100, ct);
            var p = GetRawPlanePose();
            if (p.Valid) { sumRx += p.Rx; sumRy += p.Ry; valid++; }
            else lastNote = p.Note;
        }

        if (valid < 3)
            return (false, $"유효 샘플 부족({valid}/{samples}) — {lastNote ?? "센서 상태를 확인하세요."}", null);

        double rx = sumRx / valid;
        double ry = sumRy / valid;
        double mag = Math.Max(Math.Abs(rx), Math.Abs(ry));

        if (mag >= 10.0)
            return (false, $"틸트가 너무 큽니다(Rx={rx:F2}°, Ry={ry:F2}°) — 센서 장착/헤드 지오메트리를 먼저 점검하세요.", null);

        var refAt = DateTime.UtcNow;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var param = scope.ServiceProvider.GetRequiredService<ParameterService>();
            await param.SetDoubleAsync(RefRxKey, rx, "레이저 평행 기준 — 센서 장착 틸트 바이어스 Rx(도)");
            await param.SetDoubleAsync(RefRyKey, ry, "레이저 평행 기준 — 센서 장착 틸트 바이어스 Ry(도)");
            await param.SetAsync(RefAtKey, refAt.ToString("o"), "레이저 평행 기준 저장 시각(UTC)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "평행 기준 저장 실패");
            return (false, $"저장 실패: {ex.Message}", null);
        }

        _tiltRef = new TiltReference(rx, ry, refAt);
        _logger.LogInformation("평행 기준 저장: Rx={Rx:F3}°, Ry={Ry:F3}° (샘플 {Valid}/{Samples})", rx, ry, valid, samples);

        string? warning = mag >= 3.0
            ? "장착 틸트가 큽니다 — 센서 기구 장착 상태 확인 권장"
            : null;
        return (true, $"평행 기준 저장됨: Rx={rx:F3}°, Ry={ry:F3}°", warning);
    }

    /// <summary>평행 기준을 해제한다(보정 없는 원시 틸트로 복귀).</summary>
    public async Task ClearTiltReferenceAsync(CancellationToken ct = default)
    {
        _tiltRef = null;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var param = scope.ServiceProvider.GetRequiredService<ParameterService>();
            // 빈 문자열은 GetDoubleAsync 파싱 실패 → 로드 시 미설정으로 처리된다.
            await param.SetAsync(RefRxKey, "");
            await param.SetAsync(RefRyKey, "");
            await param.SetAsync(RefAtKey, "");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "평행 기준 해제 저장 실패");
        }
        _logger.LogInformation("평행 기준 해제");
    }

    /// <summary>
    /// 헤드 캘리브레이션 결과(툴 XY 오프셋, mm)를 즉시 적용하고 DB 에 저장한다 — 재시작 불필요.
    /// 헤드 기하가 바뀌면 기존 평행 기준(옛 기하로 산출)은 무의미하므로 함께 해제한다.
    /// </summary>
    public async Task<(bool Ok, string Message)> ApplyHeadOffsetsAsync(
        IReadOnlyList<double> x, IReadOnlyList<double> y, CancellationToken ct = default)
    {
        if (x.Count != 3 || y.Count != 3)
            return (false, "헤드 오프셋은 3개씩이어야 합니다.");
        if (x.Concat(y).Any(v => !double.IsFinite(v) || Math.Abs(v) > 500))
            return (false, "헤드 오프셋 값이 범위(±500mm)를 벗어났거나 숫자가 아닙니다.");

        var before = FormatHeads();
        (_settings.Head1OffsetXmm, _settings.Head1OffsetYmm) = (x[0], y[0]);
        (_settings.Head2OffsetXmm, _settings.Head2OffsetYmm) = (x[1], y[1]);
        (_settings.Head3OffsetXmm, _settings.Head3OffsetYmm) = (x[2], y[2]);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var param = scope.ServiceProvider.GetRequiredService<ParameterService>();
            for (var i = 0; i < 3; i++)
            {
                await param.SetDoubleAsync(HeadKey(i + 1, 'X'), x[i], $"레이저 헤드{i + 1} 툴 X 오프셋(mm) — 헤드 캘리브레이션 적용값");
                await param.SetDoubleAsync(HeadKey(i + 1, 'Y'), y[i], $"레이저 헤드{i + 1} 툴 Y 오프셋(mm) — 헤드 캘리브레이션 적용값");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "헤드 오프셋 저장 실패 (메모리에는 적용됨)");
            await ClearTiltReferenceAsync(ct);
            return (false, $"적용은 됐지만 저장 실패 — 재시작하면 이전 값으로 돌아갑니다: {ex.Message}");
        }

        await ClearTiltReferenceAsync(ct);
        _logger.LogInformation("헤드 오프셋 적용: {Before} → {After} (평행 기준 해제)", before, FormatHeads());
        return (true, $"헤드 오프셋 적용·저장 완료: {FormatHeads()}");
    }

    private string FormatHeads() =>
        $"H1({_settings.Head1OffsetXmm:0.##}, {_settings.Head1OffsetYmm:0.##}) " +
        $"H2({_settings.Head2OffsetXmm:0.##}, {_settings.Head2OffsetYmm:0.##}) " +
        $"H3({_settings.Head3OffsetXmm:0.##}, {_settings.Head3OffsetYmm:0.##})";

    /// <summary>DB 에 6개 키가 모두 있으면 appsettings 헤드 오프셋을 덮어쓴다. 일부만 있으면 무시.</summary>
    private async Task LoadHeadOffsetsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var param = scope.ServiceProvider.GetRequiredService<ParameterService>();
            var v = new double?[6];
            for (var i = 0; i < 3; i++)
            {
                v[i * 2] = await param.GetDoubleAsync(HeadKey(i + 1, 'X'));
                v[i * 2 + 1] = await param.GetDoubleAsync(HeadKey(i + 1, 'Y'));
            }
            if (v.Any(d => d is null)) return;

            var cfg = FormatHeads();
            (_settings.Head1OffsetXmm, _settings.Head1OffsetYmm) = (v[0]!.Value, v[1]!.Value);
            (_settings.Head2OffsetXmm, _settings.Head2OffsetYmm) = (v[2]!.Value, v[3]!.Value);
            (_settings.Head3OffsetXmm, _settings.Head3OffsetYmm) = (v[4]!.Value, v[5]!.Value);
            _logger.LogInformation("헤드 오프셋 DB 값 적용: {Db} (appsettings {Cfg} 대체)", FormatHeads(), cfg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("헤드 오프셋 DB 로드 실패(appsettings 값 사용) — {Err}", ex.Message);
        }
    }

    private async Task LoadTiltReferenceAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var param = scope.ServiceProvider.GetRequiredService<ParameterService>();
            var rx = await param.GetDoubleAsync(RefRxKey);
            var ry = await param.GetDoubleAsync(RefRyKey);
            if (rx is null || ry is null) return;

            var at = DateTime.TryParse(
                await param.GetAsync(RefAtKey), null,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsed)
                ? parsed
                : DateTime.UtcNow;
            _tiltRef = new TiltReference(rx.Value, ry.Value, at);
            _logger.LogInformation("평행 기준 로드: Rx={Rx:F3}°, Ry={Ry:F3}°", rx.Value, ry.Value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("평행 기준 로드 실패(보정 없이 계속) — {Err}", ex.Message);
        }
    }

    /// <summary>
    /// 모션 후 판독이 수렴할 때까지 대기 — 앰프 평균화 필터가 실변화를 따라오는 지연 대응.
    /// 3샘플 미니평균을 반복 측정해 직전 미니평균 대비 전 채널 |Δ| &lt; <paramref name="thresholdMm"/> 면 안정.
    /// 무효 스냅샷(채널 Enabled=false)은 건너뛴다. 안정이면 true, <paramref name="timeoutMs"/> 초과면 false.
    /// </summary>
    public async Task<bool> WaitForStableReadingsAsync(
        int intervalMs, int timeoutMs, CancellationToken ct, double thresholdMm = 0.05)
    {
        if (timeoutMs <= 0) return true;

        const int MiniSamples = 3;
        int elapsedMs = 0;
        double[]? prev = null;

        while (elapsedMs < timeoutMs)
        {
            var mini = new double[3];
            int got = 0;
            while (got < MiniSamples && elapsedMs < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                var r = GetReadings();
                if (r.Count >= 3 && r[0].Enabled && r[1].Enabled && r[2].Enabled)
                {
                    for (int i = 0; i < 3; i++) mini[i] += r[i].Value;
                    got++;
                }
                await Task.Delay(intervalMs, ct);
                elapsedMs += intervalMs;
            }
            if (got < MiniSamples) break;   // 타임아웃/무효 지속

            for (int i = 0; i < 3; i++) mini[i] /= MiniSamples;
            if (prev is not null)
            {
                double maxDelta = Math.Max(Math.Abs(mini[0] - prev[0]),
                    Math.Max(Math.Abs(mini[1] - prev[1]), Math.Abs(mini[2] - prev[2])));
                if (maxDelta < thresholdMm) return true;
            }
            prev = mini;
        }
        return false;
    }

    /// <summary>
    /// 노이즈 진단 — <paramref name="samples"/> 개 스냅샷을 <paramref name="intervalMs"/> 간격으로 모아
    /// 채널별 σ·중앙값·MAD·드리프트·자기상관, 채널 간 상관, 샘플별 틸트(rx/ry, 평행 기준 반영)의 σ 를 계산한다.
    /// 무효 스냅샷도 그대로 세어 범위 밖 비율로 보고한다. 미연결이면 빈 통계.
    /// </summary>
    public async Task<LaserNoiseReport> CaptureNoiseAsync(int samples, int intervalMs, CancellationToken ct)
        => LaserNoiseAnalyzer.Analyze(await CaptureSamplesAsync(samples, intervalMs, ct), 3);

    /// <summary>현재 판독 한 스냅샷을 노이즈 통계 샘플로(<paramref name="timeS"/> = 기준 시각 이후 초).</summary>
    private LaserNoiseSample Snapshot(double timeS)
    {
        var r = GetReadings();
        var pose = ApplyTiltReference(ComputeRawPlanePose(r));
        return new LaserNoiseSample(
            timeS,
            r.Select(x => x.Value).ToArray(),
            r.Select(x => x.Enabled).ToArray(),
            r.Select(x => x.Warning).ToArray(),
            pose.Valid ? pose.Rx : null,
            pose.Valid ? pose.Ry : null);
    }

    /// <summary><paramref name="samples"/> 개 스냅샷을 <paramref name="intervalMs"/> 간격으로 수집.</summary>
    public async Task<List<LaserNoiseSample>> CaptureSamplesAsync(int samples, int intervalMs, CancellationToken ct)
    {
        var list = new List<LaserNoiseSample>(Math.Max(0, samples));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(Snapshot(sw.Elapsed.TotalSeconds));
            if (i + 1 < samples) await Task.Delay(intervalMs, ct);
        }
        return list;
    }

    /// <summary>
    /// 로버스트 평면 측정 — N 샘플의 <b>채널별 중앙값</b>으로 pose 를 계산(평행 기준 반영)하고, 같은 샘플의 노이즈 통계를 함께 돌려준다.
    /// 3샘플 평균은 σ 0.2mm 채널이 있으면 판정값이 0.2° 이상 흔들리고 한 샘플이 튀면 그대로 끌려갔다(11-09 10:40).
    /// 어느 채널이든 유효 샘플이 절반 미만이면 무효.
    /// </summary>
    public async Task<(PlanePose Pose, LaserNoiseReport Noise)> MeasurePlaneAsync(int samples, int intervalMs,
        CancellationToken ct)
    {
        var report = LaserNoiseAnalyzer.Analyze(await CaptureSamplesAsync(samples, intervalMs, ct), 3);
        var lacking = report.Channels.Where(c => c.ValidSamples * 2 < Math.Max(1, c.Samples)).ToList();
        if (lacking.Count > 0)
            return (PlanePose.Invalid(
                "유효 샘플 부족 — " + string.Join(", ", lacking.Select(c => $"CH{c.Channel} {c.ValidSamples}/{c.Samples}")) +
                " (범위 밖)"), report);
        var pose = ApplyTiltReference(ComputeRawPlanePose(report.Channels.Select(c => c.Median).ToArray()));
        return (pose, report);
    }

    /// <summary>
    /// 모션 후 정착 대기(드리프트 기준) — 최근 <paramref name="windowSamples"/> 개 창에서 채널별 기울기가
    /// <paramref name="maxSlopeMmPerS"/> 를 넘고 <paramref name="significance"/>·SE 보다 클 때만 미정착
    /// (<see cref="LaserSettleAnalyzer"/>). 잡음이 큰 채널이 있어도 정착 여부를 판단할 수 있다.
    /// 정착이면 Settled=true, 한도 초과면 false 와 마지막 미정착 사유.
    /// </summary>
    public async Task<LaserSettleResult> WaitForSettledAsync(int windowSamples, int intervalMs, int timeoutMs,
        double maxSlopeMmPerS, double significance, CancellationToken ct, bool differentialOnly = false)
    {
        if (timeoutMs <= 0) return new LaserSettleResult(true, Array.Empty<string>());
        var window = new Queue<LaserNoiseSample>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LaserSettleResult last = new(false, new[] { "샘플 수집 전" });
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            window.Enqueue(Snapshot(sw.Elapsed.TotalSeconds));
            while (window.Count > windowSamples) window.Dequeue();
            if (window.Count == windowSamples)
            {
                last = LaserSettleAnalyzer.Assess(window.ToList(), maxSlopeMmPerS, significance,
                    differentialOnly: differentialOnly);
                if (last.Settled) return last;
            }
            if (sw.ElapsedMilliseconds >= timeoutMs) return last;
            await Task.Delay(intervalMs, ct);
        }
    }

    /// <summary>채널 영점 설정(현재값을 0으로).</summary>
    public void ZeroSet(int channel) => _client.SetZero(channel, true);

    /// <summary>채널 영점 해제(실제값 복원).</summary>
    public void ZeroReset(int channel) => _client.SetZero(channel, false);

    /// <summary>전체 채널 영점 설정.</summary>
    public void ZeroSetAll()
    {
        for (int ch = 1; ch <= _settings.ChannelCount; ch++) _client.SetZero(ch, true);
    }

    /// <summary>전체 채널 영점 해제.</summary>
    public void ZeroResetAll()
    {
        for (int ch = 1; ch <= _settings.ChannelCount; ch++) _client.SetZero(ch, false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _client.Disconnect();
        _logger.LogInformation("LaserDisplacementSensorService 종료");
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }
}
