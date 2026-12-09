using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // Preserve native unscaled animation time, excluding just the recorder's own holds.
    internal sealed class ShipLogRecordingClock
    {
        private bool held;
        private float heldAt;
        private double excluded;
        private int resumeFrame = -1;

        internal void Hold(float now)
        {
            if (held) return;
            heldAt = now;
            held = true;
        }

        internal void Release(float now, int frame)
        {
            if (!held) return;
            excluded += (double)now - heldAt;
            held = false;
            resumeFrame = frame;
        }

        internal float At(float now) { return (float)((held ? heldAt : now) - excluded); }
        internal float Delta(float delta, int frame) { return held || frame == resumeFrame ? 0f : delta; }

        internal static readonly ShipLogRecordingClock Instance = new ShipLogRecordingClock();
        private static readonly MethodInfo rawTime = AccessTools.PropertyGetter(typeof(Time), "unscaledTime");
        private static readonly MethodInfo rawDelta = AccessTools.PropertyGetter(typeof(Time), "unscaledDeltaTime");
        private static readonly MethodInfo recordedTime = AccessTools.Method(typeof(ShipLogRecordingClock), "ReadTime");
        private static readonly MethodInfo recordedDelta = AccessTools.Method(typeof(ShipLogRecordingClock), "ReadDelta");

        private static float ReadTime() { return Instance.At(Time.unscaledTime); }
        private static float ReadDelta() { return Instance.Delta(Time.unscaledDeltaTime, Time.frameCount); }

        internal static void Install(Harmony harmony)
        {
            var patch = new HarmonyMethod(typeof(ShipLogRecordingClock), "UseRecordingTime");
            // Native recentering timestamps its start and progress on the wall clock.
            // Its companion body rotation already uses game time and stops during a hold.
            harmony.Patch(AccessTools.Method(typeof(PlayerCameraController), "SnapToDegreesOverSeconds"), transpiler: patch);
            harmony.Patch(AccessTools.Method(typeof(PlayerCameraController), "UpdateCamera"), transpiler: patch);
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var type in typeof(ShipLogController).Assembly.GetTypes())
            {
                // The shared canvas animator also timestamps the log's fades.
                if (type != typeof(CanvasGroupAnimator) && !type.Name.StartsWith("ShipLog", StringComparison.Ordinal)) continue;
                foreach (var method in type.GetMethods(flags))
                {
                    if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null) continue;
                    foreach (var entry in PatchProcessor.ReadMethodBody(method))
                    {
                        if (!Equals(entry.Value, rawTime) && !Equals(entry.Value, rawDelta)) continue;
                        harmony.Patch(method, transpiler: patch);
                        break;
                    }
                }
            }
        }

        private static IEnumerable<CodeInstruction> UseRecordingTime(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(rawTime)) instruction.operand = recordedTime;
                else if (instruction.Calls(rawDelta)) instruction.operand = recordedDelta;
                yield return instruction;
            }
        }
    }
}
