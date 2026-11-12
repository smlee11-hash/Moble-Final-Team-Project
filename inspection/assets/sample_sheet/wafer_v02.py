"""웨이퍼 모형 v0.2 (사각 스티커): 원판 STL + 스티커 인쇄 시트(A4 실제 크기) + 정답표 + 구성도
단위 mm. 다이 패턴은 팀원 3배선 패턴(단일다이 PNG)을 그대로 축소해서 사용.
"""
import sys, textwrap, numpy as np
import matplotlib; matplotlib.use('Agg')
import matplotlib.pyplot as plt
from matplotlib import font_manager as fm
from matplotlib.patches import Circle, Polygon, Rectangle
from matplotlib.backends.backend_pdf import PdfPages
from PIL import Image
import os, io, zipfile
# 실행: python wafer_v02.py [출력 폴더]  (필요: pip install numpy matplotlib pillow manifold3d trimesh)
# 한글 글꼴: 리눅스 Noto Sans CJK, 윈도우 맑은 고딕 자동 선택
_names = {f.name for f in fm.fontManager.ttflist}
for f in fm.findSystemFonts():
    if 'NotoSansCJK-Regular' in f or 'NotoSansCJK-Bold' in f: fm.fontManager.addfont(f)
_names = {f.name for f in fm.fontManager.ttflist}
plt.rcParams['font.family'] = next((n for n in ('Noto Sans CJK JP', 'Malgun Gothic', 'AppleGothic', 'NanumGothic') if n in _names), 'sans-serif')
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = sys.argv[1] if len(sys.argv) > 1 else HERE
P = dict(disc_d=40.0, disc_t=8.0, notch=1.5, st=25.0, recess=25.6, recess_dp=0.4, relief_d=1.2,
         die=8.5, gap=2.0, fid_ring=(1.6, 0.85), fid_dot=1.2, fid_off=10.5)
_ZIP = zipfile.ZipFile(os.path.join(HERE, '3배선패턴_PNG.zip'))  # 같은 폴더의 팀원 패턴 파일
DIES = {k: np.array(Image.open(io.BytesIO(_ZIP.read(f'단일다이_{k}.png'))).convert('L')) for k in ('정상', '끊김', '브리지', '패드누락')}
H = (P['die'] + P['gap'])/2
POS = {1: (-H, H), 2: (H, H), 3: (H, -H), 4: (-H, -H)}

def sticker(ax, x0, y0, no, defects, guide=True):
    s = P['st']
    if guide: ax.add_patch(Rectangle((x0 - s/2, y0 - s/2), s, s, fill=False, ec='#9aa3a9', lw=0.25))
    for d, (dx, dy) in POS.items():
        k = defects.get(d, '정상')
        ax.imshow(DIES[k], cmap='gray', vmin=0, vmax=255, interpolation='bilinear',
                  extent=(x0 + dx - P['die']/2, x0 + dx + P['die']/2, y0 + dy - P['die']/2, y0 + dy + P['die']/2), zorder=3)
    o = P['fid_off']
    ax.add_patch(Circle((x0 - o, y0 + o), P['fid_ring'][0]/2*2/2*1.0, color='black', zorder=4))
    ax.add_patch(Circle((x0 - o, y0 + o), P['fid_ring'][1]/2, color='white', zorder=5))
    for (fx, fy) in ((o, o), (-o, -o)): ax.add_patch(Circle((x0 + fx, y0 + fy), P['fid_dot']/2, color='black', zorder=4))
    ax.text(x0 - 4.6, y0 - o, f'{no:02d}', ha='center', va='center', fontsize=5.6, fontweight='bold', family='DejaVu Sans', zorder=4)
    for i, b in enumerate(f'{no:06b}'):
        xx = x0 - 0.6 + i*1.15
        ax.add_patch(Rectangle((xx - 0.42, y0 - o - 0.42), 0.84, 0.84, fc='black' if b == '1' else 'white', ec='black', lw=0.2, zorder=4))

SAMPLES = [(1, {}), (2, {}), (3, {}), (4, {1: '끊김'}), (5, {2: '끊김'}), (6, {3: '끊김'}), (7, {4: '끊김'}),
           (8, {1: '브리지'}), (9, {2: '브리지'}), (10, {3: '브리지'}), (11, {4: '브리지'}),
           (12, {1: '패드누락'}), (13, {2: '패드누락'}), (14, {3: '패드누락'}), (15, {4: '패드누락'}),
           (16, {1: '끊김', 3: '브리지'}), (17, {2: '패드누락', 4: '끊김'}), (18, {1: '끊김', 2: '브리지', 3: '패드누락', 4: '끊김'}),
           (19, {}), (20, {}), (21, {2: '끊김', 3: '브리지'}), (22, {1: '패드누락', 4: '브리지'}), (23, {}), (24, {}),
           (25, {3: '끊김'}), (26, {}), (27, {4: '패드누락'}), (28, {})]

