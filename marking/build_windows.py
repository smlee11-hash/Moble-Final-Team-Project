"""Build the CAM2 Auto Marker or the original R5 Station for Windows."""
from pathlib import Path
import sys
import PyInstaller.__main__
root = Path(__file__).resolve().parent
original = '--station' in sys.argv
entry = root / ('main.py' if original else 'cam2/align_test.py')
name = 'R5Station' if original else 'CAM2_XY_Alignment'
build = root / 'build' / name
build.mkdir(parents=True, exist_ok=True)
PyInstaller.__main__.run([
    str(entry), '--name', name, '--onedir', '--console' if '--console' in sys.argv else '--windowed', '--noconfirm',
    '--distpath', str(root / 'dist'), '--workpath', str(build), '--specpath', str(build), '--paths', str(root),
    '--collect-submodules', 'serial.tools', '--add-data', str(root / 'samples') + ';samples',
])
