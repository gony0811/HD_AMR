namespace HD.AMR.App.Service.Motion;

/// <summary>
/// 코봇 자기 간섭 외곽 — 팔 링크·검사 툴이 <b>AMR 차체·받침 기둥·신호탑</b>에 닿는지 관절각만으로 판정한다
/// (컨트롤러 없이, 탱크 면과 무관). 팔·툴 치수는 장비 STEP(E26003-E-A000-000-0, 2026-11-01 파싱) 실측이다.
///
/// <b>설치 치수는 appsettings 의 <c>"CobotEnvelope"</c> 섹션(<see cref="CobotEnvelopeSettings"/>)으로 정한다.</b>
/// 현재 장비(2026-11-19)는 리프트(CTD-LF144)를 떼어 내고 차체(767mm) 위 160mm 고정 기둥에 BASE 를 얹었다 —
/// BASE 높이 927mm, 스트로크는 판정에 쓰지 않는다(<see cref="LiftInstalled"/> = false).
///
/// <b>왜 필요한가.</b> 컨트롤러 역기구학은 같은 TCP 에 최대 8개 해를 주고 그중 하나는 상완이 기둥·차체 옆으로
/// 늘어지는 elbow-down 가지다 — 수직벽 한가운데처럼 흔한 목표에서도 팔꿈치가 차체·기둥 안으로 들어간다.
/// 관절 한계·특이점 여유(<see cref="PostureLimits"/>)는 이것을 거르지 못한다.
///
/// 좌표: AMR 차체 기준 mm(+X 전방·+Y 좌측·z 바닥 위). 코봇 BASE 는 차체 중심 위 <see cref="BaseHeightMm"/>
/// (리프트가 있으면 + 스트로크), BASE 축은 차체 축을 z 둘레로 장착 yaw(T_A_B rz)만큼 돌린 것으로 둔다(rx·ry 는 작아 무시).
/// 링크는 캡슐(선분 + 반경), 검사 툴은 몸체 중심부 원통(<see cref="ToolSegments"/>)으로 감싸고, 장애물은 차체 좌표
/// 축정렬 상자다. ACS 리치·간섭 시뮬레이터(HD.Acs.Core.Reach)의 자기 간섭과 같은 모델.
/// </summary>
public sealed record CobotEnvelope
{
    /// <summary>차체 바닥 → 코봇 BASE 면 높이(리프트가 있으면 스트로크 0 기준) [mm]. 차체 767 + 고정 기둥 160.</summary>
    public double BaseHeightMm { get; init; } = 927;

    /// <summary>
    /// true 면 BASE 가 리프트 위라 <see cref="Evaluate"/> 의 스트로크만큼 오르내린다. false(고정 기둥)면 스트로크를 무시한다 —
    /// 텔레스코픽 설정·ACS 지령과 무관하게 BASE 는 <see cref="BaseHeightMm"/> 에 있다.
    /// </summary>
    public bool LiftInstalled { get; init; }

    public double AmrFrontMm { get; init; } = 395;
    public double AmrRearMm { get; init; } = 365;
    public double AmrHalfWidthMm { get; init; } = 350;

    /// <summary>차체 윗면 높이 [mm].</summary>
    public double AmrHeightMm { get; init; } = 767;

    /// <summary>
    /// 차체 윗면 전장품 커버 꼭대기 높이(바닥 기준) [mm] — 차체 윗면 전체(차체 평면 크기)를 덮는다. 0 이하이거나
    /// <see cref="AmrHeightMm"/> 이하면 커버 없음. 현 장비 값은 설정(<see cref="CobotEnvelopeSettings.CoverTopMm"/> = 920)이
    /// 준다(실기 2026-12-01 01:08 SM 복귀: 모델이 커버를 몰라 J6 가 커버 위 80mm 까지 내려오는 직선 복귀를 여유 280mm 로
    /// 보고 통과시켜 운영자 EMO).
    /// </summary>
    public double CoverTopMm { get; init; }

    /// <summary>커버를 반영한 차체 위 장애물 꼭대기 — 기둥·신호탑은 이 높이부터 선다.</summary>
    public double DeckTopMm => Math.Max(AmrHeightMm, CoverTopMm);

