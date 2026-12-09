using System.Collections.Generic;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class VisitedSpace
    {
        private readonly RecentPath recentPath = new RecentPath();

        internal static Vector3 ViewOffset(Vector3 world, Vector3 up, Vector3 forward)
        {
            return new Vector3(Vector3.Dot(world, Vector3.Cross(up, forward)), Vector3.Dot(world, up), Vector3.Dot(world, forward));
        }

        internal sealed class RecentPath
        {
            private readonly List<Vector3> points = new List<Vector3>(24);
            private Vector3 lastSample;
            private float lastTime;

            internal void Clear() { points.Clear(); }

            internal void Observe(Vector3 position, float now)
            {
                if (points.Count > 0 && (now < lastTime || now - lastTime > 0.5f ||
                    (position - lastSample).sqrMagnitude > 36f)) Clear();
                lastSample = position;
                lastTime = now;
                if (points.Count > 0 && (points[points.Count - 1] - position).sqrMagnitude < 0.16f) return;
                if (points.Count == 24) points.RemoveAt(0);
                points.Add(position);
            }

            internal bool TryPrevious(Vector3 position, out Vector3 delta)
            {
                delta = Vector3.zero;
                if (points.Count < 2 || (lastSample-position).sqrMagnitude > 4f) return false;
                float length = 0f;
                Vector3 newer = position;
                for (int i = points.Count - 1; i >= 0; i--)
                {
                    length += (points[i] - newer).magnitude;
                    if (length > 6f) return false;
                    newer = points[i];
                    if ((newer-position).sqrMagnitude >= 4f)
                    {
                        delta = newer-position;
                        return true;
                    }
                }
                return false;
            }
        }

        // A locally moving surface may own its own sector. Its host's orbital parent is not that surface.
        internal static bool OnPlanet(OWRigidbody body, OWRigidbody planet)
        {
            if (body == null || planet == null) return false;
            if (body == planet) return true;
            if (body.GetComponent<AstroObject>() != null) return false;
            if (body.transform.IsChildOf(planet.transform)) return true;
            for (Sector s = body.GetSimulateInSector(); s != null; s = s.GetParentSector())
            {
                var host = s.GetOWRigidbody();
                if (host == planet) return true;
                if (host != null && host != body && host.GetComponent<AstroObject>() != null) break;
            }
            return false;
        }

        internal static OWRigidbody SelectSectorBody(Sector sector, OWRigidbody ship, OWRigidbody planet)
        {
            OWRigidbody nestedSurface = null;
            for (var s = sector; s != null; s = s.GetParentSector())
            {
                var body = s.GetOWRigidbody();
                if (body == null || body == ship) continue;
                if (body == planet) return nestedSurface == null ? planet : nestedSurface;
                if (planet == null || OnPlanet(body, planet)) return body;
                if (body.GetComponent<AstroObject>() != null) break;
                if (nestedSurface == null) nestedSurface = body;
            }
            return null;
        }
    }
}
