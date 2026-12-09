using System;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.UI;

namespace LocalOuterWildsControl
{
    internal sealed class SurvivalControl : IDisposable
    {
        private readonly MemoryMappedFile map;
        private readonly MemoryMappedViewAccessor page;
        private SurvivalMath safety = new SurvivalMath();
        private readonly RaycastHit[] hits = new RaycastHit[32];
        private static SurvivalControl active;
        private static NotificationData warning;
        private static int photos;
        private static float photoDistance;
        private static int photoProbe;
        private static readonly FieldInfo markerField = AccessTools.Field(typeof(HUDMarker), "_canvasMarker");
        private static readonly MethodInfo markerDistance = AccessTools.Method(typeof(CanvasMarker), "GetMarkerDistance");
        private OWRigidbody reference, player;
        private Vector3 velocity, acceleration, position, aim, initialVelocity;
        private float forwardSpeed, lateralSpeed, initialLateral;
        private bool hasReference, running, braking;
        private float start, budget, stopDistance, thrust, nextTime, previousSample;
        private int mode, expectedFrame;
        private string reason;
        private string notice;
        private const float SamplePeriod = .04f;
        private static readonly bool IceAssistEnabled = false;
        private OWRigidbody iceBody;
        private bool onGround, iceOverspeed, aligned;
        private Vector3 correction, iceContact;
        private bool keepJumpRise, holdingBrake, manualIceBeat;

        private Vector2 IceIntent(Vector2 stick, float forward)
        {
            if (stick.y >= -.05f) holdingBrake = false;
            else if (forward > .25f) holdingBrake = true;
            if (holdingBrake) stick.y = 0f;
            return iceOverspeed ? Vector2.zero : stick;
        }

        private void ClearIce()
        {
            iceBody = null;
            iceOverspeed = false;
            keepJumpRise = false;
            holdingBrake = false;
        }

        private bool HasIceControl()
        {
            return IceAssistEnabled && hasReference && reference != null && (reference == iceBody || manualIceBeat);
        }

        private bool IceActive()
        {
            return running && HasIceControl() &&
                !CapturePause.IsFrozen && reason == null && (mode == 0 || mode == 3 || mode == 4);
        }

        internal static Vector2 AssistedMove(Vector2 stick)
        {
            var c = active;
            if (c != null && c.IceActive())
            {
                var body = c.player;
                var v = body.transform.InverseTransformDirection(body.GetVelocity() -
                    c.reference.GetPointVelocity(body.GetWorldCenterOfMass()));
                var speed = new Vector2(v.x, v.z);
                stick = SurvivalMath.IceStick(c.IceIntent(stick, v.z), speed, c.onGround);
            }
            return stick;
        }

        internal SurvivalControl(Harmony harmony)
        {
            map = MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsSurvival", 4096);
            page = map.CreateViewAccessor();
            active = this;
            Patch(harmony, typeof(JetpackThrusterController), "GetRawInput", "JetInput");
            Patch(harmony, typeof(ProbeLauncherUI), "OnTakeSnapshot", "MonitorUpdated");
            Patch(harmony, typeof(NotificationManager), "PostNotification", "Notification");
        }

        private static void Patch(Harmony harmony, Type type, string name, string postfix)
        {
            harmony.Patch(AccessTools.DeclaredMethod(type, name),
                postfix: new HarmonyMethod(typeof(SurvivalControl), postfix));
        }

        private static void Notification(NotificationData __0)
        {
            if (__0 != null && __0.displayMessage == UITextLibrary.GetString(UITextType.NotificationGhostMatter))
                warning = __0;
        }

        private static void MonitorUpdated(RenderTexture __0, ProbeCamera __1, Image ____image,
                                           ProbeLauncher ____probeLauncher, float ____snapshotTime)
        {
            var probe = ____probeLauncher.GetActiveProbe();
            var body = Locator.GetPlayerBody();
            if (probe == null || body == null || !probe.IsLaunched() || __1 == null ||
                !__1.transform.IsChildOf(probe.transform) || ____snapshotTime != Time.time ||
                ____image == null || !____image.isActiveAndEnabled || ____image.canvas == null || !____image.canvas.isActiveAndEnabled ||
                __0 == null || ____image.material.GetTexture("_MainTex") != __0) return;
            ++photos;
            photoProbe = probe.GetInstanceID();
            photoDistance = Vector3.Distance(probe.transform.position, body.GetPosition());
        }

