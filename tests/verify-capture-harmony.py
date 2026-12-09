"""Install and remove the compiled prefixes in an isolated Mono host without UnityPlayer."""
from pathlib import Path
import ctypes as c
import os
import json
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent
GAME = Path(os.environ["OW_GAME_DIR"])
MANAGED = GAME / "OuterWilds_Data/Managed"
LOADER = Path(os.environ["OWML_DIR"])
MONO = GAME / "MonoBleedingEdge"
PROBE = r'''
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Linq;
using System.Runtime.Serialization;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
class Probe {
 static Func<float,float> elevation;
 static bool SampleFloor(Vector3 at, Vector3 up, float rise, float drop, float normal, out RaycastHit hit) {
  hit = new RaycastHit();
  float y = elevation(at.x);
  if (!(y >= at.y-drop && y <= at.y+rise)) return false;
  hit.point = new Vector3(at.x, y, at.z);
  return true;
 }
 static bool CheckEdges(Assembly mod) {
  var guard = mod.GetType("LocalOuterWildsControl.WalkingGround", true);
  var supported = guard.GetMethod("Supported", BindingFlags.Static | BindingFlags.NonPublic);
  var sample = Delegate.CreateDelegate(supported.GetParameters()[4].ParameterType,
      typeof(Probe).GetMethod("SampleFloor", BindingFlags.Static | BindingFlags.NonPublic));
  Func<float,bool> canWalk = dx => {
    var args = new List<object> { Vector3.zero, Vector3.up, new Vector3(dx,0,0), 2.8f, sample };
    if (supported.GetParameters().Length>=6) args.Add(0f); // Synthetic floor with no torso barriers.
    if (supported.GetParameters().Length==7) args.Add(0.42f); // Strict walking profile.
    return (bool)supported.Invoke(null,args.ToArray());
  };
  elevation = x => 0;
  if (!canWalk(1)) return false;
  elevation = x => (float)Math.Floor(x/.4)*.18f;
  if (!canWalk(1) || !canWalk(-1)) return false;
  elevation = x => x > .9f ? -3f : 0f;
  if (canWalk(1) || !canWalk(-1)) return false;
  elevation = x => x > .6f && x < 1.4f ? float.NaN : 0f;
  if (canWalk(1)) return false;
  Console.WriteLine("Verified walking probes on level ground, ascending/descending stairs, a drop, retreat and a gap.");
  return true;
 }
 static void CheckMovementAndPresentation(Assembly mod) {
  const BindingFlags stat=BindingFlags.Static|BindingFlags.NonPublic;
  const BindingFlags inst=BindingFlags.Instance|BindingFlags.NonPublic;
  var guard=mod.GetType("LocalOuterWildsControl.WalkingGround",true);
  var size=(Vector2)guard.GetMethod("CapsuleSize",stat).Invoke(null,new object[]{.4f,1.8f,1,new Vector3(1.25f,1f,1f)});
  var ends=new object[]{Vector3.zero,Vector3.up,size.x,size.y,Vector3.zero,Vector3.zero};
  guard.GetMethod("BodyEnds",stat).Invoke(null,ends);
  if(Math.Abs(size.x-.5f)>.001f || Math.Abs(((Vector3)ends[5]).y+size.x-1.8f)>.001f)
      throw new Exception("Actual shoulder width or head clearance shrunk");
  Func<string,object[],bool> g=(name,args)=>(bool)guard.GetMethod(name,stat).Invoke(null,args);
  if(!g("BlocksBody",new object[]{Vector3.back,Vector3.up,Vector3.forward}) ||
      g("BlocksBody",new object[]{Vector3.back,Vector3.up,Vector3.back}) ||
      g("BlocksBody",new object[]{Vector3.up,Vector3.up,Vector3.forward}))
      throw new Exception("Obstacle, retreat or supporting floor misclassified");
  if(!g("Stalled",new object[]{.50f,.03f}) || g("Stalled",new object[]{.15f,.02f}) ||
      g("Stalled",new object[]{.55f,.22f})) throw new Exception("Stall decisions");
  if(!g("TurnedDown",new object[]{Vector3.up,Vector3.right}) ||
      g("TurnedDown",new object[]{Vector3.up,new Vector3(.12f,.993f,0f)})) throw new Exception("Gravity direction");
  for(int mask=0;mask<16;mask++) {
    bool ground=(mask&1)!=0, charge=(mask&2)!=0, release=(mask&4)!=0, thrust=(mask&8)!=0;
    if(g("FreeMovement",new object[]{ground,charge,release,thrust})!=(mask!=1))
      throw new Exception("Voluntary movement intercepted");
  }
  var nav=mod.GetType("LocalOuterWildsControl.PointNavigation",true);
  var agent=FormatterServices.GetUninitializedObject(nav);
  var hooks=new Harmony("qa.selected.jump");
  try {
    nav.GetField("harmony",inst).SetValue(agent,hooks);
    nav.GetMethod("HookJump",inst).Invoke(agent,null);
    var methods=hooks.GetPatchedMethods().ToArray();
    if(!new[]{"GetValue","IsPressed","IsNewlyPressed","IsNewlyReleased"}.All(n=>methods.Any(m=>m.Name==n)))
      throw new Exception("Selected jump input hook missing");
  } finally { hooks.UnpatchSelf(); }
  var held=nav.GetMethod("LeapHeld",stat);
  for(int f=5;f<12;f++) {
    bool actual=(bool)held.Invoke(null,new object[]{f,7,10});
    if(actual!=(f>=7 && f<10)) throw new Exception("Jump press or release lost");
  }
  var cp=mod.GetType("LocalOuterWildsControl.CapturePause",true);
  var pause=FormatterServices.GetUninitializedObject(cp);
  var survival=cp.GetField("survival",inst);
  if(survival!=null) survival.SetValue(pause,FormatterServices.GetUninitializedObject(survival.FieldType));
  cp.GetMethod("PresentationStarted",inst).Invoke(pause,null);
  Func<bool> ready=()=>(bool)cp.GetMethod("CanFreezeRecording",inst).Invoke(pause,new object[]{long.MaxValue});
  if(ready()) throw new Exception("Presentation interrupted");
  var scene=cp.GetMethod("SceneLoadStarted",inst);
  var solar=Enum.Parse(scene.GetParameters()[0].ParameterType,"SolarSystem");
  scene.Invoke(pause,new object[]{solar,solar});
  cp.GetMethod("SceneLoaded",inst).Invoke(pause,new object[]{solar,solar});
  if(ready()) throw new Exception("Reload or wake interrupted");
  cp.GetMethod("WakingUp",inst).Invoke(pause,null);
  if(ready()) throw new Exception("Eye opening interrupted");
  cp.GetMethod("FinishedOpeningEyes",inst).Invoke(pause,null);
  if(!ready()) throw new Exception("Control not returned");
  var proofType=mod.GetType("LocalOuterWildsControl.TransitionProof",true);
  var proof=FormatterServices.GetUninitializedObject(proofType);
  using(var scratch=MemoryMappedFile.CreateNew("ow-proof-"+Guid.NewGuid(),256))
  using(var page=scratch.CreateViewAccessor()) {
    proofType.GetField("view",inst).SetValue(proof,page);
    proofType.GetMethod("Begin",inst).Invoke(proof,null);
    foreach(int k in new[]{1,2,3,4}) proofType.GetMethod("Mark",inst).Invoke(proof,new object[]{k});
    proofType.GetMethod("Publish",inst).Invoke(proof,new object[]{42L,2345L});
    if(page.ReadInt64(0)!=42 || page.ReadInt64(8)!=2345 || page.ReadInt32(16)!=4 ||
       page.ReadInt32(32)!=1 || page.ReadInt32(68)!=4) throw new Exception("Presentation evidence lost");
  }
  Console.WriteLine("Verified obstacle/retreat, stall, changed ground, 16 manual input combinations, jump charge/release and presentation through wake.");
 }
 static void CheckRecordingMouse(Assembly mod, string driverPath) {
  const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
  var camera = mod.GetType("LocalOuterWildsControl.CameraInput", true);
  var owner = FormatterServices.GetUninitializedObject(camera);
  var driver = Assembly.LoadFrom(driverPath).GetType("OuterWildsInput", true);
  var driverView = driver.GetField("cameraView", BindingFlags.Static | BindingFlags.NonPublic);
  var forward = driver.GetMethod("ForwardGuardedMove", BindingFlags.Static | BindingFlags.NonPublic);
  var publish = camera.GetMethod("PublishMoveRoute", fields);
  var guard = camera.GetMethod("GuardRelativeMouse", fields);
  var step = camera.GetMethod("SetRecordingStep", fields);
  using (var map = MemoryMappedFile.CreateNew("ow-mouse-" + Guid.NewGuid(), 64))
  using (var view = map.CreateViewAccessor()) {
   driverView.SetValue(null, view);
   try {
    camera.GetField("cameraView", fields).SetValue(owner, view);
    camera.GetField("hadFocus", fields).SetValue(owner, true);
    camera.GetField("hadLock", fields).SetValue(owner, true);
    camera.GetField("guardUntil", fields).SetValue(owner, 4);
    step.Invoke(owner, new object[] {true});
    // Replay the recorded small look while moving, including updates well past the old guard.
    for (int frame=1; frame<=20; frame++) {
     var tick = new object[] {frame};
     if (!(bool)guard.Invoke(owner, tick)) throw new Exception("Unfiltered native motion during recording");
     publish.Invoke(owner, tick);
     if (!(bool)forward.Invoke(null, new object[] {-1,-3})) throw new Exception("Command fell back to native motion");
    }
    if (view.ReadInt32(48)!=-20 || view.ReadInt32(52)!=-60) throw new Exception("Lost or duplicated look input");
    camera.GetField("hadLock", fields).SetValue(owner, false);
    if ((bool)guard.Invoke(owner,new object[]{21})) throw new Exception("Free menu pointer guarded");
    camera.GetField("hadLock", fields).SetValue(owner, true);
    step.Invoke(owner,new object[]{false});
    publish.Invoke(owner,new object[]{22});
    if ((bool)guard.Invoke(owner,new object[]{22}) || (bool)forward.Invoke(null,new object[]{1,1}))
     throw new Exception("Manual camera route not restored");
   } finally { driverView.SetValue(null,null); }
  }
  Console.WriteLine("Verified recorded move across 20 updates, both axis totals, menu input and manual release.");
 }
 static int Main(string[] args) {
  var game=Assembly.LoadFrom(args[0]);
  var mod=Assembly.LoadFrom(args[1]);
  VerifyIslandSeparation.Run(mod);
  if (mod.GetType("LocalOuterWildsControl.WalkingGround") != null && !CheckEdges(mod)) return 10;
  var type=mod.GetType("LocalOuterWildsControl.CapturePause");
  var protocol=type.GetField("RecordingFreezeProtocol", BindingFlags.Static | BindingFlags.NonPublic);
  if(protocol!=null && (int)protocol.GetRawConstantValue()>=5) CheckMovementAndPresentation(mod);
  if(protocol!=null && (int)protocol.GetRawConstantValue()>=4) CheckRecordingMouse(mod,args[2]);
  var pause=FormatterServices.GetUninitializedObject(type);
  const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
  var warnings=new HashSet<string>();
  type.GetField("warnings",flags).SetValue(pause,warnings);
  var id="local.outerwilds.capturepause";
  MethodInfo[] methods={
    game.GetType("OWAudioSource").GetMethod("UpdateLocalFade",flags),
    game.GetType("AudioParameter").GetMethod("Update",flags),
    game.GetType("BaseInputManager").GetMethod("UpdateMouse",flags),
    game.GetType("AxisSmoothingBuffer").GetMethod("Update",flags),
    game.GetType("ShipLogController").GetMethod("Update",flags)
  };
  type.GetMethod("InstallPatches",flags).Invoke(pause,null);
  if(warnings.Count!=0) return 2;
  var clock=mod.GetType("LocalOuterWildsControl.ShipLogRecordingClock",true);
  var timer=Activator.CreateInstance(clock,true);
  var hold=clock.GetMethod("Hold",flags);
  var release=clock.GetMethod("Release",flags);
  Func<float,float> at = n => (float)clock.GetMethod("At",flags).Invoke(timer,new object[]{n});
  Func<float,int,float> delta = (n,f) => (float)clock.GetMethod("Delta",flags).Invoke(timer,new object[]{n,f});
  hold.Invoke(timer,new object[]{72.82f});
  hold.Invoke(timer,new object[]{74f});
  if(at(76.98f)!=72.82f || delta(.016f,100)!=0f) return 5;
  release.Invoke(timer,new object[]{76.98f,101});
  if(at(76.98f)!=72.82f || delta(.016f,101)!=0f || delta(.016f,102)!=.016f) return 6;
  hold.Invoke(timer,new object[]{77.98f});
  release.Invoke(timer,new object[]{8077.98f,200});
  if(Math.Abs(at(8078.48f)-74.32f)>.001f) return 7;
  var clockMethods=Harmony.GetAllPatchedMethods().Where(m => Harmony.GetPatchInfo(m).Transpilers.Any(p => p.owner==id)).ToArray();
  foreach(var essential in new[]{"ShipLogDetectiveMode.UpdateMode","ShipLogDetectiveMode.UpdateRevealAnimation","ShipLogEntryCard.Update","ShipLogEntryLink.Update","ShipLogMapMode.UpdateMapCamera","CanvasGroupAnimator.OnWillRenderCanvases"})
    if(!clockMethods.Any(m=>m.DeclaringType.Name+"."+m.Name==essential)) return 8;
  foreach(var m in clockMethods) {
    var calls=PatchProcessor.GetCurrentInstructions(m).Select(i=>i.operand as MethodInfo).Where(mi=>mi!=null).ToArray();
    if(!calls.Any(mi=>mi.DeclaringType==clock) || calls.Any(mi=>mi.DeclaringType.FullName=="UnityEngine.Time" && (mi.Name=="get_unscaledTime" || mi.Name=="get_unscaledDeltaTime"))) return 9;
  }
  Console.WriteLine("Verified "+clockMethods.Length+" patched animation methods and continuous timing across repeated holds.");
  foreach(var m in methods) {
    bool ok=Harmony.GetPatchInfo(m).Owners.Contains(id);
    Console.WriteLine("INSTALLED "+m.DeclaringType+"."+m.Name+" "+ok);
    if(!ok) return 3;
  }
  type.GetProperty("IsFrozen",BindingFlags.Static | BindingFlags.NonPublic)
      .GetSetMethod(true).Invoke(null,new object[]{true});
  foreach(var m in new[]{methods[0],methods[1],methods[4]}) {
    // An active fade would read Unity's native unscaled clock if the prefix let it run.
    object instance=FormatterServices.GetUninitializedObject(m.DeclaringType);
    var flag=m.DeclaringType.GetField("_fading",flags);
    if(flag!=null) flag.SetValue(instance,true);
    m.Invoke(instance,null);
    Console.WriteLine("FROZEN CALL RETURNED "+m.DeclaringType+"."+m.Name+" True");
  }
  ((Harmony)type.GetField("harmony",flags).GetValue(pause)).UnpatchSelf();
  foreach(var m in methods) {
    var info=Harmony.GetPatchInfo(m);
    bool ok=info==null || !info.Owners.Contains(id);
    Console.WriteLine("REMOVED "+m.DeclaringType+"."+m.Name+" "+ok);
    if(!ok) return 4;
  }
  return 0;
 }
}
'''

