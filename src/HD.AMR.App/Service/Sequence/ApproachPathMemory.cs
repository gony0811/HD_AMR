namespace HD.AMR.App.Service.Sequence;

/// <summary>
/// ② 평면 경유 접근이 실제로 지나온 길 — 복귀(<see cref="Steps.SequenceEntry.ReturnToBaseAsync"/>)가 같은 길을 거슬러
/// 가도록 남긴다. 위치는 전부 코봇 BASE [mm].
/// </summary>
/// <param name="WallOut">면 바깥(벽에서 멀어지는) 단위 법선.</param>
/// <param name="ApproachPoint">② 접근점(면 이격 평면 위).</param>
/// <param name="RetreatMm">후퇴 평면 = 접근점 면 이격 평면 + 이 거리.</param>
/// <param name="Entry">진입점(후퇴 평면 위) — 진입 MoveJ 의 끝점. 복귀는 여기까지 MoveL 로 온 뒤 MoveJ 한다.</param>
/// <param name="WallCode">면 코드 — 로그용.</param>
/// <param name="StandoffMm">② 면 이격 [mm] — 접근점에서 면까지. 검사 중에는 툴이 이만큼 면 쪽(접근점 평면 뒤)에 있다. 0 = 모름.</param>
/// <param name="EntryPose">진입점에 섰을 때의 TCP 전체 자세(BASE [x,y,z,rx,ry,rz]). 복귀는 이 자세로 되돌려 진입 MoveJ 의
/// 역경로를 탄다 — 현재 자세 그대로 돌아가면 연속 검사로 손목이 돈 만큼(예: J6 −180°→−270°) 다른 관절 경로가 되어 면 쪽으로
/// 휜다(실기 2026-11-27 15:31 A L4-R01C09 #5). null = 모름(종전처럼 자세 유지).</param>
/// <param name="EntryJoints">진입점 관절각 — 복귀가 같은 해 가지로 돌아왔는지 확인한다.</param>
/// <param name="StopKey">기록 당시 정차 식별자(<see cref="Steps.SequenceEntry.StopKeyOf"/>) — 같은 정차의 다음 용접선 면 앞 이송 판정용.</param>
public sealed record PlanarApproachRecord(
    double[] WallOut, double[] ApproachPoint, double RetreatMm, double[] Entry, string? WallCode, double StandoffMm = 0,
    double[]? EntryPose = null, double[]? EntryJoints = null, string? StopKey = null);

/// <summary>
/// 마지막 ② 평면 경유 접근 기록. 복귀는 시퀀스 종료·AMR 주행 전 등 <b>다른 SequenceContext</b> 에서도 불리므로
/// 프로세스 전역으로 둔다(코봇은 하나). ② 가 다른 경로로 이동하거나 기준 자세에 도착하면 지운다.
/// </summary>
public static class ApproachPathMemory
{
    private static PlanarApproachRecord? _last;

    public static PlanarApproachRecord? Last => Volatile.Read(ref _last);

    public static void Record(PlanarApproachRecord record)
    {
        Volatile.Write(ref _last, record);
        ReturnWallMemory.Clear();   // 새 면에 들어왔다 — 이전 복귀의 벽면은 무관
    }

    public static void Clear() => Volatile.Write(ref _last, null);
}

/// <summary>
/// 기준 자세 복귀가 마지막으로 본 <b>벽면 평면</b>(BASE, 면 위 한 점·면에서 코봇 쪽 단위 법선). 복귀가 실패로 멈춘 뒤
/// 다시 복귀할 때(검사 실패 후 → 주행 전 복귀 재시도 등) 평면을 지금 TCP 에 다시 잡지 않고 이것을 쓴다 — 매번 현재 TCP 에
/// 잡으면 이미 물러난 거리만큼 평면이 코봇 쪽으로 다가와 면 여유가 음수가 된다(실기 2026-11-29 13:19 SM 상부 z≈1275mm:
/// 재시도마다 200mm 후퇴 + 평면 재설정 → 여유 −127·−327mm, 후보 116개 모두 불가).
/// 앱 재시작(배포·재부팅) 뒤에도 남도록 파일(<see cref="FilePath"/>)에 둔다 — 팔이 벽 앞에 멈춘 채 재시작하면 벽 위치를 잃어
/// 가장 보수적인 가정(벽 = 현재 TCP)으로 길을 못 찾는다. 기준 자세 도착·새 ② 접근 기록 때, <see cref="MaxAge"/> 가 지나면 지운다.
/// </summary>
public static class ReturnWallMemory
{
    /// <summary>기억 유효 시간 — 그보다 오래된 벽면은 쓰지 않는다(AMR 이 다른 곳으로 옮겼을 수 있다).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    /// <summary>저장 파일. 시험은 바꿔 쓸 수 있다.</summary>
    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HD.AMR", "return-wall.json");

    private sealed record Stored(double[] Point, double[] Out, DateTime SavedAtUtc);

    private static Stored? _last;
    private static bool _loaded;
    private static readonly object Gate = new();

    public static (double[] Point, double[] Out)? Last
    {
        get
        {
            lock (Gate)
            {
                if (!_loaded) { _last = Load(); _loaded = true; }
                if (_last is null) return null;
                if (DateTime.UtcNow - _last.SavedAtUtc > MaxAge) { ClearLocked(); return null; }
                return (_last.Point, _last.Out);
            }
        }
    }

    public static void Record(double[] point, double[] outDir)
    {
        lock (Gate)
        {
            _last = new Stored(point.Take(3).ToArray(), outDir.Take(3).ToArray(), DateTime.UtcNow);
            _loaded = true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(_last));
            }
            catch (Exception) { /* 저장 실패해도 메모리 기억은 쓴다 */ }
        }
    }

    public static void Clear() { lock (Gate) ClearLocked(); }

    private static void ClearLocked()
    {
        _last = null;
        _loaded = true;
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (Exception) { }
    }

    private static Stored? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var s = System.Text.Json.JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath));
            return s is { Point.Length: 3, Out.Length: 3 } ? s : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>시험용 — 파일을 다시 읽게 한다.</summary>
    internal static void ResetForTest() { lock (Gate) { _last = null; _loaded = false; } }
}
