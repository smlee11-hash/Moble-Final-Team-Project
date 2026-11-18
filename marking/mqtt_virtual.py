from argparse import ArgumentParser
from pathlib import Path
import sys

from PySide6.QtWidgets import QApplication
from r5.mqtt_trial import DEFAULT_PORT, TrialWindow


def main():
    parser = ArgumentParser(description="R5 local MQTT virtual marking trial")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--external-broker", action="store_true", help="Use a broker on this PC")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if not 1024 <= args.port <= 65535:
        parser.error("Local trial port must be between 1024 and 65535")
    base = Path(__file__).resolve().parent
    broker = None
    if not args.external_broker:
        broker = base / "build/local-broker/LocalBroker.exe"
        if not broker.is_file():
            parser.error("Build tools/LocalBroker first. See marking/README.md.")
    app = QApplication([sys.argv[0]])
    window = TrialWindow(args.output or base / "data/mqtt-trial", broker, args.port)
    window.show()
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
