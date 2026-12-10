using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // All vectors use the target body's rotating axes. Rollout positions are
    // offsets in metres from the current ship centre.
    internal sealed class ApproachMppi
    {
        internal delegate bool Sweep(Vector3 from, Vector3 to);
        private const int Samples = 37, Steps = 8;
        private const float Step = .30f, Temperature = 2f;
        private readonly Vector3[] first = new Vector3[Samples], last = new Vector3[Samples];
        private readonly float[] costs = new float[Samples];
        private readonly System.Random noise = new System.Random(1637);

        private Vector3 Noise()
        {
            // Three independent standard normal components via Box-Muller.
            double radius = Math.Sqrt(-2 * Math.Log(1 - noise.NextDouble())), angle = 2 * Math.PI * noise.NextDouble();
            double z = Math.Sqrt(-2 * Math.Log(1 - noise.NextDouble())) * Math.Cos(2 * Math.PI * noise.NextDouble());
            return new Vector3((float)(radius * Math.Cos(angle)), (float)(radius * Math.Sin(angle)), (float)z);
        }

        private static float Rollout(Vector3 goal, Vector3 speed, Vector3 early, Vector3 late,
            float accel, Sweep clear)
        {
            Vector3 position = Vector3.zero;
            float cost = 0;
            for (int k = 0; k < Steps; k++)
            {
                Vector3 target = k < Steps / 2 ? early : late;
                Vector3 nextSpeed = speed + Vector3.ClampMagnitude((target - speed) * 2.2f, accel) * Step;
                Vector3 next = position + (speed + nextSpeed) * (.5f * Step);
                if (!clear(position, next)) return float.PositiveInfinity;
                position = next;
                speed = nextSpeed;
                cost += .10f * (goal - position).magnitude;
            }
            // Reject endpoints that leave insufficient room to brake.
            Vector3 stop = position + speed * (.25f + speed.magnitude / (2f * accel));
            if (!clear(position, stop)) return float.PositiveInfinity;
            return cost + (goal - position).magnitude + .35f * (goal - stop).magnitude;
        }

        internal bool TryVelocity(Vector3 goal, Vector3 velocity, Vector3 nominal, float accel,
            Sweep clear, out Vector3 desired)
        {
            desired = nominal;
            if (clear == null || !(accel > 0f) || float.IsInfinity(accel) ||
                !Finite(goal) || !Finite(velocity) || !Finite(nominal)) return false;

            float spread = Mathf.Clamp(goal.magnitude * .24f, 3f, 16f);
            float best = float.PositiveInfinity;
            int winner = -1;
            Vector3 early = Vector3.zero, late = Vector3.zero;
            // Try the nominal control first, then opposite perturbations in pairs.
            for (int i = 0; i < Samples; i++)
            {
                if ((i & 1) == 1)
                {
                    early = Noise() * spread;
                    late = early * .65f + Noise() * (spread * .55f);
                }
                float sign = (i & 1) == 1 ? 1f : -1f;
                first[i] = Vector3.ClampMagnitude(nominal + sign * early, 35f);
                last[i] = Vector3.ClampMagnitude(nominal + sign * late, 35f);
                costs[i] = Rollout(goal, velocity, first[i], last[i], accel, clear)
                    + .04f * (first[i] - nominal).magnitude + .03f * (last[i] - first[i]).magnitude;
                if (costs[i] < best)
                {
                    best = costs[i];
                    winner = i;
                }
            }
            if (winner < 0) return false;

            float total = 0f;
            early = late = Vector3.zero;
            for (int i = 0; i < Samples; i++)
            {
                float weight = Mathf.Exp((best - costs[i]) / Temperature);
                early += weight * first[i];
                late += weight * last[i];
                total += weight;
            }
            early /= total;
            late /= total;
            // Two safe paths around opposite sides of an obstacle can average
            // to a collision. Recheck the weighted controls before using them.
            desired = float.IsInfinity(Rollout(goal, velocity, early, late, accel, clear)) ? first[winner] : early;
            return true;
        }

        private static bool Finite(Vector3 v)
        {
            return !float.IsNaN(v.sqrMagnitude) && !float.IsInfinity(v.sqrMagnitude);
        }
    }
}
