#!/usr/bin/env python3
"""벽면 평탄도 분석 — 레이저 고속 기록 로그(logs/laser-YYYY-MM-DD.csv)로 벽면의 수평·수직 굴곡을 잰다.

레이저 고속 기록(Laser.DataLog.Enabled=true)이 남긴 CSV 에는 3채널 거리와 코봇 TCP 자세(BASE 좌표)가
함께 있다. 샘플마다 레이저 점을 BASE 좌표로 옮기고(P = TCP + R·[headX, headY, 거리]),
검사 이송(inspectionRun) 중 코봇이 용접선을 따라 직선으로 움직인 구간을 단면 프로파일로 본다.
단면마다 이상치에 강한 직선을 맞춘 뒤 남은 굴곡을 평탄도로 보고한다.

  python tools/wall_flatness.py laser-2026-11-29.csv
  python tools/wall_flatness.py laser-2026-11-29.csv --db hd_amr.db          # 헤드 오프셋을 DB 에서 읽음
  python tools/wall_flatness.py laser-2026-11-29.csv --profile-out prof.csv  # 구간별 프로파일 저장

numpy 가 필요하다(pip install numpy).

읽는 법
  기울기     벽이 코봇 이송 직선에 대해 기운 각도(°).
  잔차 σ     직선을 뺀 뒤 남은 점들의 표준편차 — 센서 노이즈 + 벽 굴곡.
  (앱도 같은 계산으로 검사 성공 TASK·묶음마다 logs/flatness-YYYY-MM-DD.csv 를 남긴다 — WallFlatnessAnalyzer.)
  P-V        구간(--bin, 기본 25mm) 중앙값 프로파일의 최고-최저 — 평탄도 지표. +가 로봇 쪽(볼록).

한계
  측정값은 벽 굴곡 + 코봇 직선 경로 오차 + AMR 흔들림이다. 0.5mm 이하는 벽인지 로봇인지 가리기 어렵다.
  교차부에서 툴이 회전한 샘플(기준 자세에서 --orient-tol° 넘게 벗어난 것)은 뺀다. 같은 자세로 마루·교차부
  윗면을 지나간 점은 벽면 기준선(RANSAC)에서 5mm 넘게 떨어져 빠진다. 촬영 정지 샘플은 솎는다(TCP 1mm 이동마다 1점).
  한 채널이 다른 판·비드를 보는 구간은 그 채널의 인라이어 비율이 낮거나 노이즈가 크다 — '의심' 표시.
  선 측정이다. 면 평탄도는 같은 AMR 위치의 수평·수직 단면을 묶어 봐야 한다.
"""
from __future__ import annotations

import argparse
import csv
import sqlite3
import sys
from math import cos, radians, sin

import numpy as np

# appsettings.json 기본값(툴 좌표, mm). 현장 값은 --db 로 읽는다.
DEFAULT_HEADS = [(22.62, -152.79), (4.99, -119.05), (-14.91, -151.02)]
VALID_MM = (150.0, 500.0)   # 이 밖의 거리는 측정 실패로 본다
GAP_S = 3.0                 # 이 시간보다 끊기면 다른 구간


def rot_zyx(rx: float, ry: float, rz: float) -> np.ndarray:
    """FAIRINO 규약 R = Rz·Ry·Rx (고정축, 도) — PoseMath.FromPose 와 같다."""
    rx, ry, rz = map(radians, (rx, ry, rz))
    sx, cx, sy, cy, sz, cz = sin(rx), cos(rx), sin(ry), cos(ry), sin(rz), cos(rz)
    return np.array([[cy * cz, cz * sx * sy - cx * sz, cx * cz * sy + sx * sz],
                     [cy * sz, cx * cz + sx * sy * sz, cx * sy * sz - cz * sx],
                     [-sy, cy * sx, cx * cy]])


def tsec(s: str) -> float:
    h, m, x = s.split(":")
    return int(h) * 3600 + int(m) * 60 + float(x)