    /// <summary>받침 기둥 사각 단면 반폭 [mm] — 차체 중심, 차체 윗면 → BASE.</summary>
    public double ColumnHalfMm { get; init; } = 100;

    /// <summary>받침 기둥 이름(간섭 사유에 쓴다).</summary>
    public string ColumnName => LiftInstalled ? "리프트 기둥" : "고정 기둥";

    /// <summary>차체 윗면 신호탑(SWTEL) — 후방 77~225 · 좌우 ±108 · 차체 윗면 위 46 [mm].</summary>
    public double TowerRearFromMm { get; init; } = 77;
    public double TowerRearToMm { get; init; } = 225;
    public double TowerHalfWidthMm { get; init; } = 108;
    public double TowerHeightMm { get; init; } = 46;

    /// <summary>신호탑 꼭대기 높이 [mm] — 차체 위 장애물 꼭대기(커버 포함) + <see cref="TowerHeightMm"/>.
    /// 신호탑이 커버 위에 있는지 몰라 높은 쪽(안전 쪽)으로 둔다.</summary>
    public double TowerTopMm => DeckTopMm + TowerHeightMm;

    /// <summary>J2·J3 축 방향 가로 오프셋 — 어깨(상완 위치)·팔꿈치 이후(전완 위치) [mm].</summary>
    public double ShoulderOffsetMm { get; init; } = 185;
    public double ForearmOffsetMm { get; init; } = 45;

    public double ShoulderRadiusMm { get; init; } = 70;
    public double UpperArmRadiusMm { get; init; } = 60;
    public double ElbowRadiusMm { get; init; } = 55;
    public double ForearmRadiusMm { get; init; } = 50;
    public double WristRadiusMm { get; init; } = 45;

    /// <summary>
    /// 검사 툴 외곽(자기 간섭용) — 플랜지 면에서 광축(+Z) 방향 원통. STEP(E26003-E-A200) 몸체 브래킷(CAMETA BKT)
    /// 축 0~293 · 반경 169 만 쓴다. 한쪽에 치우친 브래킷·D435i(반경 ≤245)·조명 막대(반경 ≤234)는 J6 각에 따라 위치가
    /// 달라 회전 대칭으로 감싸면 실기 홈 자세(툴 수평, 차체 윗면 위 209mm)부터 간섭으로 잘못 거부된다 — 그 부분은
    /// 판정하지 않는다(탱크 면 판정은 ACS 시뮬레이터가 전체 외곽으로 보수적으로 한다).
    /// </summary>
    public IReadOnlyList<(string Name, double FromMm, double ToMm, double RadiusMm)> ToolSegments { get; init; } = new[]
    {
        ("검사 툴(몸체)", 0.0, 293.0, 169.0),
    };

    private static volatile CobotEnvelope _configured = FromSettings(new CobotEnvelopeSettings());
    private static volatile CobotEnvelope _default = _configured;

    /// <summary>
    /// 앱 전체가 쓰는 외곽 — appsettings 치수(<see cref="Configured"/>)에 파라미터 <see cref="BaseHeightKey"/> 가 있으면
    /// BASE 높이만 덮어쓴 값(<see cref="ApplyBaseHeight"/>).
    /// </summary>
    public static CobotEnvelope Default => _default;

    /// <summary>appsettings <c>"CobotEnvelope"</c> 로 정한 외곽(파라미터 반영 전). 설정하지 않았으면 코드 기본값 = 현 장비.</summary>
    public static CobotEnvelope Configured => _configured;

    /// <summary>appsettings 값으로 외곽을 정한다(기동 때). 값이 맞지 않으면 예외 — 기동을 멈춰 잘못된 모델로 돌지 않게 한다.</summary>
    public static CobotEnvelope Configure(CobotEnvelopeSettings? settings)
    {
        var env = FromSettings(settings ?? new CobotEnvelopeSettings());
        _configured = env;
        _default = env;
        return env;
    }

    /// <summary>코봇 BASE 높이 덮어쓰기 파라미터 키 [mm, 차체 바닥 → BASE 장착면]. 비어 있으면 appsettings 값을 쓴다.</summary>
    public const string BaseHeightKey = "cobot.baseHeightMm";

    /// <summary>파라미터 허용 범위 [mm] — 차체 윗면 아래이거나 지나치게 높으면 설정 실수로 본다.</summary>
    public const double MinBaseHeightMm = 800, MaxBaseHeightMm = 2500;

