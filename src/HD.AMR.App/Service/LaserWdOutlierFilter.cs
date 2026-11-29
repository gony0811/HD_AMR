namespace HD.AMR.App.Service;

/// <summary>
/// WD(광축 거리) 측정용 단일 채널 튐 걸러내기. WD 는 CH1~3 평균이라 한 채널이 비드·판 모서리·다른 판을 보면
/// 튄 양의 1/3 만큼 거리가 끌려간다(허용오차 ±1mm). 한 채널만 나머지 두 채널과 크게 다르고 나머지 둘은 서로 맞으면,
/// 그 채널 값을 나머지 둘의 평균으로 바꿔 두 채널 평균 거리를 쓴다.
///
/// ④ 틸트 보정의 가드(<see cref="LaserTiltCorrector.FindOutlierChannel"/>, 10mm/5mm)보다 엄격하다 — WD 단계는
/// 틸트 보정 직후라 면이 평행(세 채널 차 ≲1mm)하므로 4mm 튐(평균 1.3mm 오차)도 잡아야 한다.
/// 실제 면 기울기로 오판하지 않는 한계: CH2 는 CH1·CH3 중점에서 ~33mm 떨어져 있어 기울기 θ 에서 33·tanθ 만큼
/// 다르다 — 4mm 는 약 7° 기울기라 틸트 보정이 끝난 자세에서는 생기지 않는다.
/// </summary>
public static class LaserWdOutlierFilter
{
    /// <summary>한 채널이 나머지 두 채널 평균과 이만큼(mm) 이상 다르면 튐.</summary>
    public const double DeviationMm = 4.0;

    /// <summary>튐 판정 시 나머지 두 채널끼리는 이 안(mm)이어야 한다 — 둘도 갈라지면 어느 쪽이 맞는지 알 수 없다.</summary>
    public const double PeerAgreementMm = 2.0;

    /// <summary>
    /// 튄 채널 번호(0-based)와 그 편차(mm, 튄 값 − 나머지 둘 평균), 없으면 (−1, 0).
    /// </summary>
    public static (int Channel, double DeviationMm) Find(IReadOnlyList<double> d)
    {
        if (d.Count < 3) return (-1, 0);
        for (var i = 0; i < 3; i++)
        {
            double a = d[(i + 1) % 3], b = d[(i + 2) % 3];
            var dev = d[i] - (a + b) / 2;
            if (Math.Abs(a - b) <= PeerAgreementMm && Math.Abs(dev) >= DeviationMm)
                return (i, dev);
        }
        return (-1, 0);
    }

    /// <summary>
    /// 튄 채널을 나머지 두 채널 평균으로 바꾼 거리 배열(새 배열). 세 값 평균 = 나머지 두 채널 평균이 된다.
    /// 튐이 없으면 입력 복사본.
    /// </summary>
    public static (double[] Values, int Channel, double DeviationMm) Apply(IReadOnlyList<double> d)
    {
        var v = d.Take(3).ToArray();
        var (ch, dev) = Find(v);
        if (ch >= 0)
            v[ch] = (v[(ch + 1) % 3] + v[(ch + 2) % 3]) / 2;
        return (v, ch, dev);
    }
}
