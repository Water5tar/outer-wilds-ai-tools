"""Read the 89-vertex landing display from the supported PC game asset at build time."""
import hashlib
import mmap
from pathlib import Path
import struct
import sys


def landing_screen(asset):
    # Serialized mesh layout for the recorded build. Validate the exported coordinates
    # and indices together so an incompatible game update fails before compilation.
    marker = struct.pack("<I", 16) + b"LandingCamScreen"
    with asset.open("rb") as source, mmap.mmap(source.fileno(), 0, access=mmap.ACCESS_READ) as data:
        pos = data.find(marker)
        while pos >= 0:
            if pos + 1004 + 89 * 60 <= len(data):
                indices = struct.unpack_from("<408H", data, pos + 120)
                if max(indices) < 89:
                    result = bytearray(struct.pack("<ii", 89, 136))
                    for index in range(89):
                        offset = pos + 1004 + index * 60
                        result.extend(data[offset:offset + 12])
                        result.extend(data[offset + 44:offset + 52])
                    result.extend(indices)
                    if hashlib.sha256(result).hexdigest() == "8314ef6ca8eaae530776ab85a76fa67b513e92d69ad9948b51a4970a80bc5f92":
                        return result
            pos = data.find(marker, pos + len(marker))
    raise ValueError("Unsupported LandingCamScreen layout in " + str(asset))


if __name__ == "__main__":
    asset = Path(sys.argv[1]) / "OuterWilds_Data" / "sharedassets1.assets"
    Path(sys.argv[2]).write_bytes(landing_screen(asset))