    /// <summary>
    /// 파라미터 문자열로 <see cref="Default"/> 의 BASE 높이를 덮어쓴다(기동·저장·삭제 때). 다른 치수는 <see cref="Configured"/> 그대로.
    /// 비어 있으면 appsettings 값으로 되돌리고 true, 숫자가 아니거나 범위(차체 윗면 이상, 800~2500) 밖이면 appsettings 값을 쓰고 false.
    /// </summary>
    public static bool ApplyBaseHeight(string? raw)
    {
        var cfg = _configured;
        var ok = double.TryParse(raw, System.Globalization.NumberStyles.Float,
                     System.Globalization.CultureInfo.InvariantCulture, out var v)
                 && double.IsFinite(v) && v is >= MinBaseHeightMm and <= MaxBaseHeightMm && v >= cfg.DeckTopMm;
        _default = ok ? cfg with { BaseHeightMm = v } : cfg;
        return ok || string.IsNullOrWhiteSpace(raw);
    }

    /// <summary>설정 → 외곽. 팔 링크 치수(어깨·상완 오프셋/반경)는 로봇 고유값이라 코드 기본값을 그대로 쓴다.</summary>
    public static CobotEnvelope FromSettings(CobotEnvelopeSettings s)
    {
        s.Validate();
        return new CobotEnvelope
        {
            BaseHeightMm = s.EffectiveBaseHeightMm,
            LiftInstalled = s.LiftInstalled,
            AmrFrontMm = s.BodyFrontMm,
            AmrRearMm = s.BodyRearMm,
            AmrHalfWidthMm = s.BodyWidthMm / 2,
            AmrHeightMm = s.BodyHeightMm,
            CoverTopMm = s.CoverTopMm,
            ColumnHalfMm = s.ColumnWidthMm / 2,
            TowerRearFromMm = s.TowerRearFromMm,
            TowerRearToMm = s.TowerRearToMm,
            TowerHalfWidthMm = s.TowerWidthMm / 2,
            TowerHeightMm = s.TowerHeightMm,
            ToolSegments = new[] { ("검사 툴(몸체)", 0.0, s.ToolBodyLengthMm, s.ToolBodyRadiusMm) },
            ToolOuterRadiusMm = s.ToolOuterRadiusMm,
        };
    }

    public override string ToString() =>
        $"BASE {BaseHeightMm:0}mm({(LiftInstalled ? "리프트 + 스트로크" : "고정")}), 차체 +{AmrFrontMm:0}/−{AmrRearMm:0}×±{AmrHalfWidthMm:0}×{AmrHeightMm:0}" +
        (CoverTopMm > AmrHeightMm ? $"(전장 커버 {CoverTopMm:0})" : "") + ", " +
        $"{ColumnName} {ColumnHalfMm * 2:0}×{ColumnHalfMm * 2:0}, 신호탑 꼭대기 {TowerTopMm:0}mm";

