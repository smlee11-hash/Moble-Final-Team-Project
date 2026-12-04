"""스티커 좌표계와 치수 (단위 mm).

좌표계: 스티커 중심이 원점, x 오른쪽 +, y 위쪽 + (고리 마크가 왼쪽 위에 오게 놓았을 때).
값의 출처는 inspection/assets/sample_sheet/wafer_v02.py 의 P 와 sticker() 함수. 테스트(test_geometry.py)가 두 값이 같은지 확인한다.
"""

STICKER_MM = 25.0
DIE_MM = 8.5
GAP_MM = 2.0
DIE_HALF_PITCH = (DIE_MM + GAP_MM) / 2  # 5.25

# 다이 중심. D1 왼쪽 위 → D2 오른쪽 위 → D3 오른쪽 아래 → D4 왼쪽 아래
DIE_CENTERS = {
    1: (-DIE_HALF_PITCH, DIE_HALF_PITCH),
    2: (DIE_HALF_PITCH, DIE_HALF_PITCH),
    3: (DIE_HALF_PITCH, -DIE_HALF_PITCH),
    4: (-DIE_HALF_PITCH, -DIE_HALF_PITCH),
}

# 기준 마크
FID_OFFSET_MM = 10.5
FID_RING = (-FID_OFFSET_MM, FID_OFFSET_MM)    # 고리 (방향 기준)
FID_DOT_A = (FID_OFFSET_MM, FID_OFFSET_MM)    # 채운 원, 오른쪽 위
FID_DOT_B = (-FID_OFFSET_MM, -FID_OFFSET_MM)  # 채운 원, 왼쪽 아래
FID_RING_OUTER_D = 1.6
FID_RING_INNER_D = 0.85
FID_DOT_D = 1.2
FID_SIDE_MM = 2 * FID_OFFSET_MM  # 고리 ↔ 채운 원 거리 21

# 원판 번호: 숫자 2자리(사람용) + 6칸 점 코드(카메라용, 왼쪽이 최상위 비트)
ID_BITS = 6
ID_Y = -FID_OFFSET_MM
ID_BIT_X0 = -0.6
ID_BIT_PITCH = 1.15
ID_BIT_SIZE = 0.84
ID_TEXT_X = -4.6

# 원판 (합성 영상용)
DISC_D = 40.0
NOTCH_DEPTH = 1.5
RECESS_MM = 25.6

# 다이 판정 코드 ↔ 한국어 이름
STATE_LABELS = {
    "OK": "정상",
    "OPEN": "끊김",
    "BRIDGE": "브리지",
    "PAD_MISSING": "패드누락",
    "OTHER": "기타",
}
LABEL_TO_STATE = {v: k for k, v in STATE_LABELS.items()}


def id_bit_centers():
    """점 코드 6칸의 중심 좌표 (mm), 왼쪽(최상위 비트)부터."""
    return [(ID_BIT_X0 + i * ID_BIT_PITCH, ID_Y) for i in range(ID_BITS)]
