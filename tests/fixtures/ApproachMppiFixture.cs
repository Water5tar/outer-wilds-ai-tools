using System;
using UnityEngine;
using LocalOuterWildsControl;

internal static class ApproachMppiFixture
{
    private static void Main()
    {
        var goal = new Vector3(0, 0, 60);
        var nominal = new Vector3(0, 0, 15);
        var planner = new ApproachMppi();
        Vector3 desired;
        if (!planner.TryVelocity(goal, Vector3.zero, nominal, 10f,
                delegate { return true; }, out desired) ||
            !(desired.z > 0f && desired.magnitude <= 35.001f))
            throw new Exception("No finite approach on open ground");

        // A saturated sweep, a starting overlap or a missing physics provider
        // must all return control to the existing guidance.
        if (planner.TryVelocity(goal, Vector3.zero, nominal, 10f,
                delegate { return false; }, out desired) || desired != nominal ||
            planner.TryVelocity(goal, Vector3.zero, nominal, 10f, null, out desired) ||
            planner.TryVelocity(goal, Vector3.zero, nominal, 0f,
                delegate { return true; }, out desired))
            throw new Exception("Missing geometry or braking authority accepted");

        // Starting at speed with a wall before our stopping distance.
        bool accepted = planner.TryVelocity(goal, new Vector3(0, 0, 24), nominal, 10f,
            delegate(Vector3 start, Vector3 end) { return end.z < 8f; }, out desired);
        if (accepted || desired != nominal)
            throw new Exception("Unavoidable impact was accepted");

        // Safe samples on opposite sides of a sphere can average to an
        // unsafe command. Replay the first control segment actually returned.
        int rejected = 0;
        var centre = new Vector3(0f, 0f, 7f);
        ApproachMppi.Sweep clearance = delegate(Vector3 from, Vector3 to)
        {
            Vector3 segment = to - from;
            float t = segment.sqrMagnitude == 0f ? 0f :
                Mathf.Clamp01(Vector3.Dot(centre - from, segment) / segment.sqrMagnitude);
            bool clear = (from + t * segment - centre).sqrMagnitude > 3f * 3f;
            if (!clear) rejected++;
            return clear;
        };
        planner = new ApproachMppi();
        if (!planner.TryVelocity(goal, Vector3.zero, nominal, 10f, clearance, out desired) ||
            rejected == 0)
            throw new Exception("Three-dimensional obstacle did not constrain sampling");
        Vector3 position = Vector3.zero, speed = Vector3.zero;
        for (int i = 0; i < 4; i++)
        {
            Vector3 next = speed + Vector3.ClampMagnitude((desired - speed) * 2.2f, 10f) * .3f;
            Vector3 end = position + (speed + next) * .15f;
            if (!clearance(position, end)) throw new Exception("Returned command crosses the obstacle");
            position = end;
            speed = next;
        }
    }
}
