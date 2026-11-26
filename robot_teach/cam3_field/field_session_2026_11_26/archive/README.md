# 작업 자료 보관

> 상태: 보관 · 담당: R4 김상원 · 최종 수정: 2026-11-26

records.json.gz는 출처별 JSON 원문 201개, source_history.json.gz는 보조·시험 코드 73개의 원문을 보관합니다. gzip 압축이며 내용을 생략하지 않았습니다. 파일별 키는 원래 작업 폴더 기준 경로입니다. 현재 실행본과 혼동하지 않도록 보관 코드는 실행 입력으로 사용하지 않습니다.

파이썬에서 `gzip.decompress(Path("records.json.gz").read_bytes()).decode("utf-8")`로 원문을 확인할 수 있습니다.
