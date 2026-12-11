"""One local CENTER request per physical C press, including Windows auto-repeat."""


class CenterKey:
    def __init__(self, read_down=None):
        self.latched = False
        self.read_down = read_down
        if read_down is None:
            import sys
            if sys.platform == 'win32':
                import ctypes
                get_state = ctypes.windll.user32.GetAsyncKeyState
                get_state.argtypes = [ctypes.c_int]
                get_state.restype = ctypes.c_short
                self.read_down = lambda: bool(get_state(ord('C')) & 0x8000)

    def accept(self, code):
        c_pressed = code in (ord('c'), ord('C'))
        down = self.read_down() if self.read_down is not None else None
        if self.latched:
            # Buffered repeats are drained before rearming. Idle gaps while
            # C remains physically down never count as another approval.
            if down is False and not c_pressed:
                self.latched = False
            elif down is None and code in (ord('g'),ord('G'),ord('r'),ord('R')):
                self.latched = False
            return False
        if c_pressed:
            self.latched = True
            return True
        return False
