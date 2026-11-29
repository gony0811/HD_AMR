using HD.AMR.App.Communication;
using HD.AMR.App.Enums;
using HD.AMR.App.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HD.AMR.App.Service;

public class AMRService : BackgroundService
{
    private readonly AmrModbusTcpSettings _settings;
    private readonly ModbusTcpClient _client;
    private readonly ILogger<AMRService> _logger;

    public AMRService(IOptions<AmrModbusTcpSettings> options, ILoggerFactory loggerFactory)
    {
        _settings = options.Value;
        _client = new ModbusTcpClient(_settings, loggerFactory.CreateLogger<ModbusTcpClient>());
        _logger = loggerFactory.CreateLogger<AMRService>();
    }

    public bool IsConnected => _client.IsConnected;

    public ModbusTcpClient Client => _client;

    /// <summary>백그라운드 폴링으로 캐싱된 최신 로봇 상태 (미연결/읽기 실패 시 null)</summary>
    public RobotStatus? LatestStatus { get; private set; }

    /// <summary>마지막 Modbus (재)연결 시각(UTC). 연결 직후 레지스터 값이 0 으로 읽히는 구간을 걸러내는 데 쓴다.</summary>
    public DateTime? ConnectedAtUtc { get; private set; }

    private int _lastCommandedDrivingMode;
    private long _lastDrivingModeCommandUtcTicks;

    /// <summary>
    /// 마지막으로 AMR에 쓰기가 성공한 주행 모드. I/O 버튼 램프 등 명령 상태 표시의 단일 기준으로 사용한다.
    /// 아직 모드 명령이 성공한 적이 없으면 null이다.
    /// </summary>
    public DrivingMode? LastCommandedDrivingMode
    {
        get
        {
            var value = Volatile.Read(ref _lastCommandedDrivingMode);
            return value == 0 ? null : (DrivingMode)value;
        }
    }

    /// <summary>
    /// 버튼 램프에 표시할 주행 모드. 명령 직후 3초 동안은 폴링 지연 전의 명령값을 사용하고,
    /// 이후에는 VDA5050이나 외부 조그 등 장비 측에서 변경된 실제 상태를 우선한다.
    /// </summary>
    public DrivingMode? IndicatorDrivingMode
    {
        get
        {
            var commanded = LastCommandedDrivingMode;
            var commandTicks = Interlocked.Read(ref _lastDrivingModeCommandUtcTicks);
            if (commanded is not null && commandTicks != 0 &&
                DateTime.UtcNow - new DateTime(commandTicks, DateTimeKind.Utc) <= TimeSpan.FromSeconds(3))
                return commanded;

            var actual = LatestStatus?.DrivingMode;
            return actual is DrivingMode.Drive or DrivingMode.Cart ? actual : commanded;
        }
    }

    /// <summary>앱이 마지막으로 주행 모드를 쓴 시각(UTC). 쓴 적 없으면 null — 상태 로그가 장비 측 변경과 구분하는 근거.</summary>
    public DateTime? LastDrivingModeCommandUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastDrivingModeCommandUtcTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    // 연결 실패 warn을 끊김당 1회만 남기기 위한 플래그(재연결 성공 시 리셋).
    private bool _retryWarned;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AMRService 시작 ({Ip}:{Port})", _settings.IpAddress, _settings.Port);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_client.IsConnected)
                {
                    _logger.LogDebug("AMR Modbus TCP 연결 시도");
                    await _client.ConnectAsync(stoppingToken);
                    _retryWarned = false;
                    ConnectedAtUtc = DateTime.UtcNow;
                    _logger.LogInformation("AMR Modbus TCP 연결 완료");
                }

