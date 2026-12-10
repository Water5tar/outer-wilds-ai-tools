using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using HarmonyLib;
using OWML.ModHelper;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;
using UnityEngine.UI;

namespace LocalOuterWildsControl
{
    public sealed class CameraInput : ModBehaviour
    {
        public override void Configure(OWML.Common.IModConfig config)
        {
            LocalFlight.EnableApproachMppi=config.Settings.ContainsKey("enableApproachMppi") &&
                config.GetSettingsValue<bool>("enableApproachMppi");
        }
        private Harmony menuHarmony;
        private const string CameraMap = "Local\\CodexOuterWildsCamera";
        private const string FeedbackMap = "Local\\CodexOuterWildsFeedback";
        private const string PromptMap = "Local\\CodexOuterWildsVisiblePrompts";
        private MemoryMappedFile camera, feedback, prompt;
        private MemoryMappedViewAccessor cameraView, feedbackView, promptView;
        private long command, began, stateSequence, textSequence;
        private float duration, dx, dy, lastFraction;
        private bool active;
        private string previousText = "";
        private static readonly PromptPosition[] promptPositions = {
            PromptPosition.UpperRight, PromptPosition.Center, PromptPosition.LowerLeft,
            PromptPosition.UpperLeft, PromptPosition.BottomCenter, PromptPosition.BoostMeter
        };
        private readonly List<ScreenPromptElement> promptElements = new List<ScreenPromptElement>();
        private readonly List<Text> textComponents = new List<Text>();
        private readonly List<string> visible = new List<string>();

        private static CameraInput owner;
        // A private state format identifies our queued mouse-delta events until onEvent
        // restores the real device format. The generation invalidates events across holds.
        private const int FormatPrefix = 0x4F570000;
        // Optional extension to the existing 64-byte mailbox; legacy aim uses bytes 0..39.
        private const int GuardedMove = 0x4F574D31;
        private long moveTotals;
        private int generation, guardUntil;
        private bool hadFocus, hadLock;
        private bool recordingStep;
        private float rawMousePeak, commandMousePeak;
        private bool HasControl { get { return hadFocus && hadLock; } }
        private double discardRawBefore;
        private readonly HashSet<AxisSmoothingBuffer> smoothBuffers = new HashSet<AxisSmoothingBuffer>();

        private void ArmGuard()
        {
            guardUntil = Time.frameCount + 4;
            discardRawBefore = InputState.currentTime;
            generation = (generation + 1) & 0xffff;
            smoothBuffers.Clear();
            if (cameraView != null)
            {
                moveTotals = cameraView.ReadInt64(48);
                PublishMoveRoute(Time.frameCount);
            }
            BaseInputManager.MouseDelta = Vector2.zero;
            var mouse = Mouse.current;
            if (mouse != null && mouse.added) InputState.Change(mouse.delta, Vector2.zero);
        }

        internal void ResetCaptureInput()
        {
            active = false;
            duration = dx = dy = lastFraction = 0f;
            began = 0;
            // Ignore a command published before the boundary, including an in-flight
            // odd seqlock sequence whose next even sequence is its commit.
            if (cameraView != null)
            {
                long seq = cameraView.ReadInt64(0);
                command = seq + (seq & 1);
            }
            ArmGuard();
        }

        internal void SetRecordingStep(bool enabled)
        {
            if (enabled)
            {
                if (!recordingStep) rawMousePeak = commandMousePeak = 0f;
            }
            else if (cameraView != null)
            {
                // Publish both values before CapturePause acknowledges the frozen frame.
                cameraView.Write(56, recordingStep ? rawMousePeak : -1f);
                cameraView.Write(60, recordingStep ? commandMousePeak : -1f);
            }
            recordingStep = enabled;
        }

        private bool GuardRelativeMouse(int frame)
        {
            return CapturePause.IsFrozen || frame <= guardUntil || (recordingStep && hadLock);
        }

