using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;

// Run the game's own pitch animation, supplying time and omitting unrelated scene objects.
class CameraRecenterFixture
{
    static float now;
    static Func<float, float> recordedTime;
    static float WallTime() { return now; }
    static float CaptureTime() { return recordedTime(now); }
    static float Tick() { return 1f / 60f; }
    static void NoInput(PlayerCameraController controller, float delta) { }

    static IEnumerable<CodeInstruction> IsolateScene(IEnumerable<CodeInstruction> input)
    {
        var code = new List<CodeInstruction>(input);
        for (int i = 0; i < code.Count; i++)
        {
            var op = code[i];
            var next = i + 1 < code.Count ? code[i + 1].operand as FieldInfo : null;
            if (next != null && next.Name == "_characterController")
            {
                op.opcode = OpCodes.Ret;
                op.operand = null;
                yield return op;
                yield break;
            }
            var call = op.operand as MethodInfo;
            if (call != null)
            {
                string name = null;
                if (call.DeclaringType == typeof(UnityEngine.Time) && call.Name == "get_deltaTime") name = "Tick";
                if (call.DeclaringType == typeof(UnityEngine.Time) && call.Name == "get_unscaledTime") name = "WallTime";
                if (call.DeclaringType.Name == "ShipLogRecordingClock" && call.Name == "ReadTime") name = "CaptureTime";
                if (call.DeclaringType == typeof(PlayerCameraController) && call.Name == "UpdateInput") name = "NoInput";
                if (name != null) op.operand = AccessTools.Method(typeof(CameraRecenterFixture), name);
            }
            yield return op;
        }
    }

    static int Main(string[] args)
    {
        var mod = Assembly.LoadFrom(args[1]);
        var clock = mod.GetType("LocalOuterWildsControl.ShipLogRecordingClock", true);
        var timer = AccessTools.Field(clock, "Instance").GetValue(null);
        recordedTime = (Func<float, float>)Delegate.CreateDelegate(typeof(Func<float, float>), timer, AccessTools.Method(clock, "At"));
        var controller = typeof(PlayerCameraController);
        var update = AccessTools.Method(controller, "UpdateCamera");
        var begin = AccessTools.Method(controller, "SnapToDegreesOverSeconds");
        var pitch = AccessTools.Field(controller, "_degreesY");
        var isolated = new Harmony("qa.camera.scene");
        var production = new Harmony("qa.camera.recorder");
        var shim = new HarmonyMethod(typeof(CameraRecenterFixture), "IsolateScene") { after = new[] { production.Id } };
        isolated.Patch(begin, transpiler: shim);
        isolated.Patch(update, transpiler: shim);
        for (int version = 0; version <= 1; version++)
        {
            if (version == 1) AccessTools.Method(clock, "Install").Invoke(null, new object[] { production });
            var camera = FormatterServices.GetUninitializedObject(controller);
            pitch.SetValue(camera, -75f);
            now = 100f;
            begin.Invoke(camera, new object[] { 0f, 0f, 1.5f, true });
            now += .2f;
            update.Invoke(camera, new object[] { Tick() });
            float before = (float)pitch.GetValue(camera);
            if (before <= -75f || before >= -65f) throw new Exception("Invalid initial pitch");
            // Apply an actual recorder hold, including when the game still uses its original clock.
            AccessTools.Method(clock, "Hold").Invoke(timer, new object[] { now });
            now += 7.567f;
            AccessTools.Method(clock, "Release").Invoke(timer, new object[] { now, 123 });
            update.Invoke(camera, new object[] { Tick() });
            float resumed = (float)pitch.GetValue(camera);
            now += Tick();
            update.Invoke(camera, new object[] { Tick() });
            float next = (float)pitch.GetValue(camera);
            Console.WriteLine("{0} pitch: before={1:F3} resumed={2:F3} next={3:F3}", version == 0 ? "Original" : "Fixed", before, resumed, next);
            if (version == 0 && Math.Abs(resumed) > .001f) throw new Exception("Old snap not reproduced");
            if (version == 1 && (Math.Abs(resumed - before) > .001f || next <= resumed || next - resumed > 2f))
                throw new Exception("Hold changed camera pitch or failed to resume motion");
            now += 1.5f;
            update.Invoke(camera, new object[] { Tick() });
            if (Math.Abs((float)pitch.GetValue(camera)) > .001f) throw new Exception("Recenter did not finish");
        }
        return 0;
    }
}