def mono_host(probe, mod_path):
    os.environ["MONO_PATH"] = os.pathsep.join(map(str, (MANAGED, LOADER, LOADER / "lib")))
    lib = c.CDLL(str(MONO / "EmbedRuntime/mono-2.0-bdwgc.dll"))
    ptr, string = c.c_void_p, c.c_char_p

    def bind(name, result, *args):
        method = getattr(lib, name)
        method.argtypes, method.restype = args, result
        return method

    bind("mono_set_dirs", None, string, string)(bytes(str(MANAGED), "utf8"), bytes(str(MONO / "etc"), "utf8"))
    bind("mono_set_assemblies_path", None, string)(os.environ["MONO_PATH"].encode())
    domain = bind("mono_jit_init_version", ptr, string, string)(b"offline", b"v4.0.30319")
    if not domain:
        raise RuntimeError("Mono domain creation failed")
    args = [probe, MANAGED / "Assembly-CSharp.dll", mod_path, ROOT / "input.exe"]
    argv = (string * len(args))(*(str(arg).encode() for arg in args))
    assembly = bind("mono_domain_assembly_open", ptr, ptr, string)(domain, argv[0])
    if not assembly:
        raise RuntimeError("Probe load failed")
    return bind("mono_jit_exec", c.c_int, ptr, ptr, c.c_int, c.POINTER(string))(domain, assembly, len(args), argv)


if __name__ == "__main__":
    if len(sys.argv) == 4 and sys.argv[1] == "--host":
        sys.exit(mono_host(Path(sys.argv[2]), Path(sys.argv[3])))
    mod_dir = LOADER / "Mods/Local.CameraInput"
    dll = (Path(sys.argv[1]).resolve() if len(sys.argv)==2 else
           mod_dir / json.loads((mod_dir / "manifest.json").read_text(encoding="utf-8-sig"))["filename"])
    with tempfile.TemporaryDirectory(prefix="ow-harmony-") as tmp:
        folder = Path(tmp)
        (folder / "Probe.cs").write_text(PROBE, encoding="utf8")
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        refs = [LOADER / "0Harmony.dll", MANAGED / "UnityEngine.CoreModule.dll", MANAGED / "UnityEngine.PhysicsModule.dll",
                MANAGED / "netstandard.dll"]
        subprocess.run([compiler, "/nologo", *["/r:" + str(ref) for ref in refs], "/out:Probe.exe",
                        "Probe.cs", str(ROOT / "test-fixtures/VerifyIslandSeparation.cs")], cwd=folder, check=True)
        subprocess.run([sys.executable, __file__, "--host", str(folder / "Probe.exe"), str(dll)], cwd=folder, check=True)
