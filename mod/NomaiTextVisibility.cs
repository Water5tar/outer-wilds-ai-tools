using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal static class NomaiTextVisibility
    {
        internal delegate bool SightTest(Vector3 from, Vector3 to, bool acceptBackingAtEndpoint);

        internal struct SightHit : IComparable<SightHit>
        {
            internal float Distance, EndpointDistanceSq;
            internal bool IsPlayer, IsOwner, IsTrigger, OverlapsTarget;
            internal int Layer;

            public int CompareTo(SightHit other)
            {
                int order = Distance.CompareTo(other.Distance);
                if (order != 0) return order;
                // An owner must be strictly ahead of an obstruction at the same distance.
                return IsOwner.CompareTo(other.IsOwner);
            }
        }

        internal static bool EvaluateHits(SightHit[] hits, int count, bool acceptBackingAtEndpoint)
        {
            Array.Sort(hits, 0, count);
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i];
                if (hit.IsPlayer) continue;
                if (hit.IsOwner) return true;
                if (hit.IsTrigger) continue;
                return acceptBackingAtEndpoint &&
                    (hit.EndpointDistanceSq <= 0.03f * 0.03f || hit.OverlapsTarget);
            }
            return true;
        }

        internal static bool IsFrontSide(Vector3 eye, Vector3 point, Vector3 outwardNormal)
        {
            return outwardNormal.sqrMagnitude < 1e-8f || Vector3.Dot(eye - point, outwardNormal) > 0.001f;
        }

        internal static bool ComputeLiftPoint(Vector3 eye, Vector3 point, Vector3 outwardNormal, out Vector3 liftedPoint)
        {
            liftedPoint = point;
            if (outwardNormal.sqrMagnitude < 1e-8f) return false;
            var normal = outwardNormal.normalized;
            float lift = Mathf.Clamp(Vector3.Dot(eye - point, normal) - 0.05f, 0f, 0.12f);
            if (lift <= 0.005f) return false;
            liftedPoint = point + normal * lift;
            return true;
        }

        internal static bool Visible(Vector3 eye, Vector3 point, Vector3? normal, Vector3? fallback,
            SightTest clear)
        {
            return CandidateVisible(eye, point, normal, clear) ||
                (fallback.HasValue && CandidateVisible(eye, fallback.Value, normal, clear));
        }

        private static bool CandidateVisible(Vector3 eye, Vector3 point, Vector3? normal, SightTest clear)
        {
            if (normal.HasValue && !IsFrontSide(eye, point, normal.Value)) return false;
            if (clear(eye, point, false)) return true;
            Vector3 lifted;
            if (!normal.HasValue || !ComputeLiftPoint(eye, point, normal.Value, out lifted)) return false;
            // A panel in the short gap still blocks sight unless the text point touches the hit surface itself.
            return clear(eye, lifted, false) && clear(lifted, point, true);
        }
    }
}