                LatestStatus = await ReadStatusAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LatestStatus = null;
                if (!_retryWarned)
                {
                    _logger.LogWarning("AMR Modbus TCP 연결/상태 읽기 실패, 이후 자동 재시도 — {Err}", ex.Message);
                    _retryWarned = true;
                }
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                continue;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _client.Disconnect();
        _logger.LogInformation("AMRService 종료");
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }

    #region AMR 상태 읽기 (Input Register)

    /// <summary>전체 로봇 상태 읽기 (Input Register 0~64 벌크)</summary>
    public async Task<RobotStatus> ReadStatusAsync(CancellationToken ct = default)
    {
        var r = await _client.ReadInputRegistersAsync(0, 65, ct);

        return new RobotStatus
        {
            ReadAtUtc = DateTime.UtcNow,
            PowerState = (PowerState)r[AmrRegisterMap.Input.PowerStatus],
            RobotState = (RobotState)r[AmrRegisterMap.Input.RobotStatus],
            ErrorCode = r[AmrRegisterMap.Input.RobotError],
            RobotStopActive = r[AmrRegisterMap.Input.RobotStop],
            WiFi = (WiFiState)r[AmrRegisterMap.Input.WiFi],
            WorkStatus = (WorkStatus)r[AmrRegisterMap.Input.WorkStatus],
            Pose = new RobotPose(
                HiLoToFloat(r[AmrRegisterMap.Input.PoseX], r[AmrRegisterMap.Input.PoseX + 1]),
                HiLoToFloat(r[AmrRegisterMap.Input.PoseY], r[AmrRegisterMap.Input.PoseY + 1]),
                HiLoToFloat(r[AmrRegisterMap.Input.PoseAngle], r[AmrRegisterMap.Input.PoseAngle + 1])
            ),
            MapStatusPercent = r[AmrRegisterMap.Input.MapStatus] / 10000f * 100f,
            DrivingMode = (DrivingMode)r[AmrRegisterMap.Input.DrivingMode],
            Battery = new BatteryStatus
            {
                LevelPercent = r[AmrRegisterMap.Input.BatteryLevel] / 10000f * 100f,
                Voltage = r[AmrRegisterMap.Input.BatteryVoltage] / 100f,
                Current = r[AmrRegisterMap.Input.BatteryCurrent] / 100f,
                TemperatureCelsius = r[AmrRegisterMap.Input.BatteryTemp] / 100f,
                ChargingState = (ChargingState)r[AmrRegisterMap.Input.ChargingState]
            },
            TaskProgress = new TaskProgress
            {
                TotalTaskCount = r[AmrRegisterMap.Input.TotalTaskCount],
                CurrentTaskNumber = r[AmrRegisterMap.Input.CurrentTaskNumber],
                TotalJobCount = r[AmrRegisterMap.Input.TotalJobCount],
                CurrentJobNumber = r[AmrRegisterMap.Input.CurrentJobNumber]
            }
        };
    }

    #endregion

    #region AMR 제어 쓰기 (Holding Register)

    /// <summary>전원 제어</summary>
    public Task SetPowerAsync(PowerCommand command, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.Power, (ushort)command, ct);

    /// <summary>주행 모드 설정 — 드라이브(1), 카트(2)</summary>
    public async Task SetDrivingModeAsync(DrivingMode mode, CancellationToken ct = default)
    {
        await _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.DrivingMode, (ushort)mode, ct);
        Volatile.Write(ref _lastCommandedDrivingMode, (int)mode);
        Interlocked.Exchange(ref _lastDrivingModeCommandUtcTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>상태 제어 — 정지(1), 시작(2), 일시정지(3)</summary>
    public Task SetExecutionControlAsync(ExecutionControl control, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.ExecutionControl, (ushort)control, ct);

    /// <summary>로봇 주행 정지 — 활성화(1), 비활성화(2)</summary>
    public Task SetRobotStopAsync(ushort value, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.RobotStop, value, ct);

    /// <summary>Error Reset — 활성화(1)</summary>
    public Task AirInitializeAsync(CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.AirInitialize, 1, ct);

    /// <summary>Task Index 설정</summary>
    public Task SetTaskIndexAsync(ushort index, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.TaskIndex, index, ct);

    /// <summary>Job Index 설정</summary>
    public Task SetJobIndexAsync(ushort index, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.JobIndex, index, ct);

    /// <summary>로봇 포즈 탐색 활성화</summary>
    public Task SetPoseSearchAsync(ushort value, CancellationToken ct = default)
        => _client.WriteSingleRegisterAsync(AmrRegisterMap.Holding.PoseSearch, value, ct);

    /// <summary>포즈 탐색 좌표 설정 (X, Y: meters, Angle: radian)</summary>
    public Task SetPoseTargetAsync(float x, float y, float angle, CancellationToken ct = default)
    {
        var registers = new ushort[6];
        FloatToRegisters(x).CopyTo(registers, 0);
        FloatToRegisters(y).CopyTo(registers, 2);
        FloatToRegisters(angle).CopyTo(registers, 4);
        return _client.WriteMultipleRegistersAsync(AmrRegisterMap.Holding.PoseTargetX, registers, ct);
    }

    #endregion

    /// <summary>
    /// 입력 레지스터 2개(Hi 먼저)를 Float32로 변환 — TARS-M 포즈(X·Y·RZ) 레지스터 순서.
    /// 실기 원시값으로 확인(<see cref="AmrRegisterMap.Input.PoseX"/> 주석).
    /// </summary>
    internal static float HiLoToFloat(ushort hi, ushort lo)
    {
        var combined = ((uint)hi << 16) | lo;
        return BitConverter.Int32BitsToSingle((int)combined);
    }

    /// <summary>
    /// Float32를 2개의 UInt16 레지스터로 변환 (Little-Endian word order: [0]=Lo, [1]=Hi) — Holding 포즈 탐색 좌표 쓰기용.
    /// ※ 입력 포즈 레지스터는 Hi 먼저로 실기 확인됨(<see cref="HiLoToFloat"/>). 이 쓰기 순서·주소는 실기 미확인 — 포즈 탐색 사용 전 대조 필요.
    /// </summary>
    private static ushort[] FloatToRegisters(float value)
    {
        var bits = (uint)BitConverter.SingleToInt32Bits(value);
        return new[]
        {
            (ushort)(bits & 0xFFFF),
            (ushort)(bits >> 16)
        };
    }
}