    /// <summary>
    /// 관절각 한 벌의 자기 간섭 여유 — 팔 부품마다 차체·신호탑·기둥까지 최단거리 − 반경의 최소 [mm].
    /// 음수면 그만큼 파고든다. 기둥에 붙은 어깨는 기둥과 재지 않는다(BASE 는 기둥 위라 아예 제외).
    /// </summary>
    /// <param name="strokeMm">리프트 스트로크 [mm] — <see cref="LiftInstalled"/> 가 false 면 무시한다.</param>
    /// <param name="mountYawDeg">장착 yaw(T_A_B rz) [도] — BASE +X 가 차체 +X 에서 반시계로 돈 각.</param>
    public SelfClearance Evaluate(Fr5Kinematics kin, double[] jointsDeg, double strokeMm, double mountYawDeg)
    {
        var fr = kin.Frames(jointsDeg);
        var baseZ = BaseHeightMm + (LiftInstalled ? strokeMm : 0);
        var yaw = mountYawDeg * Math.PI / 180;
        double cy = Math.Cos(yaw), sy = Math.Sin(yaw);

        double[] Amr(double[] p) => new[] { cy * p[0] - sy * p[1], sy * p[0] + cy * p[1], p[2] + baseZ };
        double[] O(int i) => new[] { fr[i][0, 3], fr[i][1, 3], fr[i][2, 3] };
        double[] Z(int i) => new[] { fr[i][0, 2], fr[i][1, 2], fr[i][2, 2] };
        double[] Along(double[] p, double[] axis, double mm) => new[] { p[0] + axis[0] * mm, p[1] + axis[1] * mm, p[2] + axis[2] * mm };

        var z1 = Z(1);
        var z6 = Z(6);
        var s1 = Along(O(1), z1, ShoulderOffsetMm);
        var e1 = Along(O(2), z1, ShoulderOffsetMm);
        var e2 = Along(O(2), z1, ForearmOffsetMm);
        var w1 = Along(O(3), z1, ForearmOffsetMm);

        var parts = new List<(string Name, double[] A, double[] B, double R, bool NearColumn)>
        {
            ("어깨(J2)", O(1), s1, ShoulderRadiusMm, true),
            ("상완", s1, e1, UpperArmRadiusMm, false),
            ("팔꿈치(J3)", e1, e2, ElbowRadiusMm, false),
            ("전완", e2, w1, ForearmRadiusMm, false),
            ("손목1(J4)", w1, O(4), WristRadiusMm, false),
            ("손목2(J5)", O(4), O(5), WristRadiusMm, false),
            ("손목3(J6)", O(5), O(6), WristRadiusMm, false),
        };
        var armCount = parts.Count;
        foreach (var t in ToolSegments)
            parts.Add((t.Name, Along(O(6), z6, t.FromMm), Along(O(6), z6, t.ToMm), t.RadiusMm, false));

        var deck = DeckTopMm;
        var boxes = new List<(string Name, double[] Min, double[] Max)>
        {
            ("AMR 차체", new[] { -AmrRearMm, -AmrHalfWidthMm, 0 }, new[] { AmrFrontMm, AmrHalfWidthMm, AmrHeightMm }),
        };
        if (CoverTopMm > AmrHeightMm)
            boxes.Add(("전장 커버", new[] { -AmrRearMm, -AmrHalfWidthMm, AmrHeightMm }, new[] { AmrFrontMm, AmrHalfWidthMm, CoverTopMm }));
        boxes.Add(("신호탑", new[] { -TowerRearToMm, -TowerHalfWidthMm, deck }, new[] { -TowerRearFromMm, TowerHalfWidthMm, TowerTopMm }));
        if (baseZ > deck)
            boxes.Add((ColumnName, new[] { -ColumnHalfMm, -ColumnHalfMm, deck }, new[] { ColumnHalfMm, ColumnHalfMm, baseZ }));

        // 검사 툴은 끝이 평평한 원통이다 — 캡슐(끝 반구)로 재면 플랜지 뒤로 반경(169mm)만큼 없는 부분이 생겨, 툴을 수평으로
        // 차체 앞 끝 위에 둔 자세(진입점·복귀 끝점)를 실제보다 훨씬 가깝게(커버 반영 시 간섭으로) 본다. 원통 겉면 표본으로 잰다.
        var x6 = new[] { fr[6][0, 0], fr[6][1, 0], fr[6][2, 0] };
        var y6 = new[] { fr[6][0, 1], fr[6][1, 1], fr[6][2, 1] };

        var best = new SelfClearance(double.PositiveInfinity, "", "");
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var a = Amr(p.A);
            var b = Amr(p.B);
            foreach (var box in boxes)
            {
                if (p.NearColumn && box.Name == ColumnName) continue;
                var cl = i < armCount
                    ? SegmentBoxDistanceMm(a, b, box.Min, box.Max) - p.R
                    : CylinderBoxClearanceMm(p.A, p.B, x6, y6, p.R, Amr, box.Min, box.Max);
                if (cl < best.ClearanceMm) best = new SelfClearance(cl, p.Name, box.Name);
            }
        }