def a4():
    f = plt.figure(figsize=(210/25.4, 297/25.4)); ax = f.add_axes([0, 0, 1, 1]); ax.set_xlim(0, 210); ax.set_ylim(0, 297); ax.set_aspect('equal'); ax.axis('off'); return f, ax

with PdfPages(f'{OUT}/웨이퍼시편_사각스티커_v0.2.pdf') as pdf:
    f, ax = a4()
    ax.text(12, 289, '웨이퍼 모형 스티커 v0.2 — 실제 크기(100%)로 인쇄 · 한 칸 25 × 25 mm · 회색 선을 따라 자름', fontsize=8.5, va='top')
    ax.add_patch(Rectangle((12, 280), 50, 0.4, color='black')); ax.text(64, 280.2, '← 50 mm면 배율 정상', fontsize=7, va='center')
    x0, y0 = 17.5 + 12.5, 270 - 12.5
    for i, (no, d) in enumerate(SAMPLES):
        r, c = divmod(i, 7); sticker(ax, x0 + c*25, y0 - r*25, no, d)
    pdf.savefig(f); f.savefig(f'{OUT}/웨이퍼시편_사각스티커_v0.2.png', dpi=300); plt.close(f)
    f, ax = a4(); ax.text(15, 286, '정답표 (웨이퍼 맵) — 스티커 v0.2', fontsize=14, fontweight='bold', va='top')
    ax.text(15, 278, 'D1 위 왼쪽 · D2 위 오른쪽 · D3 아래 오른쪽 · D4 아래 왼쪽 (고리 마크가 왼쪽 위에 오게 놓았을 때)', fontsize=8.5, va='top')
    y = 268
    for t, xx in (('번호', 15), ('D1', 35), ('D2', 70), ('D3', 105), ('D4', 140), ('원판', 180)): ax.text(xx, y, t, fontsize=9, fontweight='bold')
    for no, d in SAMPLES:
        y -= 8; ax.plot([15, 195], [y + 5.5, y + 5.5], color='#ddd', lw=0.4); ax.text(15, y, f'{no:02d}', fontsize=9)
        for k, xx in zip((1, 2, 3, 4), (35, 70, 105, 140)): ax.text(xx, y, d.get(k, '정상'), fontsize=8.5, color='black' if k not in d else '#b3261e')
        ax.text(180, y, 'NG' if d else 'OK', fontsize=9, fontweight='bold', color='#b3261e' if d else '#1a7f37')
    pdf.savefig(f); plt.close(f)

# 원판 STL: Ø40 × 8 (11-09 잠정, 이전 4), 노치 1.5 mm, 사각 홈 25.6 × 25.6 × 0.4 (+ 모서리 구멍 Ø1.2, 깊이 0.8)
# 11-09: 홈 0.2 → 0.4 (수직 매거진에서 쌓였을 때 위 원판이 인쇄물을 긁지 않게 테두리에만 닿도록)
from manifold3d import Manifold, set_circular_segments
import trimesh
set_circular_segments(128)
D, T, N, R = P['disc_d'], P['disc_t'], P['notch'], P['recess']
m = Manifold.cylinder(T, D/2, D/2, 0, False)
m -= Manifold.cube([R, R, 1]).translate([-R/2, -R/2, T - P['recess_dp']])
for sx in (-1, 1):
    for sy in (-1, 1): m -= Manifold.cylinder(1, P['relief_d']/2, P['relief_d']/2, 0, False).translate([sx*R/2, sy*R/2, T - 0.8])
m -= Manifold.cube([4, 4, T + 2], True).rotate([0, 0, 45]).translate([0, D/2 + 2.83 - N, T/2])
mesh = m.to_mesh(); t = trimesh.Trimesh(vertices=np.asarray(mesh.vert_properties)[:, :3], faces=np.asarray(mesh.tri_verts), process=False)
t.export(f'{OUT}/원판_D40_T{T:g}_사각홈0.4_노치.stl'); print('stl', t.is_watertight, round(t.volume/1000, 2))

