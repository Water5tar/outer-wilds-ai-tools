using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class AirMotion
    {
        [Serializable] internal sealed class Reading
        {
            public string state;
            public int frame;
            public Vector3 velocity, freeAcceleration, normal;
            public float clearance, approach, thrust;
        }

        private readonly RaycastHit[] hits = new RaycastHit[24];

        internal Reading Read()
        {
            var p=Locator.GetPlayerController();
            var body=Locator.GetPlayerBody();
            var cam=Locator.GetPlayerCamera();
            if (p==null || body==null || cam==null || Locator.GetActiveCamera()!=cam ||
                !p.isActiveAndEnabled || p.IsGrounded() || !PlayerState.IsWearingSuit() ||
                PlayerState.IsDead() || PlayerState.IsAttached() || PlayerState.IsInsideShip() ||
                !OWInput.IsInputMode(InputMode.Character)) return null;
            var fluid=body.GetAttachedFluidDetector();
            if (PlayerState.IsCameraUnderwater() || (fluid!=null && fluid.InFluidType(FluidVolume.Type.WATER))) return null;
            var read=new Reading {state="no_surface"};
            // Only the nearest solid under the crosshair can provide the visual reference.
            int count=Physics.RaycastNonAlloc(cam.transform.position,cam.transform.forward,hits,45f,
                        OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if (count==hits.Length) return read;
            int nearest=-1;
            for (int i=0;i<count;i++)
                if (!hits[i].collider.transform.IsChildOf(body.transform) &&
                    (nearest<0 || hits[i].distance<hits[nearest].distance)) nearest=i;
            if (nearest<0) return read;
            var hit=hits[nearest];
            var surface=hit.collider.GetComponentInParent<OWRigidbody>();
            if (surface==null || surface==body) return read;
            var forces=body.GetAttachedForceDetector();
            if (forces==null) return read;
            var position=body.GetWorldCenterOfMass();
            var relative=body.GetVelocity()-surface.GetPointVelocity(position);
            var acceleration=forces.GetForceAcceleration()-surface.GetPointAcceleration(position)
                             -2f*Vector3.Cross(surface.GetAngularVelocity(),relative);
            var t=body.transform;
            read.state="surface";
            read.frame=surface.GetInstanceID();
            read.velocity=t.InverseTransformDirection(relative);
            read.normal=t.InverseTransformDirection(hit.normal);
            read.freeAcceleration=t.InverseTransformDirection(acceleration);
            read.clearance=Mathf.Max(0f,Vector3.Dot(position-hit.point,hit.normal));
            read.approach=-Vector3.Dot(relative,hit.normal);
            var pack=p.GetComponent<PlayerResources>();
            var jets=p.GetComponent<JetpackThrusterModel>();
            if (pack!=null && jets!=null && pack.IsJetpackUsable())
                read.thrust=jets.GetMaxTranslationalThrust();
            return read;
        }
    }
}
