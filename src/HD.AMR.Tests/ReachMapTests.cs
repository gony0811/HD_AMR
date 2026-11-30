using HD.AMR.App.Service;
using HD.AMR.App.Service.Motion;

namespace HD.AMR.Tests;

/// <summary>
/// 리치 맵. 역기구학을 델리게이트로 주입받으므로 하드웨어 없이 판정 순서·좌표 규약·출력을 검증한다.
///
/// 가상 로봇 모델: 코봇 BASE 가 차체 원점 위 1650mm(텔레스코픽 0), 어깨는 BASE 위 180mm.
/// <b>TCP 가 어깨에서 2000mm 안이면 IK 가 풀린다</b> — FR5-WML 리치(1900)+여유를 흉내 낸 구 모델이다.
/// </summary>
public class ReachMapTests
{
    private static readonly double[] Mount = { 0, 0, 1650, 0, 0, 0 };

    private static ReachMapRobot Robot(double minFlange = 350) => new(
        MountAtHome: Mount,
        ToolLengthMm: 370,
        Limits: new PostureLimits(
            JointMinDeg: Enumerable.Repeat(-175.0, 6).ToArray(),
            JointMaxDeg: Enumerable.Repeat(175.0, 6).ToArray(),
            MinFlangeReachMm: minFlange),
        OpticalAxis: ToolAxisDir.MinusZ);

    // 세 자세가 서로 다른 자리여야 차례 풀이를 볼 수 있다 — 운영 기본값(②=정렬 준비=300) 대신 ② 400 으로 고정한다.
    private static ReachMapSpec Spec(string wall, double[] xs, double[]? ys = null, double[]? zs = null, double[]? hs = null)
        => new(new[] { wall }, hs ?? new[] { 0.0 }, xs, ys ?? new[] { 0.0 }, zs ?? new[] { 1830.0 }, ApproachStandoffMm: 400);

    /// <summary>TCP 가 어깨에서 <paramref name="reach"/> 안이면 고정 관절각을 돌려준다. J6 은 일부러 한계 밖.</summary>
    private static Func<double[], CancellationToken, Task<double[]?>> SphereIk(double reach = 2000, List<double[]>? queried = null)
        => (pose, _) =>
        {
            queried?.Add(pose);
            var dz = pose[2] - 180.0;
            var d = Math.Sqrt(pose[0] * pose[0] + pose[1] * pose[1] + dz * dz);
            return Task.FromResult<double[]?>(d <= reach ? new[] { 0.0, -60, 90, -120, 40, 300 } : null);
        };

    [Fact]
    public void 범위는_끝값을_포함한다()
    {
        Assert.Equal(new[] { 800.0, 1000, 1200 }, ReachMapSpec.Range(800, 1200, 200));
        Assert.Equal(new[] { 500.0 }, ReachMapSpec.Range(500, 900, 0));
    }