        // 팔 링크끼리 — 팔꿈치를 크게 접으면 손목·검사 툴이 어깨·상완 쪽으로 말려 들어간다(실기 2026-11-25 13:28 PU 높은 용접선
        // 복귀의 면 여유 확보 이동: J3 142°→167°, 모델상 툴–어깨 9mm, 운영자 EMO). 거리에서 반경과 LinkMarginMm 를 뺀 값을 여유로 본다.
        if (CheckLinkCollision)
        {
            var near = new[] { parts[0], parts[1] };                     // 어깨(J2)·상완
            var far = parts.Where(p => p.Name is "손목2(J5)" or "손목3(J6)")
                           .Concat(parts.Skip(7)).ToArray();              // 손목2·3 + 검사 툴
            foreach (var f in far)
            foreach (var n in near)
            {
                var cl = SegmentSegmentDistanceMm(f.A, f.B, n.A, n.B) - f.R - n.R - LinkMarginMm;
                if (cl < best.ClearanceMm) best = new SelfClearance(cl, f.Name, $"코봇 {n.Name}");
            }
        }
        return best;
    }

    /// <summary>팔 링크끼리(손목2·3·검사 툴 ↔ 어깨·상완) 간섭도 본다. 끄면 차체·기둥·신호탑만(종전).</summary>
    public bool CheckLinkCollision { get; init; } = true;

    /// <summary>팔 링크끼리 판정의 추가 여유 [mm] — 캡슐 반경 위에 더 둔다(모델 오차·실물 케이블).</summary>
    public double LinkMarginMm { get; init; } = 30;

    /// <summary>두 선분 사이 최단 거리 [입력 단위] — 닫힌 형태(Ericson, Real-Time Collision Detection 5.1.9).</summary>
    public static double SegmentSegmentDistanceMm(double[] p1, double[] q1, double[] p2, double[] q2)
    {
        double[] d1 = { q1[0] - p1[0], q1[1] - p1[1], q1[2] - p1[2] };
        double[] d2 = { q2[0] - p2[0], q2[1] - p2[1], q2[2] - p2[2] };
        double[] r = { p1[0] - p2[0], p1[1] - p2[1], p1[2] - p2[2] };
        static double Dot(double[] u, double[] v) => u[0] * v[0] + u[1] * v[1] + u[2] * v[2];
        double a = Dot(d1, d1), e = Dot(d2, d2), f = Dot(d2, r);
        double s, t;
        const double eps = 1e-9;
        if (a <= eps && e <= eps) { s = t = 0; }
        else if (a <= eps) { s = 0; t = Math.Clamp(f / e, 0, 1); }
        else
        {
            var c = Dot(d1, r);
            if (e <= eps) { t = 0; s = Math.Clamp(-c / a, 0, 1); }
            else
            {
                var b = Dot(d1, d2);
                var denom = a * e - b * b;
                s = denom > eps ? Math.Clamp((b * f - c * e) / denom, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0) { t = 0; s = Math.Clamp(-c / a, 0, 1); }
                else if (t > 1) { t = 1; s = Math.Clamp((b - c) / a, 0, 1); }
            }
        }
        double dx = p1[0] + d1[0] * s - (p2[0] + d2[0] * t);
        double dy = p1[1] + d1[1] * s - (p2[1] + d2[1] * t);
        double dz = p1[2] + d1[2] * s - (p2[2] + d2[2] * t);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// 관절각 한 벌에서 팔·검사 툴이 면 평면에서 떨어진 최소 거리 [mm](BASE 좌표). 음수면 면을 넘어간다.
    /// <paramref name="wallPointBase"/> 는 면 위의 한 점, <paramref name="wallOutBase"/> 는 면에서 코봇 쪽을 향하는 단위 법선.
    /// 팔 링크는 캡슐, 검사 툴은 플랜지에서 몸체 끝까지 전체 외곽 반경(<see cref="ToolOuterRadiusMm"/>) 원통으로 본다 —
    /// J6 각을 몰라도 안전 쪽이다. 직접 진입 MoveJ 경로가 면 쪽으로 휘둘리는지 보는 데 쓴다.
    /// </summary>
    public (double ClearanceMm, string Part) WallClearance(Fr5Kinematics kin, double[] jointsDeg, double[] wallPointBase, double[] wallOutBase)
    {
        var fr = kin.Frames(jointsDeg);
        double[] O(int i) => new[] { fr[i][0, 3], fr[i][1, 3], fr[i][2, 3] };
        double[] Z(int i) => new[] { fr[i][0, 2], fr[i][1, 2], fr[i][2, 2] };
        double[] Along(double[] q, double[] axis, double mm) => new[] { q[0] + axis[0] * mm, q[1] + axis[1] * mm, q[2] + axis[2] * mm };
        double H(double[] q) => (q[0] - wallPointBase[0]) * wallOutBase[0] + (q[1] - wallPointBase[1]) * wallOutBase[1]
                              + (q[2] - wallPointBase[2]) * wallOutBase[2];

        var z1 = Z(1);
        var z6 = Z(6);
        var s1 = Along(O(1), z1, ShoulderOffsetMm);
        var e1 = Along(O(2), z1, ShoulderOffsetMm);
        var e2 = Along(O(2), z1, ForearmOffsetMm);
        var w1 = Along(O(3), z1, ForearmOffsetMm);
        var best = (ClearanceMm: double.PositiveInfinity, Part: "");
        void Capsule(string name, double[] a, double[] b, double r)
        {
            var cl = Math.Min(H(a), H(b)) - r;
            if (cl < best.ClearanceMm) best = (cl, name);
        }
        Capsule("어깨(J2)", O(1), s1, ShoulderRadiusMm);
        Capsule("상완", s1, e1, UpperArmRadiusMm);
        Capsule("팔꿈치(J3)", e1, e2, ElbowRadiusMm);
        Capsule("전완", e2, w1, ForearmRadiusMm);
        Capsule("손목1(J4)", w1, O(4), WristRadiusMm);
        Capsule("손목2(J5)", O(4), O(5), WristRadiusMm);
        Capsule("손목3(J6)", O(5), O(6), WristRadiusMm);

        // 검사 툴 원통 — 끝 원판의 테두리가 면에 가장 가깝다: 중심 높이 − 반경 × (광축과 면이 이루는 각의 사인).
        var toolTo = ToolSegments.Count > 0 ? ToolSegments.Max(t => t.ToMm) : 0;
        var along = z6[0] * wallOutBase[0] + z6[1] * wallOutBase[1] + z6[2] * wallOutBase[2];
        var rim = ToolOuterRadiusMm * Math.Sqrt(Math.Max(0, 1 - along * along));
        var tool = Math.Min(H(O(6)), H(Along(O(6), z6, toolTo))) - rim;
        if (tool < best.ClearanceMm) best = (tool, "검사 툴");
        return best;
    }

    /// <summary>검사 툴 전체 외곽 반경 [mm] — D435i 쪽 최대(STEP). 바닥 투영 외곽은 J6 각을 모르고도 안전 쪽으로 이 값을 쓴다.</summary>
    public double ToolOuterRadiusMm { get; init; } = 245;

    /// <summary>
    /// 관절각 한 벌에서 코봇(팔·검사 툴)을 바닥에 투영한 외곽 — 차체 좌표(+X 전방·+Y 좌측) mm 의 볼록 다각형(반시계).
    /// BASE 가 차체 중심 위라 차체 중심도 안에 든다. BASE 높이와 무관하다. 주행 중 장애물 감시 영역에 쓴다.
    /// </summary>
    /// <param name="mountYawDeg">장착 yaw(T_A_B rz) [도].</param>
    public IReadOnlyList<(double X, double Y)> Footprint(Fr5Kinematics kin, double[] jointsDeg, double mountYawDeg)
    {
        var fr = kin.Frames(jointsDeg);
        var yaw = mountYawDeg * Math.PI / 180;
        double cy = Math.Cos(yaw), sy = Math.Sin(yaw);
        double[] O(int i) => new[] { fr[i][0, 3], fr[i][1, 3], fr[i][2, 3] };
        double[] Axis(int i, int col) => new[] { fr[i][0, col], fr[i][1, col], fr[i][2, col] };
        double[] Along(double[] p, double[] axis, double mm) => new[] { p[0] + axis[0] * mm, p[1] + axis[1] * mm, p[2] + axis[2] * mm };

        var pts = new List<(double X, double Y)> { (0, 0) };
        void Add(double bx, double by) => pts.Add((cy * bx - sy * by, sy * bx + cy * by));
        // 링크 끝점마다 반경 원(수평)을 두른다 — 캡슐의 바닥 투영은 두 끝 원의 볼록 껍질 안이다.
        void Disc(double[] p, double r)
        {
            for (var k = 0; k < 12; k++)
            {
                var a = 2 * Math.PI * k / 12;
                Add(p[0] + r * Math.Cos(a), p[1] + r * Math.Sin(a));
            }
        }

        var z1 = Axis(1, 2);
        var s1 = Along(O(1), z1, ShoulderOffsetMm);
        var e1 = Along(O(2), z1, ShoulderOffsetMm);
        var e2 = Along(O(2), z1, ForearmOffsetMm);
        var w1 = Along(O(3), z1, ForearmOffsetMm);
        Disc(O(1), ShoulderRadiusMm); Disc(s1, ShoulderRadiusMm);
        Disc(e1, UpperArmRadiusMm); Disc(e2, ElbowRadiusMm);
        Disc(w1, ForearmRadiusMm); Disc(O(4), WristRadiusMm); Disc(O(5), WristRadiusMm); Disc(O(6), WristRadiusMm);

        // 검사 툴은 반경이 커서(245) 원통 양 끝 테두리를 그대로 투영한다(끝점 + 반경 원으로 잡으면 축 방향으로 반경만큼 길어진다).
        var toolTo = ToolSegments.Count > 0 ? ToolSegments.Max(t => t.ToMm) : 0;
        double[] x6 = Axis(6, 0), y6 = Axis(6, 1), z6 = Axis(6, 2);
        foreach (var along in new[] { 0.0, toolTo })
        {
            var c = Along(O(6), z6, along);
            for (var k = 0; k < 24; k++)
            {
                var a = 2 * Math.PI * k / 24;
                double ca = Math.Cos(a) * ToolOuterRadiusMm, sa = Math.Sin(a) * ToolOuterRadiusMm;
                Add(c[0] + x6[0] * ca + y6[0] * sa, c[1] + x6[1] * ca + y6[1] * sa);
            }
        }
        return ConvexHull(pts);
    }

    /// <summary>볼록 껍질(반시계, Andrew monotone chain).</summary>
    public static IReadOnlyList<(double X, double Y)> ConvexHull(IEnumerable<(double X, double Y)> points)
    {
        var p = points.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count < 3) return p;
        static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var h = new List<(double X, double Y)>(p.Count * 2);
        foreach (var q in p)
        {
            while (h.Count >= 2 && Cross(h[^2], h[^1], q) <= 0) h.RemoveAt(h.Count - 1);
            h.Add(q);
        }
        var lower = h.Count + 1;
        for (var i = p.Count - 2; i >= 0; i--)
        {
            while (h.Count >= lower && Cross(h[^2], h[^1], p[i]) <= 0) h.RemoveAt(h.Count - 1);
            h.Add(p[i]);
        }
        h.RemoveAt(h.Count - 1);
        return h;
    }

    /// <summary>점에서 볼록 다각형(반시계)까지 거리 [입력 단위]. 안쪽이면 0.</summary>
    public static double DistanceToConvex(IReadOnlyList<(double X, double Y)> hull, double x, double y)
    {
        if (hull.Count == 0) return double.PositiveInfinity;
        if (hull.Count == 1) return Math.Sqrt(Math.Pow(x - hull[0].X, 2) + Math.Pow(y - hull[0].Y, 2));
        var inside = hull.Count >= 3;
        var best = double.PositiveInfinity;
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            double ex = b.X - a.X, ey = b.Y - a.Y;
            if (ex * (y - a.Y) - ey * (x - a.X) < 0) inside = false;
            var len2 = ex * ex + ey * ey;
            var t = len2 < 1e-12 ? 0 : Math.Clamp(((x - a.X) * ex + (y - a.Y) * ey) / len2, 0, 1);
            double dx = x - (a.X + ex * t), dy = y - (a.Y + ey * t);
            best = Math.Min(best, Math.Sqrt(dx * dx + dy * dy));
        }
        return inside ? 0 : best;
    }

    /// <summary>끝이 평평한 원통 겉면 표본 — 축 방향 간격 상한 [mm]·둘레 분할 수.</summary>
    private const double CylinderAxialStepMm = 20.0;
    private const int CylinderAngularSteps = 48;

    /// <summary>
    /// 끝이 평평한 원통(축 a→b, 반경 r, 단면 축 u·v)과 축정렬 상자 사이 여유 [mm] — 겉면(옆면 링·양 끝 원판) 표본점의
    /// 상자까지 부호 거리 최소. 표본이 상자 안이면 음수(가장 가까운 면까지 깊이). 상자가 원통 속을 꿰뚫는 얇은 경우는
    /// 축 위 점으로 잡는다. <paramref name="toBox"/> 는 표본점을 상자 좌표로 바꾼다.
    /// </summary>
    internal static double CylinderBoxClearanceMm(
        double[] a, double[] b, double[] u, double[] v, double r, Func<double[], double[]> toBox, double[] min, double[] max)
    {
        var axis = new[] { b[0] - a[0], b[1] - a[1], b[2] - a[2] };
        var len = Math.Sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]);
        var rings = Math.Max(1, (int)Math.Ceiling(len / CylinderAxialStepMm));
        var best = double.PositiveInfinity;

        void Sample(double t, double rad, double ang)
        {
            double c = Math.Cos(ang) * rad, s = Math.Sin(ang) * rad;
            var p = new[]
            {
                a[0] + axis[0] * t + u[0] * c + v[0] * s,
                a[1] + axis[1] * t + u[1] * c + v[1] * s,
                a[2] + axis[2] * t + u[2] * c + v[2] * s,
            };
            var d = SignedPointBoxDistanceMm(toBox(p), min, max);
            if (d < best) best = d;
        }

        for (var k = 0; k <= rings; k++)
        {
            var t = (double)k / rings;
            for (var m = 0; m < CylinderAngularSteps; m++) Sample(t, r, 2 * Math.PI * m / CylinderAngularSteps);
            Sample(t, 0, 0);   // 축 위 — 상자가 원통 속을 꿰뚫는 경우
        }
        foreach (var t in new[] { 0.0, 1.0 })   // 양 끝 원판 안쪽
            foreach (var frac in new[] { 1.0 / 3, 2.0 / 3 })
                for (var m = 0; m < CylinderAngularSteps / 2; m++) Sample(t, r * frac, 4 * Math.PI * m / CylinderAngularSteps);
        return best;
    }

    /// <summary>점–축정렬 상자 부호 거리 [mm] — 바깥이면 최단거리, 안이면 가장 가까운 면까지 거리의 음수.</summary>
    internal static double SignedPointBoxDistanceMm(double[] p, double[] min, double[] max)
    {
        var s = 0.0;
        var inside = true;
        var depth = double.PositiveInfinity;
        for (var i = 0; i < 3; i++)
        {
            if (p[i] < min[i]) { s += (min[i] - p[i]) * (min[i] - p[i]); inside = false; }
            else if (p[i] > max[i]) { s += (p[i] - max[i]) * (p[i] - max[i]); inside = false; }
            else depth = Math.Min(depth, Math.Min(p[i] - min[i], max[i] - p[i]));
        }
        return inside ? -depth : Math.Sqrt(s);
    }

    /// <summary>선분–축정렬 상자 최단거리 [mm]. 선분 위 점에서 상자까지 거리는 볼록이라 삼분 탐색으로 찾는다.</summary>
    public static double SegmentBoxDistanceMm(double[] a, double[] b, double[] min, double[] max)
    {
        double At(double t)
        {
            var s = 0.0;
            for (var i = 0; i < 3; i++)
            {
                var p = a[i] + (b[i] - a[i]) * t;
                var d = p < min[i] ? min[i] - p : p > max[i] ? p - max[i] : 0;
                s += d * d;
            }
            return Math.Sqrt(s);
        }
        double lo = 0, hi = 1;
        for (var k = 0; k < 40 && hi - lo > 1e-4; k++)
        {
            double m1 = lo + (hi - lo) / 3, m2 = hi - (hi - lo) / 3;
            if (At(m1) <= At(m2)) hi = m2; else lo = m1;
        }
        return Math.Min(At((lo + hi) / 2), Math.Min(At(0), At(1)));
    }
}

/// <summary>자기 간섭 여유 — 가장 가까운 부품과 장애물. ClearanceMm &lt; 0 이면 간섭.</summary>
public sealed record SelfClearance(double ClearanceMm, string Part, string Obstacle)
{
    public bool Collides => ClearanceMm < 0;

    public override string ToString() => $"{Part} ↔ {Obstacle} {ClearanceMm:0}mm";
}
