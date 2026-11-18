"""Run with build dependencies available; produces a standalone Windows folder."""
from pathlib import Path
import sys
import PyInstaller.__main__
root=Path(__file__).resolve().parent
out=root/'dist'
PyInstaller.__main__.run([
    str(root/'main.py'),'--name','R5Station','--onedir','--console' if '--console' in sys.argv else '--windowed','--noconfirm',
    '--distpath',str(out), '--workpath',str(root/'build'/'r5_station'),
    '--specpath',str(root/'build'/'r5_station'), '--paths',str(root),
    '--collect-submodules','serial.tools','--add-data',str(root/'samples')+';samples',
])
