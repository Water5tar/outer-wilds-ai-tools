using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight
    {
        private bool planetLanding, surfaceConfirmed;
        private Vector3 landingRadial, landingNorth, surfaceNormalLocal;
        private float landingRadius, approachStable, nextSurfaceScan, surfaceSearchStart;
        private Autopilot stock;
        private ReferenceFrame landingFrame;

        private void StartPlanetLanding(string name)
        {
            if (active) { Stop(Cancelled); return; }
            ship=Locator.GetShipBody();
            hull=Locator.GetShipTransform();
            var known=GetComponent<KnownBodies>();
            if (!Cockpit() || ship==null || hull==null || known==null)
            {
                Stop(Observe);
                return;
            }
            landingFrame=known.GetLocked(name);
            if (landingFrame==null)
            {
                Stop(Observe);
                return;
            }
            reference=landingFrame.GetOWRigidBody();
            gear=hull.GetComponentInChildren<LandingPadManager>();
            feet=hull.GetComponentsInChildren<LandingPadSensor>();
            hullShapes=hull.GetComponentsInChildren<Collider>();
            thruster=hull.GetComponentInChildren<ThrusterModel>();
            resources=hull.GetComponentInChildren<ShipResources>();
            forces=ship.GetAttachedForceDetector();
            stock=hull.GetComponentInChildren<Autopilot>();
            Vector3 separation=ship.GetWorldCenterOfMass()-landingFrame.GetPosition();
            float apparentRadius=landingFrame.GetBracketsRadius();
            if (gear==null || thruster==null || resources==null || reference==null || reference==ship ||
                !resources.AreThrustersUsable() || gear.IsLanded() || (stock!=null && stock.IsFlyingToDestination()) ||
                apparentRadius<12f || separation.magnitude>apparentRadius+2600f || separation.sqrMagnitude<81f)
            {
                Stop(Observe);
                return;
            }

            local=reference.transform;
            Vector3 radial=separation.normalized;
            landingRadial=local.InverseTransformDirection(radial);
            Vector3 facing=Vector3.ProjectOnPlane(hull.forward,radial);
            if (facing.sqrMagnitude<0.04f) facing=Vector3.Cross(hull.right,radial);
            landingNorth=local.InverseTransformDirection(facing.normalized);
            landingRadius=apparentRadius;
            surfaceConfirmed=false;
            nextSurfaceScan=0f;
            surfaceSearchStart=0f;
            approachStable=0f;
            altitude=separation.magnitude-landingRadius;
            lateral=verticalSpeed=horizontalSpeed=bearing=distance=0f;
            rotation=translation=Vector3.zero;
            landingSpeed=0f;
            angleError=180f;
            began=Time.unscaledTime;
            planetLanding=active=true;
            Change(Climb);
            Publish();
        }

        private bool TerrainHit(Vector3 origin,Vector3 down,float meters,out RaycastHit result)
        {
            result=new RaycastHit();
            float closest=float.PositiveInfinity;
            int count=Physics.RaycastNonAlloc(origin,down,contacts,meters,
                OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            for(int i=0;i<count;i++)
            {
                var hit=contacts[i];
                if(hit.collider==null || hit.distance>=closest || hit.collider.transform.IsChildOf(hull)) continue;
                closest=hit.distance;
                result=hit;
            }
            if(result.collider==null) return false;
            var body=result.collider.GetComponentInParent<OWRigidbody>();
            return body==reference || result.collider.transform.IsChildOf(reference.transform);
        }

        private bool SurveySurface(Vector3 center,Vector3 up,Vector3 north,float shipAltitude)
        {
            Vector3 east=Vector3.Cross(up,north).normalized;
            float baseRadius=Mathf.Max(landingRadius,shipAltitude-1000f);
            float rayStart=Mathf.Min(shipAltitude+4f,baseRadius+950f);
            float rayDown=Mathf.Min(1000f,rayStart-0.4f);
            float best=float.PositiveInfinity;
            Vector3 bestPoint=Vector3.zero;
            float[] offsets={0f,-12f,12f,-22f,22f};
            foreach(float x in offsets)
            foreach(float z in offsets)
            {
                Vector3 origin=center+up*rayStart+east*x+north*z;
                RaycastHit hit;
                if (!TerrainHit(origin,-up,rayDown,out hit) || Vector3.Dot(hit.normal,up)<0.86f)
                    continue;
                float lo=0f,hi=0f;
                bool supported=true;
                Vector3[] rim={east,-east,north,-north};
                foreach (Vector3 side in rim)
                {
                    RaycastHit edge;
                    if (!TerrainHit(hit.point+side*4.7f+up*9f,-up,18f,out edge) ||
                        Vector3.Dot(edge.normal,up)<0.83f)
                    {
                        supported=false;
                        break;
                    }
                    float variation=Vector3.Dot(edge.point-hit.point,up);
                    lo=Mathf.Min(lo,variation);
                    hi=Mathf.Max(hi,variation);
                }
                if (!supported || hi-lo>3.4f) continue;
                float score=Mathf.Sqrt(x*x+z*z)+15f*(hi-lo)+12f*(1f-Vector3.Dot(hit.normal,up));
                Vector3 normal;
                if (score<best && FitsGear(hit.point,up,out normal,north))
                {
                    best=score;
                    bestPoint=hit.point;
                    surfaceNormalLocal=local.InverseTransformDirection(normal);
                }
            }
            if (best>=float.PositiveInfinity) return false;
            landingRadial=local.InverseTransformDirection((bestPoint-center).normalized);
            landingRadius=Vector3.Distance(bestPoint,center);
            surfaceConfirmed=true;
            return true;
        }

        private void PlanetTick()
        {
            if (reference==null || landingFrame==null)
            {
                Stop(Observe);
                return;
            }
            var pos=ship.GetWorldCenterOfMass();
            var center=landingFrame.GetPosition();
            Vector3 delta=pos-center;
            Vector3 up=delta.normalized;
            Vector3 north=Vector3.ProjectOnPlane(local.TransformDirection(landingNorth),up).normalized;
            float radialDistance=delta.magnitude;
            altitude=radialDistance-landingRadius;
            Vector3 velocity=ship.GetVelocity()-reference.GetPointVelocity(pos);
            verticalSpeed=Vector3.Dot(velocity,up);
            horizontalSpeed=Vector3.ProjectOnPlane(velocity,up).magnitude;
            distance+=velocity.magnitude*Time.fixedDeltaTime;
            float now=Time.unscaledTime;

            if (now>=nextSurfaceScan && !surfaceConfirmed && altitude<830f)
            {
                nextSurfaceScan=now+0.5f;
                Vector3 surveyUp=local.TransformDirection(landingRadial);
                SurveySurface(center,surveyUp,north,radialDistance);
                altitude=radialDistance-landingRadius;
            }
            Vector3 targetRadial=local.TransformDirection(landingRadial);
            Vector3 horizontalError=Vector3.ProjectOnPlane(
                center+targetRadial*radialDistance-pos,up);
            lateral=horizontalError.magnitude;
            if (phase==Climb)
            {
                bool stable=angleError<12f && Mathf.Abs(verticalSpeed)<6f;
                approachStable=stable?approachStable+Time.fixedDeltaTime:0f;
                if (approachStable>0.21f) Change(Descent);
            }
            if ((phase==Climb || phase==Descent) && altitude<150f && !gear.IsLanded()) LandingView(true);
            if (phase==Descent && gear.GetContactCount()>0)
            {
                translation=rotation=Vector3.zero;
                if(gear.IsLanded() && velocity.magnitude<2.2f && LandingView(false)) Stop(Landed);
                return;
            }

            float sink=0f;
            if (phase==Descent)
            {
                if (surfaceConfirmed)
                {
                    sink=ApproachGeometry.LandingSink(altitude);
                    if (altitude<24f && (lateral>2.3f || horizontalSpeed>3f || angleError>12f)) sink=0f;
                }
                else
                {
                    // Above the visible terrain, use the already known body's map radius.
                    sink=Mathf.Clamp((altitude-190f)*0.25f,0f,35f);
                    if (sink<0.08f && Mathf.Abs(verticalSpeed)<0.75f)
                    {
                        if (surfaceSearchStart<=0) surfaceSearchStart=now;
                        if (now-surfaceSearchStart>5f)
                        {
                            Stop(Observe);
                            return;
                        }
                    }
                }
            }
            Vector3 desiredHorizontal=Vector3.ClampMagnitude(horizontalError*0.85f,surfaceConfirmed?18f:11f);
            Vector3 desiredVelocity=desiredHorizontal-up*sink;
            Vector3 gravity=forces!=null?forces.GetForceAcceleration():-up*2f;
            Vector3 acceleration=(desiredVelocity-velocity)*2.1f-gravity;
            var landingUp=surfaceConfirmed && altitude<45f ? local.TransformDirection(surfaceNormalLocal) : up;
            ApplyFlightAxes(acceleration,Quaternion.LookRotation(Vector3.ProjectOnPlane(north,landingUp),landingUp));
            if (phase==Descent && altitude<8f && !gear.IsLanded())
                landingSpeed=Mathf.Abs(verticalSpeed);
            Publish();
        }
    }
}
