using UnityEngine;

namespace LocalOuterWildsControl
{
    // Registered once by the recording mod. All references are scene-local.
    internal sealed class IslandSeparation : MonoBehaviour
    {
        private OWRigidbody fixedCourse, yielding, planet;
        private bool needsBinding;
        private float retryAt;
        private bool trackingPass;
        private float minimumMargin, lastCorrection;
        private const float LookAhead = 24f;
        private const float MaxAcceleration = 6f;

        // Enclose the solid terrain vertices in body space, including the separate
        // small mesh far below the second body. Triggers are not terrain.
        private const float FirstRadius = 128f;
        private const float SecondRadius = 130f;
        private static readonly Vector3 DeepCenter = new Vector3(9f, -500f, 4.3f);
        private const float DeepRadius = 5f;

        private void OnEnable()
        {
            LoadManager.OnCompleteSceneLoad += SceneLoaded;
            SceneLoaded(LoadManager.GetCurrentScene(), LoadManager.GetCurrentScene());
        }

        private void OnDisable()
        {
            LoadManager.OnCompleteSceneLoad -= SceneLoaded;
        }

        private void SceneLoaded(OWScene previous, OWScene current)
        {
            fixedCourse = yielding = planet = null;
            needsBinding = current == OWScene.SolarSystem;
            trackingPass = false;
            retryAt = 0f;
        }

        private void Bind()
        {
            retryAt = Time.time + 1f;
            foreach (var island in FindObjectsOfType<IslandController>())
            {
                if (island.name == "StatueIsland_Body") fixedCourse = island.GetComponent<OWRigidbody>();
                else if (island.name == "BrambleIsland_Body") yielding = island.GetComponent<OWRigidbody>();
            }
            if (fixedCourse == null || yielding == null) return;
            planet = fixedCourse.GetOrigParentBody();
            if (planet == null || planet != yielding.GetOrigParentBody()) { planet = null; return; }
            needsBinding = false;
            Debug.Log("[Local surface spacing] Ready.");
        }

        private void FixedUpdate()
        {
            if (CapturePause.IsFrozen) return;
            if (needsBinding && Time.time >= retryAt) Bind();
            if (planet == null || fixedCourse == null || yielding == null || yielding.IsSuspended()) return;
            Vector3 center = yielding.GetPosition();
            Vector3 up = (center - planet.GetPosition()).normalized;
            Vector3 obstacle = fixedCourse.GetPosition();
            Vector3 obstacleVelocity = fixedCourse.GetPointVelocity(obstacle) - planet.GetPointVelocity(obstacle);
            Vector3 main = CorrectionAt(center, SecondRadius, obstacle, obstacleVelocity, up);
            Vector3 deepPoint = center + yielding.GetRotation() * DeepCenter;
            Vector3 deep = CorrectionAt(deepPoint, DeepRadius, obstacle, obstacleVelocity, up);
            Vector3 correction = main.sqrMagnitude >= deep.sqrMagnitude ? main : deep;
            if (correction.sqrMagnitude > 0.000001f)
            {
                yielding.AddAcceleration(correction);
                if (!trackingPass) minimumMargin = float.PositiveInfinity;
                trackingPass = true;
                lastCorrection = Time.time;
            }
            if (trackingPass)
            {
                float margin = Mathf.Min((center-obstacle).magnitude - FirstRadius - SecondRadius,
                                         (deepPoint-obstacle).magnitude - FirstRadius - DeepRadius);
                minimumMargin = Mathf.Min(minimumMargin, margin);
                if (margin > 40f && Time.time-lastCorrection > 3f)
                {
                    Debug.Log("[Local surface spacing] Completed pass; minimum envelope margin (m): " + minimumMargin.ToString("F1"));
                    trackingPass = false;
                }
            }
        }

        private Vector3 CorrectionAt(Vector3 point, float radius, Vector3 obstacle, Vector3 obstacleVelocity, Vector3 up)
        {
            Vector3 velocity = yielding.GetPointVelocity(point) - planet.GetPointVelocity(point) - obstacleVelocity;
            return PassingAcceleration(point - obstacle, velocity, up, planet.transform.up, FirstRadius + radius);
        }

        // Work in the rotating planet frame. Correct only sideways; ascent,
        // descent, rotation and passengers remain under the native simulation.
        internal static Vector3 PassingAcceleration(Vector3 offset, Vector3 velocity, Vector3 up, Vector3 pole, float combinedRadius)
        {
            float target = combinedRadius + 40f;
            float approach = -Vector3.Dot(offset, velocity);
            float distance = offset.magnitude;
            if (distance >= target && approach <= 0f) return Vector3.zero;
            if (distance < target && approach < -2f * distance) return Vector3.zero;

            float closestTime = Mathf.Clamp(approach / Mathf.Max(velocity.sqrMagnitude, 0.0001f), 0f, LookAhead);
            Vector3 nearest = offset + velocity * closestTime;
            float gap = target - nearest.magnitude;
            if (gap <= 0f) return Vector3.zero;

            Vector3 tangentVelocity = Vector3.ProjectOnPlane(velocity, up);
            Vector3 side;
            if (closestTime > 0.5f && tangentVelocity.sqrMagnitude > Mathf.Max(1f, 0.25f * velocity.sqrMagnitude))
            {
                side = Vector3.Cross(up, tangentVelocity).normalized;
                float miss = Vector3.Dot(offset, side);
                if (Mathf.Abs(miss) < 0.5f) miss = Vector3.Dot(pole, side);
                if (miss < 0f) side = -side;
            }
            else
            {
                side = Vector3.ProjectOnPlane(offset, up).normalized;
                if (side.sqrMagnitude < 0.5f) side = Vector3.ProjectOnPlane(pole, up).normalized;
                if (side.sqrMagnitude < 0.5f)
                    side = Vector3.Cross(up, Mathf.Abs(up.x) < 0.8f ? Vector3.right : Vector3.forward).normalized;
            }
            float time = Mathf.Max(1.5f, closestTime);
            Vector3 turn = side * (4f * gap / (time*time) + 0.45f * gap / time);
            // The ambient current can push a yielding body back towards the other.
            // Reserve braking room along their separation while allowing the pass.
            if (distance > 0.01f)
            {
                Vector3 away = Vector3.ProjectOnPlane(offset / distance, up);
                float room = Mathf.Max(0f, distance - combinedRadius - 10f);
                float safeClosing = Mathf.Sqrt(3f * room * away.magnitude);
                float brake = approach / distance - safeClosing;
                if (brake > 0f && away.sqrMagnitude > 0.01f)
                    turn += away * (brake / away.sqrMagnitude);
            }
            return Vector3.ClampMagnitude(turn, MaxAcceleration);
        }
    }
}
