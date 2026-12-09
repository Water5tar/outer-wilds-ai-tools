using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private bool leaping, lifted, usedBoost, ownsBoost, leapOnHold, sawDryAir;
        private int leapHoldFrame;
        private PlayerResources pack;
        private JetpackThrusterModel booster;
        private float leapStart, footOffset, lastRange, lastRise, supportedDistance;
        private Transform landingFrame;
        private Vector3 landingLocal;
        private OWRigidbody landingBody;
        private float gravity, chargeSeconds, liftInput;
        private float selectedLaunchLimit;
        private bool freeJump;
        private Vector3 jumpHeading;

        private static void LimitSelectedLaunch(ref float __result)
        {
            var nav = instance;
            if (nav != null && nav.leaping && !nav.freeJump && !nav.lifted && nav.jumpReleasedFrame >= 0)
                __result = Mathf.Min(__result, nav.selectedLaunchLimit);
        }

        private void MeasureFlight(out Vector3 velocity)
        {
            var body = Locator.GetPlayerBody();
            var forces = body == null ? null : body.GetAttachedForceDetector();
            var pos = player.transform.position;
            velocity = body == null ? Vector3.zero : body.GetVelocity();
            var acceleration = forces == null ? -up * 10f : forces.GetForceAcceleration();
            if (landingBody != null)
            {
                velocity -= landingBody.GetPointVelocity(pos);
                acceleration -= landingBody.GetPointAcceleration(pos) + 2f * Vector3.Cross(landingBody.GetAngularVelocity(), velocity);
            }
            gravity = Mathf.Clamp(-Vector3.Dot(acceleration, up), 0.3f, 50f);
        }
        private int leapFlags;

        internal static bool LeapHeld(int frame, int pressed, int released)
        {
            return frame>=pressed && (released<0 || frame<released);
        }

        private void LeapReport(int issue)
        {
            mailbox.Write(56,lastRange);
            mailbox.Write(60,lastRise);
            mailbox.Write(64,pack == null ? 0f : pack.GetBoostChargeFraction());
            mailbox.Write(68,leapFlags);
            mailbox.Write(72,issue);
            mailbox.Write(76,supportedDistance);
        }

        private float MeasureApproach(Vector3 foot, Vector3 direction, float distance)
        {
            float limit=Mathf.Min(5f,distance), covered=0f;
            while (covered<limit)
            {
                float step=Mathf.Min(0.25f,limit-covered);
                RaycastHit next;
                if (!RayHit(foot+direction*step+up*0.45f,-up,0.91f,groundMask,QueryTriggerInteraction.Ignore,out next)
                    || Vector3.Dot(next.normal,up)<0.59f) return covered;
                foot=next.point;
                covered+=step;
            }
            // Negative means continuous support throughout the measured stretch.
            return -limit;
        }

        private void BeginLeap(bool assess, bool visible, RaycastHit hit, Vector3 foot, Vector3 rayDirection = default(Vector3))
        {
            lastRange=lastRise=supportedDistance=0f;
            leapFlags=0;
            pack=player.GetComponent<PlayerResources>();
            booster=player.GetComponent<JetpackThrusterModel>();
            bool clear = visible && Vector3.Dot(hit.normal,up)>=0.59f && ClearFeet(hit.point);
            bool hasJet = PlayerState.IsWearingSuit() && pack!=null && booster!=null && pack.IsJetpackUsable();
            freeJump = !assess && (!clear || !hasJet);
            if (freeJump)
            {
                var heading = Vector3.ProjectOnPlane(visible ? hit.point-foot : rayDirection, up);
                jumpHeading = heading.sqrMagnitude > 0.0001f ? heading.normalized : player.transform.forward;
                StartLeap(0.22f);
                return;
            }
            if (!clear)
            {
                LeapReport(1); Finish(5,"Select a clear visible landing"); return;
            }
            var flat=Vector3.ProjectOnPlane(hit.point-foot,up);
            lastRange=flat.magnitude;
            lastRise=Vector3.Dot(hit.point-foot,up);
            supportedDistance=MeasureApproach(foot,flat.normalized,lastRange);
            leapFlags=4;
            if (!hasJet)
            {
                LeapReport(2); Finish(5,"Check pack before assisted jump"); return;
            }
            if (assess) { LeapReport(0); Finish(3,"Observed selected landing"); return; }
            // The selected surface can move independently of the launch ground.
            landingFrame=hit.collider.transform;
            landingBody=hit.collider.GetComponentInParent<OWRigidbody>();
            Vector3 velocity;
            MeasureFlight(out velocity);
            selectedLaunchLimit = Mathf.Sqrt(2f * gravity * Mathf.Max(0.35f, lastRise + 0.65f));
            chargeSeconds = Mathf.Lerp(0.034f, 0.19f, Mathf.InverseLerp(2f, 10f,
                Mathf.Sqrt(2f * gravity * Mathf.Max(0.35f, lastRise + 0.4f))));
            liftInput = 0f;
            landingLocal=landingFrame.InverseTransformPoint(hit.point);
            footOffset=Vector3.Dot(player.transform.position-foot,up);
            StartLeap(chargeSeconds);
        }

        private void StartLeap(float charge)
        {
            chargeSeconds=charge;
            liftInput=0f;
            leaping=walking=true;
            lifted=usedBoost=ownsBoost=false;
            sawDryAir=!InWater();
            jumpPressedFrame=Time.frameCount+1;
            jumpReleasedFrame=-1;
            leapStart=Time.time;
            move=Vector2.zero;
            LeapReport(0);
            SetPhase(2,"Charging selected jump");
        }

        private static void LeapThrust(IInputCommands __0, ref float __result)
        {
            var nav=instance;
            if (nav==null || !nav.leaping || !nav.lifted || !nav.Ready()) return;
            if (ReferenceEquals(__0,InputLibrary.thrustUp)) __result=nav.liftInput;
            else if (ReferenceEquals(__0,InputLibrary.thrustX)) __result=nav.move.x;
            else if (ReferenceEquals(__0,InputLibrary.thrustZ)) __result=nav.move.y;
        }

        private void UpdateLeap()
        {
            if (freeJump)
            {
                float t=Time.time-leapStart;
                if (jumpReleasedFrame<0 && t>=chargeSeconds) jumpReleasedFrame=Time.frameCount+1;
                if (!player.IsGrounded()) lifted=true;
                move=new Vector2(Vector3.Dot(jumpHeading,player.transform.right),Vector3.Dot(jumpHeading,player.transform.forward));
                liftInput=lifted && t<0.95f && pack!=null && pack.IsJetpackUsable() ? 1f : 0f;
                leapFlags=(lifted?1:0) | (player.IsGrounded()?4:0);
                LeapReport(6);
                if ((lifted && player.IsGrounded()) || t>=1.45f) Finish(3,"Directional jump complete");
                return;
            }
            if (landingFrame==null) { LeapReport(1); Finish(7,"Landing left view"); return; }
            float elapsed=Time.time-leapStart;
            up=player.transform.up;
            var delta=landingFrame.TransformPoint(landingLocal)-(player.transform.position-up*footOffset);
            var flat=Vector3.ProjectOnPlane(delta,up);
            lastRange=flat.magnitude;
            lastRise=Vector3.Dot(delta,up);
            if (jumpReleasedFrame<0 && elapsed>=chargeSeconds) jumpReleasedFrame=Time.frameCount+1;
            if (jumpReleasedFrame>=0 && Time.frameCount>=jumpReleasedFrame)
            {
                Vector3 velocity;
                MeasureFlight(out velocity);
                var flatVelocity = Vector3.ProjectOnPlane(velocity, up);
                float targetSpeed = Mathf.Min(5.5f, Mathf.Sqrt(7f * Mathf.Max(0f, lastRange - 0.15f)));
                var way = Vector3.ClampMagnitude((flat.normalized * targetSpeed - flatVelocity) * 0.65f, 1f);
                move=new Vector2(Vector3.Dot(way,player.transform.right),Vector3.Dot(way,player.transform.forward));
                if (!player.IsGrounded()) lifted=true;
                float riseSpeed = Vector3.Dot(velocity, up);
                float clearance = Mathf.Clamp01((lastRange - 0.45f) / 2f) * 0.65f;
                float error = lastRise + clearance;
                float wanted = error > 0f ? Mathf.Sqrt(2f * gravity * error) : -Mathf.Min(3f, Mathf.Sqrt(-2f * gravity * error));
                // Cut power early enough for the next physics step to coast to the ledge.
                float regularThrust = Mathf.Max(1f, booster.GetMaxTranslationalThrust());
                // When ordinary jets cannot hover, budget enough upward speed for the remaining crossing.
                if (gravity > regularThrust && lastRange > 0.85f)
                {
                    float crossing = Mathf.Clamp((lastRange - 0.45f) / Mathf.Max(2.8f, Vector3.Dot(flatVelocity,flat.normalized)), 0.15f, 1.6f);
                    wanted = Mathf.Max(wanted, error / crossing + 0.5f * (gravity - regularThrust) * crossing);
                }
                liftInput = Mathf.Clamp01((gravity + (wanted - riseSpeed) * 4f) / regularThrust);
                if (gravity <= regularThrust && riseSpeed > 0 && riseSpeed * riseSpeed / (2f * gravity) >= Mathf.Max(0f,error))
                    liftInput = 0f;
                if (lastRange < 0.7f && lastRise < 0.2f && lastRise > -0.3f)
                    liftInput = 0f;
                bool boostNeeded = (error > 0.18f || gravity > regularThrust && lastRange > 0.85f) && gravity + (wanted - riseSpeed)*4f > regularThrust
                    && gravity > 12f && riseSpeed < wanted - 0.6f;
                if (ownsBoost && !boostNeeded && booster.IsBoosterFiring())
                {
                    booster.DeactivateBoost();
                    ownsBoost = false;
                }
                if (lifted && boostNeeded && !usedBoost && !player.IsGrounded() && pack!=null && booster!=null && pack.IsJetpackUsable() &&
                    pack.IsBoosterAllowed() && booster.IsBoosterReadyToFire())
                {
                    booster.ActivateBoost();
                    ownsBoost=booster.IsBoosterFiring();
                }
            }
            usedBoost |= booster!=null && booster.IsBoosterFiring();
            leapFlags=(lifted?1:0) | (usedBoost?2:0) | (player.IsGrounded()?4:0);
            LeapReport(0);
            bool wet=InWater();
            if (!wet) sawDryAir=true;
            if (lifted && player.IsGrounded()) Finish(3,"Touched ground");
            else if (lifted && wet && (sawDryAir || PlayerState.IsCameraUnderwater())) { LeapReport(4); Finish(3,"Entered water"); }
            else if ((!lifted && elapsed>=1f) || elapsed>=5f) { LeapReport(5); Finish(3,"Inspect current position"); }
        }

        private static bool InWater()
        {
            var body=Locator.GetPlayerBody();
            var fluid=body==null ? null : body.GetAttachedFluidDetector();
            return PlayerState.IsCameraUnderwater() || (fluid!=null && fluid.InFluidType(FluidVolume.Type.WATER));
        }

        internal static void FreezeLeap(bool recording)
        {
            if (instance!=null && instance.leaping)
            {
                if (recording)
                {
                    instance.leapOnHold=true;
                    instance.leapHoldFrame=Time.frameCount;
                    instance.leapFlags|=8;
                    instance.LeapReport(0);
                    instance.SetPhase(8,"Jump held at recording frame");
                    return;
                }
                instance.LeapReport(0);
                instance.Finish(6,"Jump paused for observation");
            }
        }

        internal static bool ResumeHeldLeap()
        {
            if (instance==null || !instance.leapOnHold) return false;
            int pausedFrames=Time.frameCount-instance.leapHoldFrame;
            instance.jumpPressedFrame+=pausedFrames;
            if (instance.jumpReleasedFrame>=0) instance.jumpReleasedFrame+=pausedFrames;
            instance.leapOnHold=false;
            instance.leapFlags&=~8;
            instance.LeapReport(0);
            instance.SetPhase(2,"Continuing the same jump");
            return true;
        }

        private void EndLeap()
        {
            if (!leaping) return;
            leaping=leapOnHold=false;
            if (ownsBoost && booster!=null && booster.IsBoosterFiring()) booster.DeactivateBoost();
            move=Vector2.zero;
        }
    }
}