# 구성도
f = plt.figure(figsize=(15, 9.4), dpi=150)
ax = f.add_axes([0.0, 0.0, 0.64, 1.0]); ax.set_aspect('equal'); ax.axis('off'); ax.set_xlim(-46, 46); ax.set_ylim(-32, 30)
ax.add_patch(Circle((0, 0), 20, fc='#e9ecef', ec='#5f6b73', lw=1.4))
ha = np.degrees(np.arcsin(N/20)); ax.add_patch(Polygon([(-N, 20*np.cos(np.radians(ha)) + 0.3), (0, 20 - N), (N, 20*np.cos(np.radians(ha)) + 0.3)], fc='white', ec='#5f6b73', lw=1.2, zorder=6))
ax.add_patch(Rectangle((-R/2, -R/2), R, R, fc='#d5dadf', ec='#8a96a0', lw=0.8, ls='--'))
for sx in (-1, 1):
    for sy in (-1, 1): ax.add_patch(Circle((sx*R/2, sy*R/2), P['relief_d']/2, fc='#b8c0c6', ec='#8a96a0', lw=0.5))
ax.add_patch(Rectangle((-12.5, -12.5), 25, 25, fc='white', ec='#2b8a3e', lw=1.0, zorder=2))
sticker(ax, 0, 0, 7, {}, guide=False)
for n, (x, y) in POS.items(): ax.text(x, y + P['die']/2 + 0.3, f'D{n}', ha='center', va='bottom', fontsize=7.5, color='#1971c2', fontweight='bold', zorder=6)
def lab(xy, txt, xyt, col='#1f2a30'):
    ax.annotate(txt, xy=xy, xytext=xyt, fontsize=10, color=col, va='center', ha='left' if xyt[0] > xy[0] else 'right',
                arrowprops=dict(arrowstyle='-', color=col, lw=0.8, shrinkA=0, shrinkB=2), zorder=10)
lab((0, 18.8), '① 노치 (출력, V홈 깊이 1.5 mm)\n   사람이 방향을 맞추는 기준', (6, 26))
lab((-10.5, 10.5), '② 방향 기준 마크 (고리, 왼쪽 위)\n   붙일 때 노치 쪽(위)에 오게', (-22, 22), '#c92a2a')
lab((10.5, 10.5), '③ 위치 기준 마크 (채운 원)\n   오른쪽 위 · 왼쪽 아래', (22, 17), '#c92a2a')
lab((-10.5, -10.5), '③', (-22, -15), '#c92a2a')
lab((H + P['die']/2, H - 2), '④ 다이 D1~D4 (한 변 8.5 mm,\n   간격 2 mm · 팀원 3배선 패턴)', (22, 7), '#1971c2')
lab((-4.6, -10.5), '⑤ 원판 번호 (숫자)', (-22, -21))
lab((3.5, -10.5), '⑥ 번호 점 코드 (검정 = 1)', (22, -9))
lab((12.5, -5), '⑦ 스티커 25 × 25 mm\n   ②~⑥ 한 장에 인쇄', (22, -2), '#2b8a3e')
lab((R/2, -R/2), '⑧ 사각 홈 25.6 × 25.6 × 0.4 mm\n   + 모서리 구멍 Ø1.2 (출력 모서리가 둥글어서)', (22, -20), '#5f6b73')
lab((-15, 12), '⑨ 원판 몸체 Ø40 × 8 mm', (-22, 27), '#5f6b73')
ax.text(0, -30, '위에서 본 모습 (실제 비율)', ha='center', fontsize=11, color='#444')
ax3 = f.add_axes([0.66, 0.06, 0.33, 0.86]); ax3.axis('off')
rows = [('원판 몸체', 'Ø40 × 8 mm, 흰색 PLA, 노치 1.5 mm'), ('사각 홈', '25.6 mm 정사각, 깊이 0.4 mm,\n모서리 구멍 4개'),
        ('스티커', '25 mm 정사각, 무광 라벨지,\n자와 칼로 직선 재단'), ('다이', '2×2, 한 변 8.5 mm, 배선 약 0.57 mm'),
        ('기준 마크', '모서리 3곳: 고리 1 + 채운 원 2.\n위치·각도·크기 계산용'), ('원판 번호', '숫자 2자리 + 6칸 점 코드(0~63)'),
        ('붙이는 규칙', '고리 마크를 노치 쪽(위)으로.\n사각 홈은 90° 단위로만 돌아가므로\n방향만 확인하면 됨')]
y = 0.98; ax3.text(0, y, '최종 형태 요약 (v0.2 제안)', fontsize=12.5, fontweight='bold', va='top'); y -= 0.07
for a_, b_ in rows:
    ax3.text(0, y, a_, fontsize=10.5, fontweight='bold', va='top'); ax3.text(0.36, y, b_, fontsize=10, va='top'); y -= 0.05 + 0.034*(b_.count('\n') + 1)
f.suptitle('웨이퍼 모형 v0.2 — 사각 스티커', fontsize=14, y=0.995)
f.savefig(f'{OUT}/웨이퍼모형_구성도_v0.2.png', bbox_inches='tight'); print('ok')