def heads_from_db(path: str) -> list[tuple[float, float]]:
    conn = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
    vals = {n: v for n, v in conn.execute(
        "SELECT Name, Value FROM Parameters WHERE Name LIKE 'Laser.Head%.Offset%mm'")}
    conn.close()
    heads = []
    for h in (1, 2, 3):
        try:
            heads.append((float(vals[f"Laser.Head{h}.OffsetXmm"]), float(vals[f"Laser.Head{h}.OffsetYmm"])))
        except (KeyError, ValueError, TypeError):
            print(f"DB 에 Laser.Head{h} 오프셋이 없음 — 기본값 사용", file=sys.stderr)
            heads.append(DEFAULT_HEADS[h - 1])
    return heads


def load_runs(path: str, step: str) -> list[list[dict]]:
    runs: list[list[dict]] = []
    cur: list[dict] = []
    last = None
    with open(path, encoding="utf-8") as f:
        for d in csv.DictReader(f):
            if d.get("step") != step or not d.get("tcpX") or not d.get("tcpRz"):
                continue
            t = tsec(d["time"])
            if last is not None and t - last > GAP_S and cur:
                runs.append(cur)
                cur = []
            cur.append(d)
            last = t
    if cur:
        runs.append(cur)
    return runs


THIN_MM = 1.0        # TCP 가 이만큼 움직여야 다음 샘플을 쓴다(촬영 정지 샘플 무게 제거)
CONSENSUS_MM = 3.0   # 벽면 기준선(RANSAC) 합의 폭
GROSS_MM = 5.0       # 벽면 기준선에서 이보다 멀면 다른 면(마루·교차부 윗면·다른 판·비드)
SPIKE_MIN_MM = 0.5   # 스파이크 문턱 하한 — max(4·노이즈, 이 값)


def fit_line(x, y, m):
    k, b = np.polyfit(x[m], y[m], 1)
    return k, b


def wall_line(x, y):
    """벽면 기준선 — 결정적 RANSAC(±CONSENSUS_MM 합의 최대) → 최소제곱 → GROSS_MM 안으로 두 번 다시 맞춤.
    앱 WallFlatnessAnalyzer.WallLine 과 같은 방법(난수 순서는 다르다)."""
    rnd = np.random.default_rng(20261129)
    span = np.ptp(x)
    best, bk, bb = -1, 0.0, float(np.median(y))
    for _ in range(400):
        a, c = rnd.integers(len(x), size=2)
        dx = x[c] - x[a]
        if abs(dx) < span / 10:
            continue
        k = (y[c] - y[a]) / dx
        b = y[a] - k * x[a]
        cnt = int((np.abs(y - (k * x + b)) < CONSENSUS_MM).sum())
        if cnt > best:
            best, bk, bb = cnt, k, b
    m = np.abs(y - (bk * x + bb)) < CONSENSUS_MM
    k, b = fit_line(x, y, m)
    for _ in range(2):
        m = np.abs(y - (k * x + b)) < GROSS_MM
        if m.sum() < 2:
            break
        k, b = fit_line(x, y, m)
    return y - (k * x + b), m


def bin_medians(x, v, m, width, min_pts):
    xmin = x[m].min()
    key = np.floor((x - xmin) / width).astype(int)
    out = []
    for kk in np.unique(key[m]):
        sel = m & (key == kk)
        if sel.sum() >= min_pts:
            out.append((xmin + (kk + 0.5) * width, float(np.median(v[sel]))))
    return out


def analyze_channel(x, y, bin_mm):
    """① 벽면 기준선(RANSAC)에서 GROSS_MM 밖 제거 ② 잘게 묶은 구간 중앙값 선에서 튀는 점 제거
    ③ 최소제곱 직선 잔차의 bin 중앙값 최고−최저 = P-V. (직선 3·MAD 하나로 거르면 노이즈가 작을 때 굴곡까지 버린다.)"""
    r0, gross = wall_line(x, y)
    ref = bin_medians(x, r0, gross, max(bin_mm / 2, 1.0), 3)
    if ref:
        cx, cy = np.array([c for c, _ in ref]), np.array([v for _, v in ref])
        dev = r0 - np.interp(x, cx, cy)
        noise = float(np.median(np.abs(dev[gross])) * 1.4826)
        m = gross & (np.abs(dev) < max(4 * noise, SPIKE_MIN_MM))
        if m.sum() < 2:
            m = gross
    else:
        noise, m = float("nan"), gross
    k, b = fit_line(x, y, m)
    res = y - (k * x + b)
    prof = bin_medians(x, res, m, bin_mm, 4)
    return k, res, m, noise, prof