        private void PublishMoveRoute(int frame)
        {
            cameraView.Write(40, HasControl && GuardRelativeMouse(frame) ? GuardedMove : 0);
        }

        private void ReadGuardedMove()
        {
            long total = cameraView.ReadInt64(48);
            if (total == moveTotals) return;
            int x = unchecked((int)total - (int)moveTotals);
            int y = unchecked((int)(total >> 32) - (int)(moveTotals >> 32));
            moveTotals = total;
            if (HasControl && !CapturePause.IsFrozen)
                QueueMouseDelta(new Vector2(x, -(float)y));
        }

        private void ObserveControl(bool focused)
        {
            bool locked = Cursor.lockState == CursorLockMode.Locked;
            if (focused == hadFocus && locked == hadLock) return;
            hadFocus = focused;
            hadLock = locked;
            if (!HasControl) active = false;
            ArmGuard();
        }

        private void OnApplicationFocus(bool focus)
        {
            if (owner == this) ObserveControl(focus);
        }

        private static void BeforeMouseSample()
        {
            if (owner != null) owner.ObserveControl(Application.isFocused);
        }

        private static void BeforeSmooth(AxisSmoothingBuffer __instance, float[] ____buffer)
        {
            if (owner != null && ____buffer != null && owner.smoothBuffers.Add(__instance))
                Array.Clear(____buffer, 0, ____buffer.Length);
        }

        internal static unsafe void QueueMouseDelta(Vector2 value)
        {
            var mouse = Mouse.current;
            if (owner == null || mouse == null || !mouse.added || CapturePause.IsFrozen) return;
            owner.ObserveControl(Application.isFocused);
            if (!owner.HasControl) return;
            InputEventPtr evt;
            using (DeltaStateEvent.From(mouse.delta, out evt))
            {
                mouse.delta.WriteValueIntoEvent(value, evt);
                DeltaStateEvent.From(evt)->stateFormat = (FourCC)(FormatPrefix | owner.generation);
                InputSystem.QueueEvent(evt);
            }
        }

        private unsafe void FilterMouse(InputEventPtr evt, InputDevice device)
        {
            var mouse = device as Mouse;
            if (mouse == null || (!evt.IsA<StateEvent>() && !evt.IsA<DeltaStateEvent>())) return;
            ObserveControl(Application.isFocused);
            DeltaStateEvent* delta = evt.IsA<DeltaStateEvent>() ? DeltaStateEvent.From(evt) : null;
            if (delta != null && ((int)delta->stateFormat >> 16) == (FormatPrefix >> 16))
            {
                if (CapturePause.IsFrozen || !HasControl || (int)delta->stateFormat != (FormatPrefix | generation))
                    evt.handled = true;
                else
                {
                    delta->stateFormat = mouse.stateBlock.format;
                    if (recordingStep)
                        commandMousePeak = Mathf.Max(commandMousePeak, mouse.delta.ReadValueFromEvent(evt).magnitude);
                }
                return;
            }
            if (GuardRelativeMouse(Time.frameCount) || !hadFocus || evt.time < discardRawBefore)
            {
                if (recordingStep && HasControl)
                    rawMousePeak = Mathf.Max(rawMousePeak, mouse.delta.ReadValueFromEvent(evt).magnitude);
                // Keep buttons, position, wheel and other controls in the same native packet.
                mouse.delta.x.WriteValueIntoEvent(0f, evt);
                mouse.delta.y.WriteValueIntoEvent(0f, evt);
            }
        }

        private void Awake()
        {
            menuHarmony = new Harmony("local.codex.outerwilds.resumeloop1");
            var prefix = new HarmonyMethod(typeof(CameraInput), "BeforeMainMenuLoopCheck");
            var finalizer = new HarmonyMethod(typeof(CameraInput), "AfterMainMenuLoopCheck");
            foreach (var name in new[] { "SetUpMainMenu", "SelectDefaultMainMenuSelection" })
            {
                var method = AccessTools.DeclaredMethod(typeof(TitleScreenManager), name, Type.EmptyTypes);
                menuHarmony.Patch(method, prefix: prefix, finalizer: finalizer);
            }
        }

