from pathlib import Path
import sys
from PySide6.QtWidgets import QApplication
from PySide6.QtCore import QTimer
from r5.gui import MainWindow

def main():
    if '--self-test' in sys.argv:
        import os
        os.environ['QT_QPA_PLATFORM']='offscreen'
    app=QApplication(sys.argv);app.setApplicationName('R5 Station')
    if '--self-test' in sys.argv:
        from r5.smoke import run
        index=sys.argv.index('--self-test')
        return run(app,Path(sys.argv[index+1]))
    base=Path(sys.executable).resolve().parent if getattr(sys,'frozen',False) else Path(__file__).resolve().parent
    window=MainWindow(base);window.show()
    if '--camera-preview' in sys.argv:
        # Explicit camera-only launch: no serial plotter is opened.
        window.mode.setCurrentIndex(1)
        QTimer.singleShot(0,window.connect_smooth)
    return app.exec()

if __name__=='__main__':raise SystemExit(main())
