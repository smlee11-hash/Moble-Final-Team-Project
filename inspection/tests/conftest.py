import pytest

from inspection.core.pipeline import Inspector
from inspection.settings import load_config


@pytest.fixture(scope="session")
def cfg():
    # 테스트는 항상 예시 설정(git 에 있는 값)으로 돌린다
    from inspection.settings import CONFIG_DIR
    return load_config(CONFIG_DIR / "inspection.example.yaml")


@pytest.fixture(scope="session")
def inspector(cfg):
    return Inspector(cfg)
