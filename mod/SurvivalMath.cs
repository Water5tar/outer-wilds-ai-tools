using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class SurvivalMath
    {
        private bool warned;
        private float health = float.NaN;

        internal string CheckVitals(bool warning, float currentHealth)
        {
            bool newWarning = warning && !warned;
            bool injured = currentHealth < health;
            warned = warning;
            health = currentHealth;
            if (injured) return "生命下降";
            if (newWarning) return "附近有幽灵物质，改用短步探路";
            return null;
        }

        internal static Vector3 Jets(Vector3 velocity, Vector3 target, Vector3 acceleration, float thrust)
        {
            if (thrust <= 0f) return Vector3.zero;
            return Vector3.ClampMagnitude(((target - velocity) * 5f - acceleration) / thrust, 1f);
        }

        // A stick requests a relative speed. With the stick released we brake for the shot.
        internal static Vector2 IceStick(Vector2 stick, Vector2 speed, bool grounded = false)
        {
            var target = Vector2.ClampMagnitude(stick, 1f) * 2f;
            var correction = (target - speed) * 2.5f;
            if (grounded) correction.x = stick.x;
            return Vector2.ClampMagnitude(correction, 1f);
        }

        internal static bool OnlyBraking(Vector2 command, Vector2 speed)
        {
            return speed.sqrMagnitude > 1f && command.sqrMagnitude > .0001f &&
                   Vector2.Dot(command.normalized, speed.normalized) < -.99f;
        }
    }
}
