"""Platform-specific cache storage and media pipe adapters for macOS (POSIX) and Windows."""

import os
import select
import sys
import tempfile
import threading
import time
from contextlib import suppress
from types import SimpleNamespace

IS_WINDOWS = sys.platform == "win32"
PIPE_BUFFER_SIZE = 65536
_WIN32 = None


def _load_win32():
    global _WIN32
    if _WIN32 is None:
        import pywintypes
        import win32api
        import win32con
        import win32event
        import win32file
        import win32pipe
        import win32security
        import winerror

        _WIN32 = SimpleNamespace(
            pywintypes=pywintypes,
            win32api=win32api,
            win32con=win32con,
            win32event=win32event,
            win32file=win32file,
            win32pipe=win32pipe,
            win32security=win32security,
            winerror=winerror,
            broken_codes=(
                winerror.ERROR_BROKEN_PIPE,
                winerror.ERROR_NO_DATA,
                winerror.ERROR_PIPE_NOT_CONNECTED,
            ),
        )
    return _WIN32


class CacheStorage:
    """Positioned binary storage backing Cache on POSIX (pread/pwrite) or Windows (locked seek)."""

    def __init__(self, media_dir=""):
        self.lock = threading.Lock()
        if IS_WINDOWS:
            target_dir = media_dir if (media_dir and os.path.isdir(media_dir)) else None
            # Binary unbuffered temp file inside the session dir, automatically removed on close.
            self.file = tempfile.TemporaryFile(mode="w+b", buffering=0, dir=target_dir)
        else:
            self.file = tempfile.TemporaryFile()

    def fileno(self):
        return self.file.fileno()

    def close(self):
        self.file.close()


def write_at(storage, data, offset):
    """Write bytes at an exact file offset; returns number of bytes written."""
    if not IS_WINDOWS:
        return os.pwrite(storage.fileno(), data, offset)
    with storage.lock:
        storage.file.seek(offset)
        written = storage.file.write(data)
        return 0 if written is None else written


def read_at(storage, size, offset):
    """Read up to size bytes starting at an exact file offset."""
    if not IS_WINDOWS:
        return os.pread(storage.fileno(), size, offset)
    with storage.lock:
        storage.file.seek(offset)
        return storage.file.read(size)


class PosixFifoPipe:
    """Original macOS 0600 FIFO media output."""

    def __init__(self, media_dir):
        self.name = os.urandom(12).hex()
        self.fifo = os.path.join(media_dir, self.name)
        self.output = None
        self._wait_fd = None
        os.mkfifo(self.fifo, 0o600)
        self._wait_fd = os.open(self.fifo, os.O_RDONLY | os.O_NONBLOCK)
        try:
            self.output = os.open(self.fifo, os.O_WRONLY | os.O_NONBLOCK)
        except Exception:
            self.close()
            raise

    def wait_connected(self, shutdown, is_stale, timeout=12.0):
        try:
            deadline = time.monotonic() + timeout
            while os.path.exists(self.fifo):
                if is_stale() or shutdown.wait(0.02) or time.monotonic() >= deadline:
                    raise BrokenPipeError
        finally:
            if self._wait_fd is not None:
                with suppress(OSError):
                    os.close(self._wait_fd)
                self._wait_fd = None

    def write(self, data, shutdown, is_stale):
        fd = self.output
        view = memoryview(data)
        while view and not shutdown.is_set() and not is_stale():
            if select.select([], [fd], [], 0.12)[1]:
                try:
                    view = view[os.write(fd, view) :]
                except BlockingIOError:
                    pass

    def close(self):
        if self._wait_fd is not None:
            with suppress(OSError):
                os.close(self._wait_fd)
            self._wait_fd = None
        if self.output is not None:
            with suppress(OSError):
                os.close(self.output)
            self.output = None
        if self.fifo:
            with suppress(OSError):
                os.unlink(self.fifo)
            self.fifo = None


