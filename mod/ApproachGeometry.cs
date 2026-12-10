using UnityEngine;

namespace LocalOuterWildsControl
{
    internal static class ApproachGeometry
    {
        internal static bool BoardingOutOfReach(float initial,float range,float outward)
        {
            return range>Mathf.Max(16f,initial+4f) && outward>2f;
        }
        internal static Vector3 BoardingAcceleration(Vector3 across,float lift,Vector3 shipUp,Vector3 velocity,Vector3 gravity)
        {
            var target=across+shipUp*(across.magnitude>2.5f?Mathf.Min(0f,lift):lift);
            var desired=Vector3.ClampMagnitude(target*1.7f,5f);
            return (desired-velocity)*2.7f-gravity;
        }
        internal static bool ShortHopFits(float span,float rise)
        {
            return span<=1.8f && rise<=.48f && rise>=-.55f;
        }
        // A short pass to either side of a prop still belongs to the same straight walk.
        // A doorway across the room or a route that doubles back needs its own heading.
        internal static bool LocalWaypoint(Vector3 from,Vector3 goal,Vector3 waypoint,Vector3 up)
        {
            var line=Vector3.ProjectOnPlane(goal-from,up);
            var offset=Vector3.ProjectOnPlane(waypoint-from,up);
            float length=line.magnitude;
            if(length<.25f) return offset.magnitude<1f;
            var ahead=line/length;
            float along=Vector3.Dot(offset,ahead);
            float side=(offset-ahead*along).magnitude;
            return along>=-.85f && along<=length+.85f && side<=Mathf.Clamp(length*.28f,1.35f,2.5f);
        }

        internal static Vector2 GroundAxes(float side,float forward,float travelAngle,float gazeError,
                                           float strength,bool followGoal)
        {
            float throttle=HeadingThrottle(followGoal?gazeError:travelAngle)*Mathf.Clamp01(strength);
            if(followGoal) return Vector2.ClampMagnitude(new Vector2(side,forward),1f)*throttle;
            forward=Mathf.Max(0f,forward);
            return new Vector2(Mathf.Clamp(side,-.12f*forward,.12f*forward),forward)*throttle;
        }

        internal static float PassSpeed(float speed,Vector3 travel,Vector3 bearing,Vector3 up)
        {
            // A fast step very close to the point would sweep it across the screen.
            // Limit only the component across the line of sight; straight travel keeps its speed.
            float across=Mathf.Abs(Vector3.Dot(travel.normalized,Vector3.Cross(up,bearing.normalized)));
            if(across<.08f) return speed;
            return Mathf.Min(speed,Mathf.Max(.55f,bearing.magnitude*.43f)/across);
        }

        internal static float BearingRate(Vector3 bearing,Vector3 velocity,Vector3 up)
        {
            if(bearing.sqrMagnitude<.25f) return 0f;
            return Mathf.Clamp(Vector3.Dot(Vector3.Cross(bearing,-velocity),up)/bearing.sqrMagnitude*Mathf.Rad2Deg,-42f,42f);
        }
        internal static bool AlreadyAligned(float yaw,float targetPitch,float currentPitch)
        {
            return Mathf.Abs(yaw)<.8f && Mathf.Abs(targetPitch-currentPitch)<1.5f;
        }

        internal static float WalkingTurnLimit(float angle)
        {
            return Mathf.Lerp(50f,132f,Mathf.InverseLerp(24f,80f,Mathf.Abs(angle)));
        }

        internal static bool FocusElevationAllowed(float elevation,float limit)
        {
            return Mathf.Abs(elevation)<=Mathf.Min(68f,limit);
        }

        internal static bool LandingViewMatches(bool requested,bool current)
        {
            return requested==current;
        }

        // Height is measured at the ship center. Finish braking above the legs.
        internal static float LandingSink(float height)
        {
            return Mathf.Clamp(11f+(height-15f)*.35f,11f,24f);
        }

        internal static bool LiftFinished(bool attachedBefore,bool attachedNow,bool ready)
        {
            return attachedBefore && !attachedNow && ready;
        }

        internal static bool ExactFooting(bool clearGround,bool inspecting,bool crystal)
        {
            return clearGround && (!inspecting || crystal);
        }

        internal static bool Stopped(float speed,bool touchdown)
        {
            return speed<(touchdown ? 3.1f : .72f);
        }

        internal static float WalkSpeed(float remaining)
        {
            // Leave enough room for the native ground friction and one input frame.
            return Mathf.Min(5.6f,Mathf.Sqrt(32f*Mathf.Max(0f,remaining-.24f)));
        }

        internal static float HeadingThrottle(float degrees)
        {
            return Mathf.SmoothStep(1f,0f,Mathf.InverseLerp(9f,38f,Mathf.Abs(degrees)));
        }

        internal static bool Walkable(Vector3 normal,Vector3 localUp)
        {
            return Vector3.Dot(normal,localUp)>.59f;
        }

        internal static bool ForegroundBreak(float center,float neighbor)
        {
            return neighbor>0 && center-neighbor>23f && neighbor<.65f*center;
        }

        internal static void SurfaceAxes(Vector3 forward,Vector3 right,Vector3 normal,out Vector3 along,out Vector3 across)
        {
            along=Vector3.ProjectOnPlane(forward,normal);
            across=Vector3.ProjectOnPlane(right,normal);
            if(along.sqrMagnitude>=across.sqrMagnitude)
            {along.Normalize();across=Vector3.Cross(normal,along);}
            else
            {across.Normalize();along=Vector3.Cross(across,normal);}
        }

        internal static float TransitClearance(float room)
        {
            if(room<2.65f) return Mathf.Min(Mathf.Max(0f,room-.12f),Mathf.Clamp(room*.22f,.25f,.5f));
            return Mathf.Min(2f,room-.2f);
        }

        internal static float CeilingThrust(float request,float rising,float room,float thrust,float gravityUp,float dt)
        {
            if(rising>0)
            {
                float brake=Mathf.Max(.1f,thrust-gravityUp);
                float stopping=rising*dt*2f+rising*rising/(2f*brake);
                if(room-.12f<stopping) return -thrust;
            }
            return room<.22f && rising>-.8f ? Mathf.Min(request,0f) : request;
        }

        internal static float SideScore(float free,float onward,bool continuing)
        {
            if(free<1.25f || onward<.4f) return 0f;
            return free+onward+(continuing?.8f:0f);
        }
    }
}
