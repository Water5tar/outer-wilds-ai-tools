using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight
    {
        internal static bool EnableApproachMppi;
        private ApproachMppi approachPlanner;
        private readonly Collider[] sweepHits = new Collider[64];
        private float planAt, shipEnvelope;
        private Vector3 heldVelocity, sweepOrigin;
        private Quaternion sweepAxes;
        private bool havePlan;

        private float ShipEnvelope()
        {
            Vector3 centre = ship.GetWorldCenterOfMass();
            Rigidbody rigid = ship.GetComponent<Rigidbody>();
            float radius = 0f;
            foreach (Collider shape in hullShapes)
            {
                if (!shape.enabled || shape.isTrigger || shape.attachedRigidbody != rigid) continue;
                Bounds box = shape.bounds;
                float extent = (box.center - centre).magnitude + box.extents.magnitude;
                radius = Mathf.Max(radius, extent);
            }
            return radius > 0f ? radius + .30f : 0f;
        }

        private bool ClearRollout(Vector3 from, Vector3 to)
        {
            // Overlap includes initial intersections. The enclosing sphere
            // bounds the rigid hull at any attitude during the sweep.
            int count = Physics.OverlapCapsuleNonAlloc(sweepOrigin + sweepAxes * from, sweepOrigin + sweepAxes * to,
                shipEnvelope, sweepHits, OWLayerMask.physicalMask, QueryTriggerInteraction.Ignore);
            if (count == sweepHits.Length) return false;
            Transform playerRoot = Locator.GetPlayerTransform();
            for (int i = 0; i < count; i++)
            {
                Transform other = sweepHits[i].transform;
                if (!other.IsChildOf(hull) && !other.IsChildOf(playerRoot)) return false;
            }
            return true;
        }

        private Vector3 PlannedApproach(Vector3 pos, Vector3 delta, Vector3 velocity, Vector3 stock, Vector3 up, float accel)
        {
            if (!EnableApproachMppi || !landingRequested || !padFits || descending || liftingClear ||
                takingOff || triedEscape || gear.GetContactCount() != 0 || delta.magnitude < 5f)
            {
                havePlan = false;
                return stock;
            }
            if (approachPlanner == null)
            {
                approachPlanner = new ApproachMppi();
                shipEnvelope = ShipEnvelope();
            }
            if (shipEnvelope <= 0f) return stock;
            sweepOrigin = pos;
            sweepAxes = reference.transform.rotation;
            Quaternion toLocal = Quaternion.Inverse(sweepAxes);
            Vector3 speed = toLocal * velocity;
            if (flightTime >= planAt)
            {
                planAt = flightTime + .20f;
                // The stock controller already approaches a clear pad directly.
                Vector3 horizontal = Vector3.ProjectOnPlane(delta, up);
                float look = Mathf.Min(horizontal.magnitude, Mathf.Max(24f, stock.magnitude * 2.4f + shipEnvelope));
                havePlan = look > shipEnvelope && HullClearance(pos, horizontal.normalized, look) < look - .05f &&
                    approachPlanner.TryVelocity(toLocal * delta, speed, toLocal * stock, accel, ClearRollout, out heldVelocity);
            }
            if (!havePlan) return stock;
            Vector3 next = speed + Vector3.ClampMagnitude((heldVelocity - speed) * 2.2f, accel) * Time.fixedDeltaTime;
            if (!ClearRollout(Vector3.zero, (speed + next) * (.5f * Time.fixedDeltaTime)))
            {
                havePlan = false;
                return stock;
            }
            return sweepAxes * heldVelocity;
        }
    }
}