        private static void JetInput(ref Vector3 __result)
        {
            var c = active;
            if (c != null && c.IceActive() && !c.onGround && c.thrust > 0f)
            {
                var avatar = c.player.transform;
                var v = avatar.InverseTransformDirection(c.player.GetVelocity() -
                    c.reference.GetPointVelocity(c.player.GetWorldCenterOfMass()));
                var stick = Vector2.ClampMagnitude(c.IceIntent(new Vector2(__result.x, __result.z), v.z), 1f);
                var targetSpeed = new Vector3(stick.x * 2f, 0f, stick.y * 2f);
                var jets = SurvivalMath.Jets(v, targetSpeed, avatar.InverseTransformDirection(c.acceleration), c.thrust);
                if (__result.y > .01f) c.keepJumpRise = true;
                if (v.y <= .1f) c.keepJumpRise = false;
                if (Mathf.Abs(__result.y) > .01f || (c.keepJumpRise && v.y > 0f)) jets.y = __result.y;
                __result = jets;
                return;
            }
            if (c == null || !c.running || (c.mode != 1 && c.mode != 2) || CapturePause.IsFrozen ||
                c.reason != null || !c.hasReference || c.reference == null || c.player == null) return;
            var t = c.player.transform;
            var point = c.player.GetWorldCenterOfMass();
            var relative = c.player.GetVelocity() - c.reference.GetPointVelocity(point);
            var axis = c.reference.transform.TransformDirection(c.aim);
            var lateral = relative - Vector3.Dot(relative, axis) * axis;
            if (lateral.magnitude < .5f) c.aligned = true;
            if (lateral.magnitude > 1f) c.aligned = false;
            var target = c.mode == 2 && !c.braking && c.aligned ? axis * 2.2f : Vector3.zero;
            // Feed normal stick input to the suit. The game's jet model owns fuel, forces and collisions.
            __result = t.InverseTransformDirection(SurvivalMath.Jets(relative, target, c.acceleration - c.correction, c.thrust));
        }

        internal void Reset()
        {
            End();
            ClearIce();
            reference = player = null;
            safety = new SurvivalMath();
            warning = null;
            reason = notice = null;
        }

        internal void Begin(long id, bool plain, bool sampleNow)
        {
            int oldMode = mode;
            manualIceBeat = false;
            bool configured = page.ReadInt64(0) == id;
            mode = configured ? page.ReadInt32(8) : 0;
            budget = configured ? page.ReadSingle(12) : (plain ? 8f : 1.25f);
            stopDistance = configured ? page.ReadSingle(16) : 2f;
            expectedFrame = configured ? page.ReadInt32(20) : 0;
            if (expectedFrame == 0 || reference == null || reference.GetInstanceID() != expectedFrame)
                reference = null;
            reason = notice = null;
            if (expectedFrame == 0 || oldMode != mode || reference == null)
            {
                braking = aligned = false;
                correction = Vector3.zero;
            }
            hasReference = false;
            running = true;
            if (mode == 4 && !IceAssistEnabled)
            {
                reason = "滑冰辅助已关闭，请使用普通移动。";
                return;
            }
            start = Time.time;
            nextTime = start;
            previousSample = start;
            if (sampleNow) Sample();
        }

        internal void End() { running = false; }
        internal float ManualBudget { get { return mode == 0 ? budget : 0f; } }
        internal bool Stopped { get { return running && reason != null; } }

        private bool Hit(Vector3 origin, Vector3 direction, float radius, out RaycastHit hit)
        {
            int n = radius == 0f
                ? Physics.RaycastNonAlloc(origin, direction, hits, 45f, OWLayerMask.physicalMask, QueryTriggerInteraction.Ignore)
                : Physics.SphereCastNonAlloc(origin, radius, direction, hits, 45f, OWLayerMask.physicalMask, QueryTriggerInteraction.Ignore);
            hit = new RaycastHit();
            if (n == hits.Length) { if (mode != 0 && mode != 5) reason = "近处表面太密，先看冻结画面"; return false; }
            int best = -1;
            for (int i = 0; i < n; ++i)
            {
                if (hits[i].collider.transform.IsChildOf(player.transform)) continue;
                if (best < 0 || hits[i].distance < hits[best].distance) best = i;
            }
            if (best < 0) return false;
            hit = hits[best];
            return true;
        }