class WindowsNamedPipe:
    """Single-instance outbound Windows Named Pipe with current-user DACL and overlapped I/O."""

    def __init__(self, media_dir=""):
        w = _load_win32()
        self._w = w
        self.name = os.urandom(12).hex()
        pipe_path = rf"\\.\pipe\Livenook-{self.name}"
        token = w.win32security.OpenProcessToken(
            w.win32api.GetCurrentProcess(), w.win32security.TOKEN_QUERY
        )
        try:
            user_sid = w.win32security.GetTokenInformation(token, w.win32security.TokenUser)[0]
        finally:
            w.win32api.CloseHandle(token)

        dacl = w.win32security.ACL()
        dacl.AddAccessAllowedAce(w.win32security.ACL_REVISION, w.win32con.GENERIC_ALL, user_sid)
        sd = w.win32security.SECURITY_DESCRIPTOR()
        sd.SetSecurityDescriptorDacl(1, dacl, 0)
        sa = w.win32security.SECURITY_ATTRIBUTES()
        sa.SECURITY_DESCRIPTOR = sd
        sa.bInheritHandle = False

        open_mode = (
            w.win32pipe.PIPE_ACCESS_OUTBOUND
            | w.win32file.FILE_FLAG_OVERLAPPED
            | w.win32pipe.FILE_FLAG_FIRST_PIPE_INSTANCE
        )
        pipe_mode = (
            w.win32pipe.PIPE_TYPE_BYTE
            | w.win32pipe.PIPE_READMODE_BYTE
            | w.win32pipe.PIPE_WAIT
            | w.win32pipe.PIPE_REJECT_REMOTE_CLIENTS
        )
        handle = w.win32pipe.CreateNamedPipe(
            pipe_path, open_mode, pipe_mode, 1, PIPE_BUFFER_SIZE, 0, 0, sa
        )
        if handle == w.win32file.INVALID_HANDLE_VALUE:
            raise OSError("CreateNamedPipe failed")
        self._handle = handle
        self._ov = None
        try:
            ov = w.pywintypes.OVERLAPPED()
            ov.hEvent = w.win32event.CreateEvent(None, True, False, None)
            self._ov = ov
        except Exception:
            self.close()
            raise

    def _cancel_and_drain(self, overlapped):
        w = self._w
        with suppress(w.pywintypes.error):
            w.win32file.CancelIoEx(self._handle, overlapped)
        with suppress(w.pywintypes.error):
            w.win32file.GetOverlappedResult(self._handle, overlapped, True)

    def _wait_overlapped(self, overlapped, shutdown, is_stale, deadline=None):
        w = self._w
        while True:
            rc = w.win32event.WaitForSingleObject(overlapped.hEvent, 80)
            if rc == w.win32event.WAIT_OBJECT_0:
                return w.win32file.GetOverlappedResult(self._handle, overlapped, False)
            if shutdown.is_set() or is_stale() or (deadline is not None and time.monotonic() >= deadline):
                self._cancel_and_drain(overlapped)
                return None

    def wait_connected(self, shutdown, is_stale, timeout=12.0):
        w = self._w
        ov = self._ov
        ov.Offset = 0
        ov.OffsetHigh = 0
        w.win32event.ResetEvent(ov.hEvent)
        try:
            rc = w.win32pipe.ConnectNamedPipe(self._handle, ov)
            if rc in (0, w.winerror.ERROR_PIPE_CONNECTED):
                return
            if rc != w.winerror.ERROR_IO_PENDING:
                raise BrokenPipeError(f"ConnectNamedPipe rc={rc}")
        except w.pywintypes.error as exc:
            if exc.winerror == w.winerror.ERROR_PIPE_CONNECTED:
                return
            if exc.winerror != w.winerror.ERROR_IO_PENDING:
                raise BrokenPipeError from exc

        res = self._wait_overlapped(ov, shutdown, is_stale, deadline=time.monotonic() + timeout)
        if res is None:
            raise BrokenPipeError

    def write(self, data, shutdown, is_stale):
        w = self._w
        ov = self._ov
        view = memoryview(data)
        offset = 0
        while offset < len(view) and not shutdown.is_set() and not is_stale():
            ov.Offset = 0
            ov.OffsetHigh = 0
            w.win32event.ResetEvent(ov.hEvent)
            chunk = bytes(view[offset : offset + 32768])
            try:
                err, written = w.win32file.WriteFile(self._handle, chunk, ov)
            except w.pywintypes.error as exc:
                if exc.winerror in w.broken_codes:
                    raise BrokenPipeError from exc
                raise
            if err == w.winerror.ERROR_IO_PENDING:
                try:
                    written = self._wait_overlapped(ov, shutdown, is_stale)
                except w.pywintypes.error as exc:
                    if exc.winerror in w.broken_codes:
                        raise BrokenPipeError from exc
                    raise
                if written is None:
                    return
            if written <= 0:
                raise BrokenPipeError
            offset += written

    def close(self):
        w = self._w
        handle, self._handle = self._handle, None
        if handle is not None:
            # CloseHandle without DisconnectNamedPipe preserves buffered bytes for the reader until EOF.
            with suppress(w.pywintypes.error):
                w.win32api.CloseHandle(handle)
        ov, self._ov = self._ov, None
        if ov is not None and ov.hEvent:
            with suppress(w.pywintypes.error):
                w.win32api.CloseHandle(ov.hEvent)


def create_media_pipe(media_dir):
    if IS_WINDOWS:
        return WindowsNamedPipe(media_dir)
    return PosixFifoPipe(media_dir)
