using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

namespace LocalOuterWildsControl
{
    internal sealed class SignalscopeAssist : MonoBehaviour
    {
        private const string Channel = "Local\\CodexOuterWildsSignalscope";
        private const int Capacity = 65536;
        private const int PayloadOffset = 36;
        private const int ActionStatus = 1;
        private const int ActionSweep = 2;

        private sealed class SignalSample
        {
            internal AudioSignal Signal;
            internal int Index;
            internal string Label;
            internal bool Known;
            internal int DistanceMeters;
            internal float YawDeg;
            internal float PitchDeg;
            internal string Elevation;
            internal float DegreesFromScope;
            internal float Strength;
        }

        private MemoryMappedFile map;
        private MemoryMappedViewAccessor channel;
        private long handled;

        private bool sweeping;
        private long sweepRequestId;
        private int sweepTargetIndex;
        private AudioSignal sweepTarget;
        private float sweepStartedAt;
        private float alignedSince = -1f;

        private void Awake()
        {
            map = MemoryMappedFile.CreateOrOpen(Channel, Capacity);
            channel = map.CreateViewAccessor();
            handled = channel.ReadInt64(0);
            using (var process = Process.GetCurrentProcess())
            {
                channel.Write(24, process.Id);
            }
        }

        private void OnDestroy()
        {
            sweeping = false;
            sweepTarget = null;
            if (channel != null)
            {
                channel.Write(24, 0);
                channel.Dispose();
                channel = null;
            }
            if (map != null)
            {
                map.Dispose();
                map = null;
            }
        }

        private void Update()
        {
            if (channel == null) return;

            long reqId = channel.ReadInt64(0);
            if (reqId != handled && (reqId & 1) == 0)
            {
                int action = channel.ReadInt32(8);
                int targetIndex = channel.ReadInt32(12);
                if (reqId == channel.ReadInt64(0))
                {
                    handled = reqId;
                    HandleRequest(reqId, action, targetIndex);
                }
            }

            if (sweeping)
            {
                StepSweep();
            }
        }

        private void HandleRequest(long reqId, int action, int targetIndex)
        {
            if (action == ActionStatus)
            {
                SignalFrequency freq;
                bool zoomed;
                List<SignalSample> samples;
                string error;
                if (!TrySampleSignals(out freq, out zoomed, out samples, out error))
                {
                    Respond(reqId, -1, BuildErrorJson(error));
                    return;
                }
                Respond(reqId, 0, BuildPayloadJson(freq, zoomed, samples, -1, false));
                return;
            }

            if (action == ActionSweep)
            {
                if (!CanActivelySweep())
                {
                    Respond(reqId, -1, BuildErrorJson("Game must be active, focused, and unpaused to sweep the signalscope."));
                    return;
                }
                SignalFrequency freq;
                bool zoomed;
                List<SignalSample> samples;
                string error;
                if (!TrySampleSignals(out freq, out zoomed, out samples, out error))
                {
                    Respond(reqId, -1, BuildErrorJson(error));
                    return;
                }
                if (samples.Count == 0)
                {
                    Respond(reqId, -2, BuildPayloadJson(freq, zoomed, samples, -1, false));
                    return;
                }

                int clamped = Mathf.Clamp(targetIndex, 0, samples.Count - 1);
                sweeping = true;
                sweepRequestId = reqId;
                sweepTargetIndex = clamped;
                sweepTarget = samples[clamped].Signal;
                sweepStartedAt = Time.unscaledTime;
                alignedSince = -1f;
                return;
            }

            Respond(reqId, -1, BuildErrorJson("Unknown signalscope action."));
        }

        private static bool CanActivelySweep()
        {
            return Application.isFocused
                && Cursor.lockState == CursorLockMode.Locked
                && Time.timeScale > 0f
                && Mouse.current != null
                && (OWInput.IsInputMode(InputMode.Character) || OWInput.IsInputMode(InputMode.ScopeZoom));
        }