        internal void Sample()
        {
            if (!running || reason != null || Time.time < nextTime) return;
            float now = Time.time;
            nextTime = now + SamplePeriod;
            manualIceBeat = false;
            bool eva = mode == 1 || mode == 2;
            try
            {
                var p = Locator.GetPlayerController();
                player = Locator.GetPlayerBody();
                var cam = Locator.GetPlayerCamera();
                if (p == null || player == null || cam == null || !p.isActiveAndEnabled ||
                    PlayerState.IsAttached() || (PlayerState.IsInsideShip() && mode != 3) || PlayerState.IsDead() ||
                    !OWInput.IsInputMode(InputMode.Character | InputMode.ScopeZoom))
                {
                    ClearIce();
                    hasReference = false;
                    if (mode != 0) reason = "角色已离开可操作状态";
                    return;
                }
                var pack = p.GetComponent<PlayerResources>();
                var point = player.GetWorldCenterOfMass();
                bool grounded = p.IsGrounded();
                onGround = grounded;
                if (grounded)
                {
                    if (IceAssistEnabled && PlayerState.IsWearingSuit() && p.IsSlidingOnIce())
                    {
                        iceBody = p.GetGroundBody();
                        if (iceBody != null) iceContact = iceBody.transform.InverseTransformPoint(point);
                        keepJumpRise = WalkingGround.LiftRequested();
                    }
                    else ClearIce();
                }
                else if (iceBody != null && (iceBody.transform.InverseTransformPoint(point) - iceContact).sqrMagnitude > 45f*45f)
                    ClearIce();
                if (PlayerState.IsCameraUnderwater() || PlayerState.IsInsideShip()) ClearIce();
                RaycastHit hit = new RaycastHit();
                var camera = cam.transform;
                var surface = (OWRigidbody)null;
                if (!grounded && Hit(camera.position, camera.forward, 0f, out hit))
                {
                    surface = hit.collider.GetComponentInParent<OWRigidbody>();
                }
                if (!eva || reference == null)
                {
                    var detector = Locator.GetPlayerRulesetDetector();
                    var planet = detector == null ? null : detector.GetPlanetoidRuleset();
                    var rf = Locator.GetReferenceFrame(true);
                    var nearbyShip = Locator.GetShipBody();
                    if (nearbyShip != null && (nearbyShip.GetPosition() - point).sqrMagnitude > 100f*100f)
                        nearbyShip = null;
                    reference = (!grounded && !eva ? iceBody : null) ?? surface ?? (grounded ? p.GetGroundBody() : null) ??
                        (rf == null ? null : rf.GetOWRigidBody()) ??
                        (planet == null ? null : planet.GetAttachedOWRigidbody()) ?? nearbyShip;
                    if (reference == null)
                    {
                        var localFrame = Locator.GetReferenceFrame(false);
                        if (localFrame != null) reference = localFrame.GetOWRigidBody();
                    }
                    if (reference == player) reference = null;
                    if (reference != null) aim = reference.transform.InverseTransformDirection(camera.forward);
                }
                var forces = player.GetAttachedForceDetector();
                var gravity = forces == null ? Vector3.zero : forces.GetForceAcceleration();
                hasReference = reference != null;
                if (mode == 4 && (!hasReference || !PlayerState.IsWearingSuit() || PlayerState.IsCameraUnderwater() ||
                    (grounded ? WalkingGround.GravityX(p) > .85f && !p.IsSlidingOnIce() : gravity.magnitude > 7.5f)))
                {
                    reason = "请先确认处在穿服可操控的低重力路段或冰坡";
                    return;
                }
                manualIceBeat = mode == 4;
                if (hasReference)
                {
                    var relative = player.GetVelocity() - reference.GetPointVelocity(point);
                    velocity = player.transform.InverseTransformDirection(relative);
                    position = reference.transform.InverseTransformPoint(point);
                    Vector3 axis = reference.transform.TransformDirection(aim);
                    forwardSpeed = Vector3.Dot(relative, axis);
                    lateralSpeed = (relative - axis * forwardSpeed).magnitude;
                    if (now == start) { initialVelocity = velocity; initialLateral = lateralSpeed; }
                    acceleration = gravity - reference.GetPointAcceleration(point)
                        - 2f * Vector3.Cross(reference.GetAngularVelocity(), relative);
                    if (!grounded && (eva || HasIceControl()))
                    {
                        var jets = p.GetComponent<JetpackThrusterModel>();
                        thrust = jets != null && pack.IsJetpackUsable() ? jets.GetMaxTranslationalThrust() : 0f;
                        if (mode == 2)
                        {
                            var sideDrift = relative - axis * forwardSpeed;
                            correction = Vector3.ClampMagnitude(correction - sideDrift * Mathf.Clamp(now-previousSample,0f,.08f)*2f, 2f);
                        }
                    }
                }
                bool alerted = warning != null && NotificationManager.SharedInstance.IsPinnedNotification(warning);
                string danger = safety.CheckVitals(alerted, pack.GetHealth());
                if (danger != null)
                {
                    if (mode != 0 && mode != 5) { reason = danger; return; }
                    notice = danger;
                }
                if (HasIceControl() && (mode == 0 || mode == 4))
                {
                    float speed = new Vector2(velocity.x, velocity.z).magnitude;
                    if (speed < 2.5f) iceOverspeed = false;
                    if (speed > 3.5f && !iceOverspeed)
                    {
                        iceOverspeed = true;
                        reason = "冰面滑速超过 3.5 米/秒，已收步。先松前进键刹稳。";
                        return;
                    }
                }
                if (mode == 3 && !grounded) { reason = "脚下已失去支撑"; return; }
                if (eva)
                {
                    var jets = p.GetComponent<JetpackThrusterModel>();
                    if (grounded || !PlayerState.IsWearingSuit() || !pack.IsJetpackUsable() ||
                        PlayerState.IsCameraUnderwater() || jets == null || !hasReference ||
                        (expectedFrame != 0 && reference.GetInstanceID() != expectedFrame) ||
                        (acceleration.magnitude > 6f && gravity.magnitude > 6f))
                    { reason = "请确认穿服、低重力悬空且有稳定参照"; return; }
                    thrust = jets.GetMaxTranslationalThrust();
                    if (thrust <= 0f) { reason = "背包推力不足"; return; }
                    if (mode == 2 && Hit(point, reference.transform.TransformDirection(aim), .32f, out hit) &&
                        hit.distance <= stopDistance + velocity.sqrMagnitude / (2f * thrust) + .55f)
                    {
                        braking = true;
                        if (hit.distance <= stopDistance || velocity.magnitude < .35f)
                        { reason = "前方已到安全停距"; return; }
                    }
                    if (mode == 1 && velocity.magnitude < .35f) reason = "悬停已稳住";
                }
                if (mode != 0 && now - start >= budget) reason = "到达本拍时限";
                if (now - previousSample > .2f && mode != 0) reason = "采样间隔过长，已收步";
                previousSample = now;
            }
            catch (Exception e) { reason = "安全读数中断 " + e.GetType().Name; }
        }



