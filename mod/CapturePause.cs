using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using HarmonyLib;
using System.IO.MemoryMappedFiles;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class CapturePause : MonoBehaviour
    {
        private readonly List<AudioSource> bypasses=new List<AudioSource>();
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor state;
        private MemoryMappedFile stepStartMap;
        private MemoryMappedViewAccessor stepStart;
        internal static bool IsFrozen { get; private set; }
        private bool frameReady, ownsTimeScale, priorAudioPause;
        private bool checkpointLocked;
        private string checkpointDirectory;
        private float priorTimeScale, priorGameTimeScale;
        private long handled;
        private Texture2D heldFrame;
        private const int RecordingFreezeProtocol = 16;
        private SurvivalControl survival;
        private readonly ObservationWatch observation = new ObservationWatch();
        private bool observing, presentation;
        private long blockedAt, blockedMs;
        private TransitionProof transition;
        private static CapturePause recorder;

        private void WatchGate()
        {
            if (stepDeadline==0 || IsFrozen) return;
            long stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!CanFreezeRecording(Stopwatch.GetTimestamp()))
            {
                if (blockedAt==0) blockedAt=stamp;
            }
            else if (blockedAt!=0)
            {
                blockedMs+=Math.Max(0,stamp-blockedAt);
                blockedAt=0;
            }
        }

        private void Mark(int kind)
        {
            if (stepDeadline!=0 && !IsFrozen && transition!=null) transition.Mark(kind);
        }

        private void PresentationStarted()
        {
            presentation=true;
            Mark(1);
            WatchGate();
        }

        private static void PictureChanged()
        {
            if (recorder!=null) recorder.Mark(2);
        }
        private bool observationUnavailable;
        private long stepDeadline, nextPlainCheck, recordingStopMs;
        private bool timedStop;
        private bool plainStride, dropStep;
        internal static bool AllowDrop
        {
            get { return recorder != null && recorder.dropStep && recorder.stepDeadline != 0 && !IsFrozen; }
        }
        private int initialEdgeStops, initialSupportChanges;
        private bool loadingScene, waitingForReloadWake, openingEyes;
        private long safeAfter;

        private void SceneLoadStarted(OWScene from, OWScene to)
        {
            dropStep = false;
            survival.Reset();
            loadingScene = true;
            waitingForReloadWake = from == OWScene.SolarSystem && to == OWScene.SolarSystem;
            openingEyes = false;
            if (!presentation) Mark(5);
            WatchGate();
        }

        private void SceneLoaded(OWScene from, OWScene to)
        {
            Mark(4);
            presentation = false;
            loadingScene = false;
            safeAfter = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
        }

        private void WakingUp()
        {
            waitingForReloadWake = false;
            openingEyes = true;
            Mark(3);
            WatchGate();
        }

        private void FinishedOpeningEyes()
        {
            Mark(4);
            openingEyes = false;
            safeAfter = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
        }

        private bool CanFreezeRecording(long now)
        {
            return !presentation && !loadingScene && !waitingForReloadWake && !openingEyes && now >= safeAfter;
        }

        private const string HarmonyId = "local.outerwilds.capturepause";
        private Harmony harmony;
        private CameraInput cameraInput;
        private float freezeStartUnscaled;
        private FieldInfo sourceStart, sourceEnd, sourceFading, sourceEnded;
        private FieldInfo parameterStart, parameterFading, mixerParameters;
        private readonly HashSet<string> warnings = new HashSet<string>();
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private void Warn(string target, Exception error = null)
        {
            if (warnings.Add(target))
                UnityEngine.Debug.LogWarning("CapturePause: " + target + (error == null ? " unavailable" : ": " + error.Message));
        }

        private FieldInfo Field(Type owner, string name, Type expected)
        {
            try
            {
                FieldInfo field = owner.GetField(name, Members);
                if (field != null && field.FieldType == expected) return field;
                Warn(owner.Name + "." + name);
            }
            catch (Exception error) { Warn(owner.Name + "." + name, error); }
            return null;
        }

        private void Prefix(Type owner, string method, Type[] args, Type patchOwner, string prefix)
        {
            try
            {
                var original = owner.GetMethod(method, Members, null, args, null);
                var patch = patchOwner.GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic);
                if (original == null || patch == null) { Warn(owner.Name + "." + method); return; }
                harmony.Patch(original, prefix: new HarmonyMethod(patch));
            }
            catch (Exception error) { Warn(owner.Name + "." + method, error); }
        }

        private static bool AllowCaptureUpdate() { return !IsFrozen; }

        private void InstallPatches()
        {
            harmony = new Harmony(HarmonyId);
            ShipLogRecordingClock.Install(harmony);
            Prefix(typeof(Flashback), "SetFlashbackImage", new[] {typeof(int)}, typeof(CapturePause), "PictureChanged");
            sourceStart = Field(typeof(OWAudioSource), "_initFadeTime", typeof(float));
            sourceEnd = Field(typeof(OWAudioSource), "_fadeOutTime", typeof(float));
            sourceFading = Field(typeof(OWAudioSource), "_isLocalFading", typeof(bool));
            sourceEnded = Field(typeof(OWAudioSource), "_hasFadedOut", typeof(bool));
            parameterStart = Field(typeof(AudioParameter), "_startTime", typeof(float));
            parameterFading = Field(typeof(AudioParameter), "_fading", typeof(bool));
            mixerParameters = Field(typeof(OWAudioMixer), "_parameterList", typeof(List<AudioParameter>));
            Prefix(typeof(ShipLogController), "Update", Type.EmptyTypes, typeof(CapturePause), "AllowCaptureUpdate");
            Prefix(typeof(OWAudioSource), "UpdateLocalFade", Type.EmptyTypes, typeof(CapturePause), "AllowCaptureUpdate");
            Prefix(typeof(AudioParameter), "Update", Type.EmptyTypes, typeof(CapturePause), "AllowCaptureUpdate");
            Prefix(typeof(BaseInputManager), "UpdateMouse", Type.EmptyTypes, typeof(CameraInput), "BeforeMouseSample");
            if (Field(typeof(AxisSmoothingBuffer), "_buffer", typeof(float[])) != null)
                Prefix(typeof(AxisSmoothingBuffer), "Update", new[] { typeof(float) }, typeof(CameraInput), "BeforeSmooth");
        }

        private void Shift(object instance, FieldInfo clock, FieldInfo activeFlag, float delta)
        {
            if (instance == null || clock == null || activeFlag == null) return;
            try
            {
                if (!(bool)activeFlag.GetValue(instance)) return;
                float start = (float)clock.GetValue(instance);
                // A fade requested during the hold starts at release, never in the future.
                clock.SetValue(instance, Math.Min(start, freezeStartUnscaled) + delta);
            }
            catch (Exception error) { Warn(clock.Name, error); }
        }

        private void RestoreFadeClocks(float delta)
        {
            try
            {
                foreach (var source in FindObjectsOfType<OWAudioSource>())
                {
                    if (source == null) continue;
                    Shift(source, sourceStart, sourceFading, delta);
                    Shift(source, sourceEnd, sourceEnded, delta);
                }
            }
            catch (Exception error) { Warn("source enumeration", error); }
            if (mixerParameters == null) return;
            try
            {
                var shifted = new HashSet<AudioParameter>();
                foreach (var mixer in FindObjectsOfType<OWAudioMixer>())
                {
                    if (mixer == null) continue;
                    var parameters = mixerParameters.GetValue(mixer) as List<AudioParameter>;
                    if (parameters == null) continue;
                    foreach (var parameter in parameters)
                        if (parameter != null && shifted.Add(parameter))
                            Shift(parameter, parameterStart, parameterFading, delta);
                }
            }
            catch (Exception error) { Warn("mixer enumeration", error); }
        }

        private void Awake()
        {
            cameraInput = GetComponent<CameraInput>();
            recorder=this;
            transition=new TransitionProof();
            InstallPatches();
            survival = new SurvivalControl(harmony);
            map=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsCapturePause",64);
            state=map.CreateViewAccessor();
            stepStartMap=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsStepStart",32);
            stepStart=stepStartMap.CreateViewAccessor();
            handled=state.ReadInt64(0);
            LoadManager.OnStartSceneLoad += SceneLoadStarted;
            LoadManager.OnCompleteSceneLoad += SceneLoaded;
            GlobalMessenger.AddListener("FlashbackStart", PresentationStarted);
            GlobalMessenger.AddListener("WakeUp", WakingUp);
            GlobalMessenger.AddListener("FinishOpenEyes", FinishedOpeningEyes);
            state.Write(12,RecordingFreezeProtocol);
            using (var process=Process.GetCurrentProcess()) state.Write(56,process.Id);
            checkpointDirectory=Path.GetDirectoryName(typeof(CapturePause).Assembly.Location);
        }

        private void SampleObservation(long now)
        {
            if (!CanFreezeRecording(now)) { observation.Reset(); return; }
            if (observationUnavailable) return;
            try { observation.Sample(observing); }
            catch (Exception error)
            {
                // A missing sensor must never block a recording freeze or its acknowledgement.
                observation.Reset();
                observationUnavailable = true;
                Warn("recording observation", error);
            }
        }

        private void FixedUpdate()
        {
            // Latch the first hazard here. Native character turning still divides by
            // timeScale later in this physics tick. Commit the freeze in LateUpdate.
            if (stepDeadline != 0 && !IsFrozen && CanFreezeRecording(Stopwatch.GetTimestamp()))
                survival.Sample();
        }

        private void HoldForSurvival()
        {
            timedStop = true;
            Freeze(true);
            state.Write(52, 2);
            StartCoroutine(HoldDisplay(handled, false));
        }

        private void LateUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            if (stepDeadline != 0 && !IsFrozen)
            {
                WatchGate();
                bool ready = CanFreezeRecording(now);
                if (ready)
                {
                    if (OWInput.IsInputMode(InputMode.Character))
                        WalkingGround.SampleSupport(Locator.GetPlayerController());
                    survival.Sample();
                }
                SampleObservation(now);
                if (ready && survival.Stopped) HoldForSurvival();
            }
            if (stepDeadline != 0 && !IsFrozen && CanFreezeRecording(now))
            {
                if (plainStride && now >= nextPlainCheck)
                {
                    plainStride = WalkingGround.OnOpenPlain();
                    nextPlainCheck = now + Stopwatch.Frequency / 12;
                }
                if (WalkingGround.EdgeStops!=initialEdgeStops && WalkingGround.LiftRequested())
                    initialEdgeStops=WalkingGround.EdgeStops;
                if (WalkingGround.EdgeStops != initialEdgeStops || (!plainStride && now >= stepDeadline))
                {
                    timedStop = true;
                    Freeze(true);
                    StartCoroutine(HoldDisplay(handled, false));
                }
            }
            long id=state.ReadInt64(0);
            if ((id&1)!=0 || id==handled) return;
            int action=state.ReadInt32(8);
            if (id!=state.ReadInt64(0)) return;
            handled=id;
            if (action == 5 && IsFrozen && timedStop && !frameReady)
            {
                StartCoroutine(HoldDisplay(id, false));
                return;
            }
            // Only automatic recording stops may be deferred. Reply on each poll so
            // an explicit freeze or quota checkpoint can take priority.
            if (action==5 && !IsFrozen && !CanFreezeRecording(Stopwatch.GetTimestamp()))
            {
                Report(id);
                return;
            }
            if (action==3) checkpointLocked=true;
            if (IsFrozen && (action==1 || action==3)) PointNavigation.FreezeLeap(false);
            if ((action==1 || action==3 || action==5) && !IsFrozen)
            {
                Freeze(action==5);
                StartCoroutine(HoldDisplay(id,action==3));
                return;
            }
            if (action==3) ExportCheckpointFrame(id);
            if (action==4 || action==8) checkpointLocked=false;
            if (action==10 && (!IsFrozen || checkpointLocked || !PointNavigation.ResumeHeldLeap()))
            {
                Report(id);
                return;
            }
            if ((action==2 || action==4 || action==6 || action==7 || action==9 || action==10 || action==11 || action==13) && !checkpointLocked)
            {
                dropStep = action == 11;
                bool recording = action == 6 || action == 7 || action == 9 || action == 10 || dropStep;
                if (action!=10 && IsFrozen) PointNavigation.FreezeLeap(false);
                // A timed recorder action owns the camera until its external clock freezes it.
                if (cameraInput != null) cameraInput.SetRecordingStep(recording || action==13);
                if (IsFrozen) Resume();
                if (recording)
                {
                    initialSupportChanges=WalkingGround.SupportChanges;
                    transition.Begin();
                    blockedAt=blockedMs=0;
                    observing = action == 9;
                    observationUnavailable = false;
                    observation.BeginStep();
                    // Reserve time for a render frame and the audio mixer buffer.
                    stepDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5 / 4;
                    if (presentation) Mark(1);
                    if (openingEyes) Mark(3);
                    WatchGate();
                    initialEdgeStops = WalkingGround.EdgeStops;
                    plainStride = action == 7 && WalkingGround.OnOpenPlain();
                    nextPlainCheck = 0;
                    survival.Begin(id, action == 7, CanFreezeRecording(now));
                    if (survival.ManualBudget > 1.1f)
                        stepDeadline = now + (long)(Stopwatch.Frequency * Math.Min(2.25, survival.ManualBudget + .75));
                    SampleObservation(now);
                }
                else { observation.Reset(); observationUnavailable = false; }
            }
            Report(id);
        }

        private IEnumerator HoldDisplay(long id,bool export)
        {
            yield return new WaitForEndOfFrame();
            if (IsFrozen && (handled==id || timedStop))
            {
                if (heldFrame==null || heldFrame.width!=Screen.width || heldFrame.height!=Screen.height)
                {
                    if (heldFrame!=null) Destroy(heldFrame);
                    heldFrame=new Texture2D(Screen.width,Screen.height,TextureFormat.RGB24,false,false);
                }
                heldFrame.ReadPixels(new Rect(0,0,Screen.width,Screen.height),0,0,false);
                heldFrame.Apply(false);
                frameReady=true;
                if (export) ExportCheckpointFrame(id);
            }
            if (handled==id) Report(id);
        }

        private void ExportCheckpointFrame(long id)
        {
            if (!frameReady || heldFrame==null) return;
            try
            {
                string path=Path.Combine(checkpointDirectory,"checkpoint-"+id+".png");
                File.WriteAllBytes(path+".tmp",heldFrame.EncodeToPNG());
                File.Move(path+".tmp",path);
            }
            catch (Exception error) { UnityEngine.Debug.LogWarning("Checkpoint image: "+error.Message); }
        }

        private void OnGUI()
        {
            if (!frameReady || Event.current.type!=EventType.Repaint) return;
            int depth=GUI.depth;
            Color color=GUI.color;
            GUI.depth=int.MinValue;
            GUI.color=Color.white;
            GUI.DrawTexture(new Rect(0,0,Screen.width,Screen.height),heldFrame,ScaleMode.StretchToFill,false);
            GUI.color=color;
            GUI.depth=depth;
        }

        private void Report(long id)
        {
            int op = state.ReadInt32(8);
            long wall = IsFrozen && op==5 ? recordingStopMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double dsp = AudioSettings.dspTime;
            if (!IsFrozen && !AudioListener.pause && Time.timeScale > 0f &&
                (op==6 || op==7 || op==9 || op==10 || op==11))
            {
                // An automatic hold may replace the main acknowledgement before the client polls it.
                stepStart.Write(0,0L);
                stepStart.Write(8,wall);
                stepStart.Write(16,dsp);
                stepStart.Write(24,Time.time);
                stepStart.Write(28,Time.timeScale);
                stepStart.Write(0,id);
            }
            state.Write(24,wall);
            state.Write(32,Time.timeScale);
            state.Write(36,AudioListener.pause?1:0);
            state.Write(40,dsp);
            state.Write(48,Time.time);
            int evidence = observationUnavailable ? 32 : observation.StepEvidence;
            int walkStop = WalkingGround.EdgeStops==initialEdgeStops ? 0 : WalkingGround.StopReason;
            state.Write(52,IsFrozen ? ((timedStop ? 2 : 1) | (evidence << 2) | (walkStop << 8) | (WalkingGround.SupportChanges!=initialSupportChanges ? 1024 : 0)) : 0);
            if (op == 12 || (IsFrozen && op == 5)) survival.Publish(id, op == 12);
            if (IsFrozen && op==5) transition.Publish(id,blockedMs);
            state.Write(60,checkpointLocked?1:0);
            state.Write(16,id);
        }

        private void Freeze(bool recording=false)
        {
            survival.End();
            recordingStopMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (blockedAt!=0) { blockedMs+=Math.Max(0,recordingStopMs-blockedAt); blockedAt=0; }
            if (presentation || openingEyes) Mark(4);
            PointNavigation.FreezeLeap(recording);
            dropStep = false;
            stepDeadline = 0;
            freezeStartUnscaled = Time.unscaledTime;
            ShipLogRecordingClock.Instance.Hold(freezeStartUnscaled);
            IsFrozen = true;
            if (cameraInput != null)
            {
                cameraInput.SetRecordingStep(false);
                cameraInput.ResetCaptureInput();
            }
            priorTimeScale=Time.timeScale;
            priorGameTimeScale=OWTime.GetTimeScale();
            ownsTimeScale=!OWTime.IsPaused() && priorTimeScale>0f;
            priorAudioPause=AudioListener.pause;
            AudioListener.pause=true;
            MasterAudioCapture.Paused = true;
            try
            {
                foreach (AudioSource source in FindObjectsOfType<AudioSource>())
                {
                    if (source == null || !source.ignoreListenerPause) continue;
                    bypasses.Add(source);
                    source.ignoreListenerPause = false;
                }
            }
            catch (Exception error) { Warn("listener bypass enumeration", error); }
            // Menu pause broadcasts audio changes that fade music and ambience back in.
            if (ownsTimeScale) Time.timeScale=0f;
        }

        private void Resume()
        {
            timedStop = false;
            float frozenDelta = Time.unscaledTime - freezeStartUnscaled;
            ShipLogRecordingClock.Instance.Release(Time.unscaledTime, Time.frameCount);
            RestoreFadeClocks(frozenDelta);
            if (cameraInput != null) cameraInput.ResetCaptureInput();
            if (ownsTimeScale && !OWTime.IsPaused())
            {
                float gameScale=OWTime.GetTimeScale();
                Time.timeScale=gameScale==priorGameTimeScale?priorTimeScale:gameScale;
            }
            foreach (AudioSource source in bypasses)
            {
                if (source == null) continue;
                try { source.ignoreListenerPause = true; }
                catch (Exception error) { Warn("listener bypass restore", error); }
            }
            bypasses.Clear();
            MasterAudioCapture.Paused = priorAudioPause;
            AudioListener.pause=priorAudioPause;
            frameReady=false;
            IsFrozen=false;
        }

        private void OnDestroy()
        {
            if (cameraInput != null) cameraInput.SetRecordingStep(false);
            LoadManager.OnStartSceneLoad -= SceneLoadStarted;
            LoadManager.OnCompleteSceneLoad -= SceneLoaded;
            GlobalMessenger.RemoveListener("FlashbackStart", PresentationStarted);
            if (recorder==this) recorder=null;
            if (transition!=null) transition.Dispose();
            if (survival!=null) survival.Dispose();
            GlobalMessenger.RemoveListener("WakeUp", WakingUp);
            GlobalMessenger.RemoveListener("FinishOpenEyes", FinishedOpeningEyes);
            try { if (IsFrozen) Resume(); }
            finally
            {
                IsFrozen = false;
                if (harmony != null)
                    try { harmony.UnpatchSelf(); }
                    catch (Exception error) { Warn("unpatch", error); }
            }
            if (heldFrame!=null) Destroy(heldFrame);
            if (state!=null)
            {
                state.Write(12,0);
                state.Write(56,0);
                state.Dispose();
            }
            if (map!=null) map.Dispose();
            if (stepStart!=null) stepStart.Dispose();
            if (stepStartMap!=null) stepStartMap.Dispose();
        }
    }
}