        private void StepSweep()
        {
            if (!CanActivelySweep() || sweepTarget == null || !sweepTarget.gameObject.activeInHierarchy)
            {
                sweeping = false;
                sweepTarget = null;
                Respond(sweepRequestId, -3, BuildErrorJson("Signalscope sweep interrupted (focus, input mode, or target lost)."));
                return;
            }

            ToolModeSwapper swapper = Locator.GetToolModeSwapper();
            Signalscope scope = swapper != null ? swapper.GetSignalScope() : null;
            if (swapper == null || swapper.GetToolMode() != ToolMode.SignalScope || scope == null)
            {
                sweeping = false;
                sweepTarget = null;
                Respond(sweepRequestId, -3, BuildErrorJson("Signalscope was unequipped during sweep."));
                return;
            }

            float elapsed = Time.unscaledTime - sweepStartedAt;
            if (elapsed >= 3.2f)
            {
                FinishSweep(true);
                return;
            }

            Transform cam = ResolveCameraTransform();
            PlayerCharacterController player = Locator.GetPlayerController();
            if (cam == null || player == null)
            {
                sweeping = false;
                sweepTarget = null;
                Respond(sweepRequestId, -3, BuildErrorJson("Player or camera unavailable during sweep."));
                return;
            }

            Vector3 up = player.transform.up;
            Vector3 toTarget = sweepTarget.transform.position - cam.position;
            if (toTarget.sqrMagnitude < 1e-4f)
            {
                FinishSweep(false);
                return;
            }

            Vector3 dir = toTarget.normalized;
            Vector3 camFwdFlat = ResolveFlatForward(cam.forward, player.transform.forward, up);
            Vector3 dirFlat = Vector3.ProjectOnPlane(dir, up);
            float yawErr = dirFlat.sqrMagnitude < 1e-4f ? 0f : Vector3.SignedAngle(camFwdFlat, dirFlat.normalized, up);

            float curPitch = Mathf.Asin(Mathf.Clamp(Vector3.Dot(cam.forward, up), -1f, 1f)) * Mathf.Rad2Deg;
            float wantPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(Vector3.Dot(dir, up), -1f, 1f)) * Mathf.Rad2Deg, -78f, 78f);
            float pitchErr = wantPitch - curPitch;