        private static bool StandingStill(PlayerCharacterController p)
        {
            return p.IsGrounded() && p.GetRelativeGroundVelocity().magnitude < .75f;
        }

        private static object Scout()
        {
            var p = Locator.GetPlayerController();
            var swap = Locator.GetToolModeSwapper();
            if (p == null || swap == null || !OWInput.IsInputMode(InputMode.Character)) return null;
            var launcher = swap.GetProbeLauncher();
            if (launcher == null) return null;
            var probe = launcher.GetActiveProbe();
            bool launched = probe != null && probe.IsLaunched();
            var marker = launched ? probe.GetProbeHUDMarker() : null;
            var canvas = marker == null ? null : markerField.GetValue(marker) as CanvasMarker;
            bool visible = canvas != null && marker.IsVisible() && canvas.IsVisible();
            return new { grounded = p.IsGrounded(), stable = StandingStill(p), equipped = swap.IsInToolMode(ToolMode.Probe),
                photoMode = launcher.InPhotoMode(), launched, anchored = launched && probe.IsAnchored(),
                probe = launched ? probe.GetInstanceID() : 0, photos, photoProbe, photoDistance,
                distance = visible ? (float?)markerDistance.Invoke(canvas, null) : null,
                danger = visible ? (bool?)(canvas.GetSecondaryLabelType() == CanvasMarker.SecondaryLabelType.DANGER) : null,
                primary = ScoutBindings.Binding(InputLibrary.toolActionPrimary), equip = ScoutBindings.Binding(InputLibrary.probeLaunch),
                toggle = ScoutBindings.Binding(InputLibrary.toolOptionRight), retrieve = ScoutBindings.Binding(InputLibrary.probeRetrieve) };
        }

        private static float[] XYZ(Vector3 v) { return new[] {v.x, v.y, v.z}; }
        internal void Publish(long id, bool scout)
        {
            object data;
            try
            {
                var actor = Locator.GetPlayerController();
                bool dead = actor != null && PlayerState.IsDead();
                data = new { reason, notice, mode, dead, iceAssistVersion = IceAssistEnabled ? 2 : 0, iceControl = !dead && HasIceControl(),
                    autoIceControl = !dead && hasReference && iceBody != null && reference == iceBody,
                    groundSurface = actor != null && actor.IsGrounded() ? actor.GetGroundSurface().ToString() : null,
                    slidingOnIce = actor != null && actor.IsSlidingOnIce(),
                    frame = !dead && hasReference && reference != null ? reference.GetInstanceID() : 0,
                    velocity = hasReference && !dead ? XYZ(velocity) : null, position = hasReference && !dead ? XYZ(position) : null,
                    initialVelocity = hasReference ? XYZ(initialVelocity) : null, initialLateral, forwardSpeed, lateralSpeed,
                    scout = scout ? Scout() : null };
            }
            catch (Exception e) { data = new { reason = "现场读数中断 " + e.GetType().Name }; }
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data));
            page.Write(32, 0L);
            page.Write(40, bytes.Length);
            page.WriteArray(48, bytes, 0, bytes.Length);
            page.Write(32, id);
        }

        public void Dispose()
        {
            active = null; page.Dispose(); map.Dispose();
        }
    }
}
