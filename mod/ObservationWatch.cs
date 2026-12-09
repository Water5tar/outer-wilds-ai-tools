using System;
using System.Reflection;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class ObservationWatch
    {
        // Each bit describes a physical observation. Keep these in sync with capture_pause.py.
        internal const int LostFooting = 1, LoadChanged = 2, Closing = 4, Receding = 8, NewEvent = 16;
        private bool sampled, groundedBefore;
        private float priorField, priorLoad, lastGround, lastChange, lastRisk;
        private float baselineTime, baselineField, baselineLoad, lastLiftInput;
        private int active;
        internal int StepEvidence { get; private set; }
        private float nextSample;
        private readonly RaycastHit[] hits = new RaycastHit[24];
        private static readonly FieldInfo movementLocked = typeof(PlayerCharacterController).GetField(
            "_isMovementLocked", BindingFlags.Instance | BindingFlags.NonPublic);

        internal void BeginStep() { StepEvidence = 0; }

        internal void Reset()
        {
            sampled = false;
            active = StepEvidence = 0;
            nextSample = 0f;
            lastGround = lastChange = lastRisk = lastLiftInput = float.NegativeInfinity;
        }

        // Time is active game time, so a recording freeze never ages these observations.
        internal void Observe(float now, bool grounded, float field, float load, bool closing, bool receding,
                              bool observing, bool liftInput)
        {
            if (!sampled) Reset();
            if (liftInput) lastLiftInput = now;
            bool intentionalLift = now - lastLiftInput < 1.2f;
            bool releasedLoad = sampled && groundedBefore && !grounded && priorLoad >= 15f;
            bool fieldJump = sampled && (Math.Abs(field - priorField) >= 8f ||
                                         Math.Abs(field - baselineField) >= 8f);
            bool loadJump = sampled && grounded && groundedBefore &&
                            (Math.Abs(load - priorLoad) >= 15f || Math.Abs(load - baselineLoad) >= 15f ||
                             (priorLoad < 32f && load >= 32f));
            if (fieldJump || loadJump || releasedLoad) lastChange = now;
            if (!sampled || now - baselineTime >= 0.45f || grounded != groundedBefore)
            {
                baselineTime = now;
                baselineField = field;
                baselineLoad = load;
            }
            if (grounded) lastGround = now;
            bool lost = !grounded && now - lastGround <= 1.2f;
            bool changed = now - lastChange <= 0.8f;
            bool movingAway = !grounded && receding;
            bool impact = !grounded && closing;
            // A near surface on a fast collision course is enough on its own.
            // A large load spike on a supported body is also perceptible before liftoff.
            bool risk = impact || (!intentionalLift && ((observing && fieldJump) || (lost && (changed || movingAway)) ||
                        (movingAway && (changed || observing)) || (grounded && changed && load >= 32f)));
            if (risk)
            {
                int signals = (lost ? LostFooting : 0) | (changed ? LoadChanged : 0) |
                              (impact ? Closing : 0) | (movingAway ? Receding : 0);
                if (active == 0) StepEvidence |= NewEvent;
                active = signals;
                lastRisk = now;
            }
            else if ((grounded && !changed) || now - lastRisk > 1.5f)
                active = 0;
            StepEvidence |= active;
            priorField = field;
            priorLoad = load;
            groundedBefore = grounded;
            sampled = true;
        }

        private void Probe(Vector3 origin, Vector3 direction, OWRigidbody player, Vector3 velocity,
                           ref bool closing, ref bool receding)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, hits, 24f, OWLayerMask.physicalMask,
                                               QueryTriggerInteraction.Ignore);
            float nearest = float.PositiveInfinity;
            float speed = 0f;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = hits[i];
                if (hit.distance >= nearest || hit.collider.transform.IsChildOf(player.transform)) continue;
                OWRigidbody surface = hit.collider.GetComponentInParent<OWRigidbody>();
                nearest = hit.distance;
                if (surface == null || surface == player) { speed = 0f; continue; }
                Vector3 relative = velocity - surface.GetPointVelocity(hit.point);
                // Use the actual surface normal so gliding parallel to a wall stays quiet.
                speed = -Vector3.Dot(relative, hit.normal);
            }
            if (nearest == float.PositiveInfinity) return;
            closing |= speed >= 5f && nearest <= speed * 1.5f;
            receding |= speed <= -5f;
        }

        internal void Sample(bool observing)
        {
            float now = Time.time;
            if (now < nextSample) return;
            nextSample = now + 0.06f;
            var p = Locator.GetPlayerController();
            var body = Locator.GetPlayerBody();
            var cam = Locator.GetPlayerCamera();
            if (p == null || body == null || cam == null || Locator.GetActiveCamera() != cam ||
                !p.isActiveAndEnabled || (movementLocked != null && (bool)movementLocked.GetValue(p)) ||
                PlayerState.IsDead() || PlayerState.IsAttached() ||
                PlayerState.IsInsideShip() || OWTime.IsPaused() ||
                !OWInput.IsInputMode(InputMode.Character | InputMode.ScopeZoom))
            {
                Reset();
                return;
            }
            var forces = body.GetAttachedForceDetector();
            bool grounded = p.IsGrounded(), closing = false, receding = false;
            if (!grounded)
            {
                Vector3 origin = cam.transform.position, velocity = body.GetVelocity();
                Probe(origin, -p.transform.up, body, velocity, ref closing, ref receding);
                Probe(origin, cam.transform.forward, body, velocity, ref closing, ref receding);
                Probe(origin, (cam.transform.forward - cam.transform.right * 0.6f).normalized,
                      body, velocity, ref closing, ref receding);
                Probe(origin, (cam.transform.forward + cam.transform.right * 0.6f).normalized,
                      body, velocity, ref closing, ref receding);
            }
            bool liftInput = OWInput.IsPressed(InputLibrary.jump, 0f) ||
                             OWInput.IsNewlyReleased(InputLibrary.jump, InputMode.Character) ||
                             (PlayerState.IsWearingSuit() && OWInput.IsPressed(InputLibrary.thrustUp, 0f));
            Observe(now, grounded, forces == null ? 0f : forces.GetForceAcceleration().magnitude,
                    Math.Abs(p.GetNormalAccelerationScalar()), closing, receding, observing, liftInput);
        }
    }
}