        private static void BeforeMainMenuLoopCheck(IProfileManager ____profileManager, out GameSave __state)
        {
            __state = null;
            if (____profileManager == null) return;
            var save = ____profileManager.currentProfileGameSave;
            if (save != null && save.loopCount == 1 && save.GetPersistentCondition("LAUNCH_CODES_GIVEN"))
            {
                save.loopCount = 2;
                __state = save;
            }
        }

        private static void AfterMainMenuLoopCheck(GameSave __state)
        {
            if (__state != null) __state.loopCount = 1;
        }

        private void Start()
        {
            camera = MemoryMappedFile.CreateOrOpen(CameraMap, 64);
            feedback = MemoryMappedFile.CreateOrOpen(FeedbackMap, 64);
            prompt = MemoryMappedFile.CreateOrOpen(PromptMap, 4096);
            cameraView = camera.CreateViewAccessor();
            SetRecordingStep(false);
            feedbackView = feedback.CreateViewAccessor();
            promptView = prompt.CreateViewAccessor();
            command = cameraView.ReadInt64(0);
            owner = this;
            hadFocus = Application.isFocused;
            hadLock = Cursor.lockState == CursorLockMode.Locked;
            ArmGuard();
            InputSystem.onEvent += FilterMouse;
            InputSystem.onBeforeUpdate += Inject;
            StartCoroutine(ReadVisiblePrompts());
            var navigation = gameObject.AddComponent<PointNavigation>();
            navigation.Initialize(this);
            gameObject.AddComponent<NearbyInteractions>().Initialize(navigation);
            gameObject.AddComponent<VisitedSpace>();
            gameObject.AddComponent<TerrainMap>();
            gameObject.AddComponent<SignalscopeAssist>();
            var known=gameObject.AddComponent<KnownBodies>();
            known.Initialize();
            gameObject.AddComponent<LocalFlight>().Initialize(known);
            gameObject.AddComponent<CapturePause>();
            gameObject.AddComponent<IslandSeparation>();
            gameObject.AddComponent<MasterAudioCapture>();
            ModHelper.Console.WriteLine("Codex camera and player feedback ready.");
        }

        private void OnDestroy()
        {
            if (menuHarmony != null)
            {
                menuHarmony.UnpatchSelf();
                menuHarmony = null;
            }
            InputSystem.onEvent -= FilterMouse;
            InputSystem.onBeforeUpdate -= Inject;
            if (owner == this) owner = null;
            if (cameraView != null) { cameraView.Write(40, 0); cameraView.Dispose(); cameraView = null; }
            if (feedbackView != null) feedbackView.Dispose();
            if (promptView != null) promptView.Dispose();
            if (camera != null) camera.Dispose();
            if (feedback != null) feedback.Dispose();
            if (prompt != null) prompt.Dispose();
        }

        private void Inject()
        {
            ObserveControl(Application.isFocused);
            PublishMoveRoute(Time.frameCount);
            ReadGuardedMove();
            if (GuardRelativeMouse(Time.frameCount) || !hadFocus)
                discardRawBefore = InputState.currentTime;
            if (CapturePause.IsFrozen) return;
            long current = cameraView.ReadInt64(0);
            if (current != command && (current & 1) == 0)
            {
                float millis = cameraView.ReadSingle(8);
                float x = cameraView.ReadSingle(12);
                float y = cameraView.ReadSingle(16);
                if (current == cameraView.ReadInt64(0))
                {
                    command = current;
                    began = Stopwatch.GetTimestamp();
                    duration = millis / 1000f;
                    dx = x;
                    dy = y;
                    lastFraction = 0;
                    active = millis >= 70 && millis <= 10000 && Mathf.Abs(x) <= 5000 && Mathf.Abs(y) <= 5000;
                    cameraView.Write(24, command);
                }
            }

            if (!active) return;
            if (!Application.isFocused || Cursor.lockState != CursorLockMode.Locked || Mouse.current == null)
            {
                active = false;
                return;
            }

            float elapsed = (float)((Stopwatch.GetTimestamp() - began)/(double)Stopwatch.Frequency);
            float t = Mathf.Clamp01(elapsed/duration);
            float fraction = t*t*t*(t*(6f*t-15f)+10f);
            float step = fraction-lastFraction;
            if (step > 0)
                QueueMouseDelta(new Vector2(dx*step, -dy*step));
            lastFraction = fraction;
            if (t >= 1)
            {
                active = false;
                cameraView.Write(32, command);
            }
        }