def analyze(args) -> int:
    heads = heads_from_db(args.db) if args.db else DEFAULT_HEADS
    if not args.db:
        print("※ --db 없이 appsettings 기본 헤드 오프셋을 씁니다 — 장비 값과 다를 수 있습니다.")
    print("헤드 오프셋(툴 mm): " + ", ".join(f"CH{i+1}({x:.2f},{y:.2f})" for i, (x, y) in enumerate(heads)))
    runs = load_runs(args.csv, args.step)
    if not runs:
        print(f"'{args.step}' 구간이 없습니다.")
        return 1

    prof_rows = []
    for ri, run in enumerate(runs):
        if len(run) < args.min_samples:
            continue
        Rs = [rot_zyx(float(d["tcpRx"]), float(d["tcpRy"]), float(d["tcpRz"])) for d in run]
        tcp = np.array([[float(d[k]) for k in ("tcpX", "tcpY", "tcpZ")] for d in run])
        Rarr = np.array(Rs)

        def ang(R0):
            tr = np.einsum("ij,nij->n", R0, Rarr)
            return np.degrees(np.arccos(np.clip((tr - 1) / 2, -1, 1)))
        # 기준 자세 = 허용각 안의 자세로 가장 긴 거리를 이동한 자세(촬영 정지가 긴 경사점 자세가 뽑히지 않게),
        # 그 이웃 회전 평균을 SO(3) 로 투영. 오일러 평균은 ry≈90° 짐벌락에서 깨진다.
        steps = np.r_[0, np.linalg.norm(np.diff(tcp, axis=0), axis=1)]
        best, Rbest = (-1, -1), Rs[0]
        for i in range(0, len(Rs), max(1, len(Rs) // 200)):
            near = ang(Rs[i]) < args.orient_tol
            path = float(steps[1:][near[1:] & near[:-1]].sum())
            if (path, int(near.sum())) > best:
                best, Rbest = (path, int(near.sum())), Rs[i]
        u, _, vt = np.linalg.svd(Rarr[ang(Rbest) < args.orient_tol].sum(0))
        Rref = u @ vt
        ok = ang(Rref) < args.orient_tol
        # 솎기: 기준 자세 샘플 중 TCP 가 THIN_MM 이상 움직였을 때만.
        use = np.zeros(len(run), bool)
        last_kept = None
        for i in np.flatnonzero(ok):
            if last_kept is None or np.linalg.norm(tcp[i] - last_kept) >= THIN_MM:
                use[i] = True
                last_kept = tcp[i]
        beam = Rref[:, 2]
        c0 = tcp[ok].mean(0) if ok.any() else tcp.mean(0)
        _, _, vt2 = np.linalg.svd(tcp[ok] - c0 if ok.sum() > 2 else tcp - c0)
        tdir = vt2[0]
        if tdir[2] < 0 or (abs(tdir[2]) < 0.3 and tdir[np.argmax(np.abs(tdir[:2]))] < 0):
            tdir = -tdir   # 수직은 위가 +, 수평은 큰 축 + 방향
        kind = "수평" if abs(tdir[2]) < 0.3 else "수직" if abs(tdir[2]) > 0.9 else "사선"
        travel = np.ptp((tcp[ok] - c0) @ tdir) if ok.any() else 0.0
        print(f"\n=== 구간 {ri}: {run[0]['time']} ~ {run[-1]['time']}  {kind} 이송 {travel:.0f}mm  "
              f"빔(BASE)=({beam[0]:+.3f},{beam[1]:+.3f},{beam[2]:+.3f})  자세 유효 {ok.mean()*100:.0f}%")
        if ok.sum() < args.min_samples // 3 or travel < args.min_travel:
            print("  유효 샘플/이송 길이가 부족해 건너뜀")
            continue

        for ch in (1, 2, 3):
            hx, hy = heads[ch - 1]
            xs, ys = [], []
            for d, r, p, good in zip(run, Rs, tcp, use):
                if not good or d.get(f"ch{ch}Ok") != "1" or not d.get(f"ch{ch}"):
                    continue
                v = float(d[f"ch{ch}"])
                if not (VALID_MM[0] < v < VALID_MM[1]):
                    continue
                P = p + r @ np.array([hx, hy, v])
                xs.append((P - c0) @ tdir)
                ys.append(-(P - c0) @ beam)   # + = 로봇 쪽(볼록)
            if len(xs) < 50:
                print(f"  CH{ch}: 유효 점 부족({len(xs)})")
                continue
            x, y = np.array(xs), np.array(ys)
            k, res, m, noise, prof2 = analyze_channel(x, y, args.bin)
            prof = [(p, v, 0) for p, v in prof2]
            pv = np.ptp([v for _, v, _ in prof]) if prof else float("nan")
            sigma = res[m].std()
            suspect = m.mean() < 0.5 or not (noise <= 2.0) or len(prof) < 2
            print(f"  CH{ch}: 점 {len(x)}  인라이어 {m.mean()*100:.0f}%  기울기 {np.degrees(np.arctan(k)):+.2f}°  "
                  f"잔차 σ {sigma:.2f}mm  P-V {pv:.2f}mm" + ("  ← 의심(다른 면/비드)" if suspect else ""))
            if args.verbose and prof:
                step = max(1, len(prof) // 20)
                print("       " + " ".join(f"{p:.0f}:{v:+.2f}" for p, v, _ in prof[::step]))
            for p, v, n in prof:
                prof_rows.append((ri, run[0]["time"], kind, ch, round(p, 1), round(v, 3), n, int(suspect)))

    if args.profile_out:
        with open(args.profile_out, "w", newline="", encoding="utf-8-sig") as f:
            w = csv.writer(f)
            w.writerow(["run", "start", "dir", "ch", "pos_mm", "dev_mm", "n", "suspect"])
            w.writerows(prof_rows)
        print(f"\n프로파일 저장: {args.profile_out}")
    return 0


def main() -> int:
    # 한국어 Windows 콘솔(cp949)에 없는 문자로 죽지 않게.
    for s in (sys.stdout, sys.stderr):
        if hasattr(s, "reconfigure"):
            s.reconfigure(errors="replace")
    ap =argparse.ArgumentParser(description="레이저 고속 기록 로그로 벽면 수평·수직 평탄도 분석")
    ap.add_argument("csv", help="logs/laser-YYYY-MM-DD.csv")
    ap.add_argument("--db", help="hd_amr.db — Laser.Head*.Offset*mm 를 읽는다(없으면 appsettings 기본값)")
    ap.add_argument("--step", default="inspectionRun", help="분석할 시퀀스 단계(기본 inspectionRun)")
    ap.add_argument("--bin", type=float, default=25.0, help="프로파일 구간 길이 mm(기본 25)")
    ap.add_argument("--orient-tol", type=float, default=1.0, help="기준 자세 허용 편차 °(기본 1)")
    ap.add_argument("--min-samples", type=int, default=300, help="구간 최소 샘플 수(기본 300)")
    ap.add_argument("--min-travel", type=float, default=150.0, help="최소 이송 길이 mm(기본 150)")
    ap.add_argument("--profile-out", help="구간별 프로파일 CSV 저장 경로")
    ap.add_argument("-v", "--verbose", action="store_true", help="CH 별 프로파일 요약 출력")
    return analyze(ap.parse_args())


if __name__ == "__main__":
    sys.exit(main())