            if (Mathf.Abs(yawErr) <= 1.8f && Mathf.Abs(pitchErr) <= 1.8f)
            {
                if (alignedSince < 0f)
                {
                    alignedSince = Time.unscaledTime;
                }
                else if (Time.unscaledTime - alignedSince >= 0.25f)
                {
                    FinishSweep(false);
                    return;
                }
            }
            else
            {
                alignedSince = -1f;
            }

            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.033f);
            float dx = Mathf.Abs(yawErr) < 0.8f ? 0f : Mathf.Clamp(yawErr * 5.5f, -120f, 120f) * dt / 0.097f;
            float dy = Mathf.Abs(pitchErr) < 0.8f ? 0f : Mathf.Clamp(pitchErr * 5.5f, -80f, 80f) * dt / 0.097f;
            if (dx != 0f || dy != 0f)
            {
                CameraInput.QueueMouseDelta(new Vector2(dx, dy));
            }
        }

        private void FinishSweep(bool timedOut)
        {
            AudioSignal aimedSignal = sweepTarget;
            int fallbackIndex = sweepTargetIndex;
            sweeping = false;
            sweepTarget = null;

            SignalFrequency freq;
            bool zoomed;
            List<SignalSample> samples;
            string error;
            if (!TrySampleSignals(out freq, out zoomed, out samples, out error))
            {
                Respond(sweepRequestId, -3, BuildErrorJson(error));
                return;
            }

            int aimedIndex = fallbackIndex;
            for (int i = 0; i < samples.Count; i++)
            {
                if (ReferenceEquals(samples[i].Signal, aimedSignal))
                {
                    aimedIndex = i;
                    break;
                }
            }
            Respond(sweepRequestId, 0, BuildPayloadJson(freq, zoomed, samples, aimedIndex, timedOut));
        }

        private static Transform ResolveCameraTransform()
        {
            OWCamera owCam = Locator.GetPlayerCamera();
            if (owCam == null) return null;
            return owCam.mainCamera != null ? owCam.mainCamera.transform : owCam.transform;
        }

        private static Vector3 ResolveFlatForward(Vector3 camForward, Vector3 playerForward, Vector3 up)
        {
            Vector3 flat = Vector3.ProjectOnPlane(camForward, up);
            if (flat.sqrMagnitude < 1e-4f)
            {
                flat = Vector3.ProjectOnPlane(playerForward, up);
            }
            if (flat.sqrMagnitude < 1e-4f)
            {
                return Vector3.forward;
            }
            return flat.normalized;
        }

        private bool TrySampleSignals(
            out SignalFrequency freq,
            out bool zoomed,
            out List<SignalSample> samples,
            out string error)
        {
            freq = SignalFrequency.Default;
            zoomed = false;
            samples = new List<SignalSample>();
            error = "";

            ToolModeSwapper swapper = Locator.GetToolModeSwapper();
            if (swapper == null || swapper.GetToolMode() != ToolMode.SignalScope)
            {
                error = "Signalscope is not currently equipped (press Y first).";
                return false;
            }

            if (!OWInput.IsInputMode(InputMode.Character) && !OWInput.IsInputMode(InputMode.ScopeZoom))
            {
                error = "Player is not in character/scope mode.";
                return false;
            }

            Signalscope scope = swapper.GetSignalScope();
            Transform cam = ResolveCameraTransform();
            PlayerCharacterController player = Locator.GetPlayerController();
            if (scope == null || cam == null || player == null)
            {
                error = "Signalscope, camera, or player controller unavailable.";
                return false;
            }

            freq = scope.GetFrequencyFilter();
            zoomed = scope.InZoomMode();

            Vector3 up = player.transform.up;
            Vector3 camFwdFlat = ResolveFlatForward(cam.forward, player.transform.forward, up);

            List<AudioSignal> rawSignals = Locator.GetAudioSignals();
            if (rawSignals != null)
            {
                for (int i = 0; i < rawSignals.Count; i++)
                {
                    AudioSignal s = rawSignals[i];
                    if (s == null || !s.gameObject.activeInHierarchy || !s.IsActive() || !s.CanBePickedUpByScope())
                    {
                        continue;
                    }
                    if (s.GetFrequency() != freq)
                    {
                        continue;
                    }

                    Vector3 delta = s.transform.position - cam.position;
                    float dist = delta.magnitude;
                    Vector3 dir = dist > 1e-4f ? (delta / dist) : cam.forward;
                    Vector3 dirFlat = Vector3.ProjectOnPlane(dir, up);
                    float yawDeg = dirFlat.sqrMagnitude < 1e-4f ? 0f : Vector3.SignedAngle(camFwdFlat, dirFlat.normalized, up);
                    float pitchDeg = Mathf.Asin(Mathf.Clamp(Vector3.Dot(dir, up), -1f, 1f)) * Mathf.Rad2Deg;
                    string elevation = pitchDeg >= 12f ? "上方" : (pitchDeg <= -12f ? "下方" : "平视");

                    bool known = PlayerData.KnowsSignal(s.GetName());
                    string label = known ? AudioSignal.SignalNameToString(s.GetName()) : "未知";

                    var sample = new SignalSample();
                    sample.Signal = s;
                    sample.Label = string.IsNullOrEmpty(label) ? "未知" : label;
                    sample.Known = known;
                    sample.DistanceMeters = Mathf.RoundToInt(dist);
                    sample.YawDeg = yawDeg;
                    sample.PitchDeg = pitchDeg;
                    sample.Elevation = elevation;
                    sample.DegreesFromScope = s.GetDegreesFromScope();
                    sample.Strength = s.GetSignalStrength();
                    samples.Add(sample);
                }
            }

            samples.Sort(CompareSamplesByDistance);
            for (int i = 0; i < samples.Count; i++)
            {
                samples[i].Index = i;
            }
            return true;
        }

        private static int CompareSamplesByDistance(SignalSample left, SignalSample right)
        {
            return left.DistanceMeters.CompareTo(right.DistanceMeters);
        }

        private static string BuildErrorJson(string message)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{{\"ok\":false,\"error\":\"{0}\"}}",
                EscapeJson(message));
        }

        private static string BuildPayloadJson(
            SignalFrequency freq,
            bool zoomed,
            List<SignalSample> samples,
            int aimedIndex,
            bool timedOut)
        {
            string freqName = AudioSignal.FrequencyToString(freq, false);
            if (string.IsNullOrEmpty(freqName))
            {
                freqName = freq.ToString();
            }

            var sb = new StringBuilder();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{{\"ok\":true,\"frequency\":\"{0}\",\"zoomed\":{1},\"signal_count\":{2}",
                EscapeJson(freqName),
                zoomed ? "true" : "false",
                samples.Count);

            if (aimedIndex >= 0)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, ",\"aimed_index\":{0}", aimedIndex);
            }
            if (timedOut)
            {
                sb.Append(",\"timed_out\":true");
            }

            sb.Append(",\"signals\":[");
            for (int i = 0; i < samples.Count; i++)
            {
                if (i != 0) sb.Append(',');
                SignalSample item = samples[i];
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{{\"index\":{0},\"label\":\"{1}\",\"known\":{2},\"distance_m\":{3},\"yaw_deg\":{4:0.0},\"pitch_deg\":{5:0.0},\"elevation\":\"{6}\",\"degrees_from_scope\":{7:0.0},\"strength\":{8:0.000}}}",
                    item.Index,
                    EscapeJson(item.Label),
                    item.Known ? "true" : "false",
                    item.DistanceMeters,
                    item.YawDeg,
                    item.PitchDeg,
                    EscapeJson(item.Elevation),
                    item.DegreesFromScope,
                    item.Strength);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string EscapeJson(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\\') sb.Append("\\\\");
                else if (ch == '"') sb.Append("\\\"");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\t') sb.Append("\\t");
                else if (ch < ' ') sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:X4}", (int)ch);
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        private void Respond(long reqId, int statusCode, string jsonPayload)
        {
            if (channel == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes(jsonPayload ?? "{}");
            int len = Math.Min(bytes.Length, Capacity - PayloadOffset);
            channel.Write(28, statusCode);
            channel.Write(32, len);
            if (len > 0)
            {
                channel.WriteArray(PayloadOffset, bytes, 0, len);
            }
            channel.Write(16, reqId);
        }
    }
}
