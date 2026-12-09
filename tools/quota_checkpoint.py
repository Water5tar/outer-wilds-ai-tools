"""Native recording-resume operation, extracted from the production checkpoint launcher."""
import json

from capture_pause import freeze_recording, recording_protocol, request


def resume_recording(pid, log_path):
    with log_path.open("a", encoding="utf-8") as log:
        if log.tell():
            raise RuntimeError("The continuation take already has recording events.")
        if recording_protocol() >= 2:
            data = request("unlock_held", pid)
        else:
            # Old mods unlock by resuming. Close that first interval in this process.
            data = request("continue", pid)
            if data["checkpoint_locked"] or data["capture_paused"]:
                raise RuntimeError("The game did not release checkpoint hold.")
            try:
                log.write(json.dumps(dict(data, action="resume")) + "\n")
                log.flush()
            finally:
                data = freeze_recording(pid)
                log.write(json.dumps(data) + "\n")
        if data["checkpoint_locked"] or not data["capture_paused"]:
            raise RuntimeError("Expected an unlocked recording freeze.")
        return data
