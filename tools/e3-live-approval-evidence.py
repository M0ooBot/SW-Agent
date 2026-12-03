"""Persist the two viewport renders from an exact routed first-save review."""

from base64 import b64decode
from hashlib import sha256
from struct import unpack


def persist_capture(folder, response, change):
    capture = response["capture"]
    if capture["changeId"] != change or capture["hwnd"] <= 0 or capture["nativeDpi"] <= 0:
        raise RuntimeError("The capture does not identify the routed approval window.")
    images = {}
    for dpi in (96, 144):
        png = b64decode(capture.pop(f"png{dpi}"), validate=True)
        if not png.startswith(b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR") or len(png) > 4 * 1024 * 1024:
            raise RuntimeError(f"The live {dpi} DPI capture did not return a bounded PNG.")
        width, height = unpack(">II", png[16:24])
        if not (0 < width <= 1600 * dpi / 96 and 0 < height <= 1200 * dpi / 96):
            raise RuntimeError(f"The live {dpi} DPI capture exceeded its viewport bounds.")
        path = folder / f"{change}-{dpi}.png"
        images[dpi] = (path, png, {"dpi": dpi, "width": width, "height": height,
                                   "file": str(path.resolve()), "sha256": sha256(png).hexdigest()})

    folder.mkdir(parents=True, exist_ok=True)
    for path, png, _ in images.values():
        with path.open("xb") as output:
            output.write(png)
    capture["images"] = [image[2] for image in images.values()]
    return response
