"""Where a SolidWorks that went away had faulted, read from its own crash dump. Reads dumps only; changes nothing.

SolidWorks writes the dump under %LOCALAPPDATA%\\SolidWorks\\CXPD and later packs it into a zip under CXPA.
"""

import io
import struct
import zipfile
from pathlib import Path

EXCEPTION, MODULES, MISC = 6, 4, 15


def fault(data):
    """{"pid", "code", "where"} of a minidump's exception, "where" being module+offset; None if it holds no exception."""
    if data[:4] != b"MDMP":
        return None
    count, table = struct.unpack_from("<II", data, 8)
    streams = {}
    for index in range(count):
        kind, _, at = struct.unpack_from("<III", data, table + 12 * index)
        streams[kind] = at
    if EXCEPTION not in streams:
        return None
    at = streams[EXCEPTION]
    code = struct.unpack_from("<I", data, at + 8)[0]
    address = struct.unpack_from("<Q", data, at + 24)[0]
    pid = None
    if MISC in streams:
        _, flags, process = struct.unpack_from("<III", data, streams[MISC])
        pid = process if flags & 1 else None
    where = f"0x{address:x}"
    if MODULES in streams:
        at = streams[MODULES]
        for index in range(struct.unpack_from("<I", data, at)[0]):
            entry = at + 4 + 108 * index
            base, size = struct.unpack_from("<QI", data, entry)
            if base <= address < base + size:
                name = struct.unpack_from("<I", data, entry + 20)[0]
                length = struct.unpack_from("<I", data, name)[0]
                leaf = data[name + 4:name + 4 + length].decode("utf-16-le").rsplit("\\", 1)[-1]
                where = f"{leaf}+0x{address - base:x}"
                break
    return {"pid": pid, "code": f"0x{code:08x}", "where": where}


def _dumps(root, since):
    """(source, bytes) of every dump written since, newest first."""
    found = [path for pattern in ("CXPD/**/*.dmp", "CXPA/*.zip") for path in Path(root).glob(pattern)
             if path.stat().st_mtime >= since]
    for path in sorted(found, key=lambda item: item.stat().st_mtime, reverse=True):
        try:
            if path.suffix == ".zip":
                with zipfile.ZipFile(path) as packed:
                    for name in packed.namelist():
                        if name.lower().endswith(".dmp"):
                            yield f"{path.name}:{name}", packed.read(name)
            else:
                yield path.name, path.read_bytes()
        except (OSError, zipfile.BadZipFile):
            continue


def find(root, pid, since, copy_to=None):
    """The fault of the newest dump of process "pid" written since "since" (seconds, as st_mtime), or None. The dump is
    copied into the folder "copy_to". "root" is the SolidWorks folder under LocalAppData, as this side reads it."""
    for source, data in _dumps(root, since):
        try:
            answer = fault(data)
        except (struct.error, UnicodeDecodeError):
            continue
        if answer and answer["pid"] == pid:
            if copy_to:
                target = Path(copy_to) / f"crash-{pid}.dmp"
                target.write_bytes(data)
                answer["copy"] = str(target)
            return dict(answer, dump=source)
    return None