        private void LateUpdate()
        {
            var player = Locator.GetPlayerController();
            bool grounded = player != null && player.IsGrounded();
            bool canMove = player != null && Application.isFocused
                && Cursor.lockState == CursorLockMode.Locked && Time.timeScale > 0;
            Vector3 motion = grounded && canMove ? player.GetRelativeGroundVelocity() : Vector3.zero;
            feedbackView.Write(0, ++stateSequence);
            feedbackView.Write(8, Time.frameCount);
            feedbackView.Write(12, canMove ? 1 : 0);
            feedbackView.Write(16, grounded ? 1 : 0);
            feedbackView.Write(20, Mathf.Sqrt(motion.x*motion.x + motion.z*motion.z));
            feedbackView.Write(24, WalkingGround.EdgeStops);
            feedbackView.Write(0, ++stateSequence);
        }

        internal bool JumpPromptVisible() { return previousText.Contains("跳跃") || previousText.IndexOf("Jump", StringComparison.OrdinalIgnoreCase)>=0; }
        internal bool TalkPromptVisible() { return previousText.StartsWith("通话对象", StringComparison.Ordinal) || previousText.IndexOf("Talk to", StringComparison.OrdinalIgnoreCase)>=0 || previousText.Contains("\n通话对象"); }

        private IEnumerator ReadVisiblePrompts()
        {
            var rendered = new WaitForEndOfFrame();
            float next = 0;
            while (true)
            {
                yield return rendered;
                if (Time.unscaledTime < next) continue;
                next = Time.unscaledTime + 0.075f;
                // Read only previously laid-out text on active, displayed prompt UI elements.
                visible.Clear();
                var manager = Locator.GetPromptManager();
                if (manager != null)
                {
                    foreach (var position in promptPositions)
                    {
                        var list = manager.GetScreenPromptList(position);
                        if (list == null) continue;
                        list.GetComponentsInChildren<ScreenPromptElement>(false, promptElements);
                        foreach (var element in promptElements)
                        {
                            if (!element.isActiveAndEnabled || !element.IsDisplayed()) continue;
                            element.GetComponentsInChildren<Text>(false, textComponents);
                            foreach (Text text in textComponents)
                            {
                                if (!text.isActiveAndEnabled || text.canvas == null || !text.canvas.isActiveAndEnabled ||
                                    text.canvasRenderer.cull || text.canvasRenderer.GetInheritedAlpha() < 0.25f ||
                                    text.color.a < 0.25f) continue;
                                if (text.canvas.renderMode == RenderMode.WorldSpace) continue;
                                string value = text.text.Trim();
                                if (value.Length==0 || value.Length>96) continue;
                                if (text.cachedTextGenerator.characterCountVisible < value.Length) continue;
                                if (!visible.Contains(value)) visible.Add(value);
                            }
                        }
                    }
                }
                visible.Sort(StringComparer.Ordinal);
                string combined = string.Join("\n", visible.ToArray());
                if (combined == previousText) continue;
                byte[] bytes = Encoding.UTF8.GetBytes(combined);
                if (bytes.Length > 4080) continue;
                promptView.Write(0, ++textSequence);
                promptView.Write(8, bytes.Length);
                promptView.WriteArray(16, bytes, 0, bytes.Length);
                promptView.Write(0, ++textSequence);
                previousText = combined;
            }
        }
    }
}