    [Fact]
    public async Task 벽에_가까우면_뻗음부족_적당하면_도달_멀면_IK실패()
    {
        // 2450: 초점 자세(TCP = 면)까지 BASE 거리 ≈ 2457 < 2500 이라 IK 를 부르고, 가짜 리치 2000 밖이라 실패한다.
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 900.0, 1300, 2450 }), Robot(), SphereIk());

        Assert.Equal(ReachStatus.FlangeShort, r.Cells[0].Status);   // 900 − 400 − 370 = 130 < 350
        Assert.Equal(130, r.Cells[0].FlangeReachMm, 6);
        Assert.Equal(ReachStatus.Ok, r.Cells[1].Status);
        Assert.Equal(ReachStatus.IkFailed, r.Cells[2].Status);
    }

    [Fact]
    public async Task 수직벽의_x_는_정차_이격과_같다()
    {
        // BASE 가 차체 원점 위에 있으므로 면까지 법선거리 = x.
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1200.0 }), Robot(), SphereIk());
        Assert.Equal(1200, r.Cells[0].NormalDistanceMm, 6);
    }

    [Fact]
    public async Task J6_은_판정에서_뺀다()
    {
        // 가짜 IK 의 J6=300° 는 ±175 한계 밖이지만 운영은 J6 을 따로 절대각으로 맞추므로 도달이어야 한다.
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), Robot(), SphereIk());
        Assert.Equal(ReachStatus.Ok, r.Cells[0].Status);
        Assert.Equal(0, r.Cells[0].FocusJointsDeg![5]);
    }

    // 운영 ② 출발 자세가 있으면 ② 해를 그 자세 기준으로 본다 — 손목을 뒤집은 해로만 닿으면 '도달' 이 아니다.
    [Fact]
    public async Task 출발_자세와_가지가_다르면_가지전환()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 0.0, -60, 90, -120, -40, 0 } },
        };
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot, SphereIk());   // 가짜 IK 는 J5 +40

        Assert.Equal(ReachStatus.BranchChange, r.Cells[0].Status);
        Assert.Contains("손목 반전", r.Cells[0].Reason);
        Assert.False(r.Cells[0].Usable);
    }

    // 기본 비틀림에서 손목 반전으로만 닿아도 비틀림을 180° 바꿔 같은 가지로 닿으면 도달이다 — 운영 ② 는 J6 180° 쪽
    // 비틀림으로 진입한다(실기 2026-11-17 18:47 R03C13 -7·-8 거짓 거부).
    [Fact]
    public async Task 비틀림_180도_반대로_같은_가지면_도달()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 0.0, -60, 90, -120, 40, 0 } },
        };
        var poses = new List<double[]>();
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot, (pose, _) =>
        {
            poses.Add(pose);
            var j5 = poses.Count <= 3 ? -40.0 : 40.0;   // 기본 비틀림(②·정렬·초점) = 손목 반전, 반대 비틀림 = 같은 가지
            return Task.FromResult<double[]?>(new[] { 0.0, -60, 90, -120, j5, 0 });
        });

        Assert.Equal(ReachStatus.Ok, r.Cells[0].Status);
        Assert.Contains("비틀림 180°", r.Cells[0].Reason);
        Assert.Equal(6, poses.Count);
        Assert.Equal(6, r.IkCalls);
        Assert.Equal(poses[0][0], poses[3][0], 6);   // 같은 위치, 자세만 다르다
        var d = Math.Abs(((poses[3][5] - poses[0][5]) % 360 + 540) % 360 - 180);
        Assert.True(d > 1 || Math.Abs(poses[3][3] - poses[0][3]) > 1);
    }

    // 최근접 해가 손목 반전이어도 같은 자세의 다른 해가 같은 가지면 도달 — 운영 ② 는 해를 전부 받아 손목 유지 해부터 고른다
    // (실기 2026-12-01 SM L2-R01C08-1: 최근접 J5 +90→−28°, 같은 가지 해 J5 +28° 로 5회 거짓 제외).
    [Fact]
    public async Task 최근접_해가_손목_반전이어도_같은_가지_해가_있으면_도달()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 0.0, -60, 90, -120, 40, 0 } },
        };
        var same = new[] { 0.0, -60, 90, -120, 40, 0 };
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot,
            (pose, _, seed, _) => Task.FromResult<double[]?>(
                seed is { Length: 6 } && seed[4] > 0 && seed[3] == -120 && seed[0] == 0 && seed[1] == -60 && seed[2] == 90 && seed[5] == 0
                    && ReferenceEquals(seed, robot.StartJointsByWall!["SM"]) ? new[] { 0.0, -60, 90, -120, -40, 0 } : same),
            null, null, default,
            (pose, _, seed, _) => Task.FromResult<IReadOnlyList<double[]>>(new[] { new[] { 0.0, -60, 90, -120, -40, 0 }, same }));

        Assert.Equal(ReachStatus.Ok, r.Cells[0].Status);
        Assert.Contains("같은 가지 해", r.Cells[0].Reason);
    }

    [Fact]
    public async Task 해_전부가_손목_반전이면_가지전환_그대로()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 0.0, -60, 90, -120, -40, 0 } },
        };
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot,
            (pose, _, _, _) => Task.FromResult<double[]?>(new[] { 0.0, -60, 90, -120, 40, 0 }), null, null, default,
            (pose, _, _, _) => Task.FromResult<IReadOnlyList<double[]>>(new[] { new[] { 0.0, -60, 90, -120, 40, 0 } }));

        Assert.Equal(ReachStatus.BranchChange, r.Cells[0].Status);
    }

    // 같은 상황을 FR5 모델(현 장비 장착·검사 툴)로 — 정차 1340mm, 맨 위 가로 용접선 시작점(차체 y −540, 바닥 2363mm).
    [Fact]
    public async Task SM_맨위_용접선_시작점은_작업준비_출발로_같은_가지로_닿는다()
    {
        var kin = Fr5Kinematics.Fr5Wml;
        var tool = Fr5Kinematics.InspectionTool;
        var limits = PostureLimits.Default.Normalized();
        var ready = new[] { -0.483, -20.153, 127.336, -107.386, 89.908, -179.607 };
        var robot = new ReachMapRobot(new double[] { 0, 0, 927, 0, 0, 180 }, ApproachReach.ToolLengthMm(tool), limits,
            ToolAxisDir.PlusZ, Envelope: CobotEnvelope.Default,
            StartJointsByWall: new Dictionary<string, double[]> { ["SM"] = ready });
        var spec = new ReachMapSpec(new[] { "SM" }, new[] { 0.0 }, new[] { 1340.0 }, new[] { -540.0 },
            new[] { ReachStationFrame.CellZMm("SM", 2363) }, ApproachStandoffMm: 400);

        var before = await ReachMap.BuildAsync(spec, robot, ReachMapService.OfflineInverseKin(kin, tool, limits, CobotEnvelope.Default, 180));
        var after = await ReachMap.BuildAsync(spec, robot, ReachMapService.OfflineInverseKin(kin, tool, limits, CobotEnvelope.Default, 180),
            null, null, default, ReachMapService.OfflineInverseKinAll(kin, tool));

        Assert.True(after.Cells[0].Usable, $"수정 후: {after.Cells[0].Status} {after.Cells[0].Reason} (수정 전: {before.Cells[0].Status} {before.Cells[0].Reason})");
    }

    [Fact]
    public async Task 반대_비틀림도_손목_반전이면_가지전환_그대로()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 0.0, -60, 90, -120, -40, 0 } },
        };
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot, SphereIk());

        Assert.Equal(ReachStatus.BranchChange, r.Cells[0].Status);
        Assert.DoesNotContain("비틀림 180°", r.Cells[0].Reason);
    }

    [Fact]
    public async Task 출발_자세와_같은_가지면_종전대로_도달()
    {
        var robot = Robot() with
        {
            StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = new[] { 10.0, -50, 80, -110, 30, 0 } },
        };
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot, SphereIk());

        Assert.Equal(ReachStatus.Ok, r.Cells[0].Status);
    }

    // ② IK 에 출발 자세를 시드로 넘기고, 정렬 준비·초점은 앞 자세 해를 넘긴다.
    [Fact]
    public async Task 시드는_출발_자세_그다음_앞_자세_해()
    {
        var start = new[] { 1.0, -61, 91, -121, 41, 0 };
        var seeds = new List<double[]?>();
        var robot = Robot() with { StartJointsByWall = new Dictionary<string, double[]> { ["SM"] = start } };
        await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), robot,
            (pose, _, seed, _) => { seeds.Add(seed); return Task.FromResult<double[]?>(new[] { 0.0, -60, 90, -120, 40, 0 }); });

        Assert.Equal(3, seeds.Count);
        Assert.Same(start, seeds[0]);
        Assert.Equal(new[] { 0.0, -60, 90, -120, 40, 0 }, seeds[1]);
    }

    [Fact]
    public async Task 접근_정렬준비_초점_세_자세를_차례로_푼다()
    {
        // 수직벽 정면, BASE 가 차체 원점 위 — TCP 의 BASE x = 정차 이격 − 면 후퇴(400 / 300 / 0).
        var queried = new List<double[]>();
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), Robot(), SphereIk(queried: queried));

        Assert.Equal(ReachStatus.Ok, r.Cells[0].Status);
        Assert.Equal(new[] { 900.0, 1000, 1300 }, queried.Select(p => Math.Round(p[0], 6)));
        Assert.Equal(3, r.IkCalls);
        Assert.NotNull(r.Cells[0].AlignJointsDeg);
    }

    [Fact]
    public async Task 초점에서만_안_닿으면_초점_사유로_남는다()
    {
        // TCP 가 BASE 에서 1200mm 넘게 나가면 IK 실패 — ②(900)·정렬 준비(1000)는 풀리고 초점(1300)만 막힌다.
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), Robot(),
            (pose, _) => Task.FromResult<double[]?>(pose[0] <= 1200 ? new[] { 0.0, -60, 90, -120, 40, 0 } : null));

        Assert.Equal(ReachStatus.IkFailed, r.Cells[0].Status);
        Assert.StartsWith("초점 IK 실패", r.Cells[0].Reason);
        Assert.NotNull(r.Cells[0].AlignJointsDeg);
        Assert.Null(r.Cells[0].FocusJointsDeg);
    }

    [Fact]
    public async Task 천장은_최소_뻗음_규칙을_적용하지_않는다()
    {
        // 천장까지 BASE 법선 거리 2600 − 1650 = 950 → 플랜지 뻗음 950 − 400 − 370 = 180 < 350.
        // 수직벽이면 뻗음부족이지만 천장(T)은 규칙 제외(2026-11-13) — IK·자세가 통과하면 도달이다.
        var r = await ReachMap.BuildAsync(Spec("T", new[] { 300.0 }, zs: new[] { 2600.0 }), Robot(), SphereIk());

        Assert.Equal(180, r.Cells[0].FlangeReachMm, 6);
        Assert.NotEqual(ReachStatus.FlangeShort, r.Cells[0].Status);
        Assert.True(r.Cells[0].Usable, r.Cells[0].Reason);
    }

    [Fact]
    public async Task 바닥은_높이를_훑지_않는다()
    {
        var spec = Spec("B", new[] { 800.0, 1000 }, zs: new[] { 0.0, 1000, 2000 });
        var r = await ReachMap.BuildAsync(spec, Robot(), SphereIk());

        Assert.Equal(2, spec.CellCount);
        Assert.Equal(2, r.Cells.Count);
        Assert.All(r.Cells, c => Assert.Equal(0, c.Zmm));
    }

    [Fact]
    public async Task 너무_멀면_IK_를_부르지_않는다()
    {
        var queried = new List<double[]>();
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 3500.0 }), Robot(), SphereIk(queried: queried));

        Assert.Equal(ReachStatus.OutOfRange, r.Cells[0].Status);
        Assert.Empty(queried);
        Assert.Equal(0, r.IkCalls);
    }

    [Fact]
    public async Task IK_예외는_사유로_남는다()
    {
        var r = await ReachMap.BuildAsync(Spec("SM", new[] { 1300.0 }), Robot(),
            (_, _) => throw new InvalidOperationException("역기구학(GetInverseKin) 실패 (errcode=38). 상세"));

        Assert.Equal(ReachStatus.IkFailed, r.Cells[0].Status);
        Assert.Contains("errcode=38", r.Cells[0].Reason);
    }

    [Fact]
    public async Task 요약은_도달이_가장_많은_x_를_짚는다()
    {
        var spec = Spec("SM", new[] { 900.0, 1300, 2600 }, ys: new[] { -400.0, 0, 400 });
        var r = await ReachMap.BuildAsync(spec, Robot(), SphereIk());

        Assert.Contains("최다 도달 x=1300mm (3/3)", r.SummaryText());
        var csv = r.ToCsv().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2 + r.Cells.Count, csv.Length);   // 주석 1줄 + 머리글 1줄 + 셀
    }

    [Fact]
    public async Task 미정의_wall_code_는_거부한다()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ReachMap.BuildAsync(Spec("ZZ", new[] { 1300.0 }), Robot(), SphereIk()));
    }
}
