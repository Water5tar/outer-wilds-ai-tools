"""Select a working Windows capture adapter and a backup encoder on this host."""
from functools import lru_cache
import subprocess
import sys


def probe(ffmpeg, args):
    try:
        p = subprocess.run([str(ffmpeg), "-nostdin", "-v", "error", *args,
                            "-frames:v", "1", "-f", "null", "-"],
                           capture_output=True, timeout=4, creationflags=subprocess.CREATE_NO_WINDOW)
        return p.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


@lru_cache(maxsize=8)
def adapter(ffmpeg, preferred="0"):
    source = ["-f", "lavfi", "-i", "color=s=64x64:d=0.1",
              "-vf", "format=bgra,hwupload,hwdownload,format=bgra"]
    for device in dict.fromkeys([preferred, "0", "1", "2", "3"]):
        spec = "d3d11va=gpu:" + device
        if probe(ffmpeg, ["-init_hw_device", spec, "-filter_hw_device", "gpu", *source]):
            return spec
    return None


@lru_cache(maxsize=4)
def backup_codec(ffmpeg):
    hardware = ["-c:v", "h264_mf", "-hw_encoding", "1", "-b:v", "12M"]
    if probe(ffmpeg, ["-f", "lavfi", "-i", "color=s=1280x720:r=30:d=0.1",
                      "-vf", "format=nv12", *hardware]):
        return hardware
    return ["-c:v", "libx264", "-threads", "2", "-preset", "ultrafast",
            "-tune", "zerolatency", "-crf", "16"]


if __name__ == "__main__":
    print(adapter(sys.argv[1]) or "")
