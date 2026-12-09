using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private static readonly int[] ProbeAngles = {0,-14,14,-28,28,-43,43,-60,60,-78,78,-97,97};
        private const float ProbeStep=0.61f;
        private readonly List<Vector3> flowRoute = new List<Vector3>(16);
        private readonly List<Vector3> probeRoute = new List<Vector3>(16);
        private readonly List<Vector3> bestRoute = new List<Vector3>(16);
        private bool flow, jumpHeld, jumpAirborne;
        private int flowIndex, jumpStage, jumpPressedFrame, jumpReleasedFrame, jumps, replans;
        private float flowAge, flowBudget, flowDistance, nextScan, jumpBegan, stillSince, longestStill, previousTime;
        private Vector3 previousLocal, jumpTargetLocal, flowHeading, flowDirection;
        private float flowSpeed;

        private void HookJump()
        {
            var input = typeof(OWInput);
            var keyType = typeof(IInputCommands);
            harmony.Patch(AccessTools.Method(input,"GetValue",new[] {keyType,typeof(InputMode)}),
                postfix:new HarmonyMethod(typeof(PointNavigation),"LeapThrust"));
            harmony.Patch(AccessTools.Method(input, "IsPressed", new[] {keyType, typeof(float)}),
                postfix:new HarmonyMethod(typeof(PointNavigation), "InjectJumpHeld"));
            harmony.Patch(AccessTools.Method(input, "IsNewlyPressed", new[] {keyType, typeof(InputMode)}),
                postfix:new HarmonyMethod(typeof(PointNavigation), "InjectJumpPressed"));
            harmony.Patch(AccessTools.Method(input, "IsNewlyReleased", new[] {keyType, typeof(InputMode)}),
                postfix:new HarmonyMethod(typeof(PointNavigation), "InjectJumpReleased"));
        }

        private static bool OwnJump(IInputCommands command)
        {
            return instance!=null && (instance.flow || instance.leaping || instance.approaching) && instance.Ready() && ReferenceEquals(command,InputLibrary.jump);
        }

        private static void InjectJumpHeld(IInputCommands __0, ref bool __result)
        {
            if (OwnJump(__0)) __result |= instance.leaping
                ? LeapHeld(Time.frameCount,instance.jumpPressedFrame,instance.jumpReleasedFrame) : instance.jumpHeld;
        }

        private static void InjectJumpPressed(IInputCommands __0, ref bool __result)
        {
            if (OwnJump(__0)) __result |= instance.jumpPressedFrame==Time.frameCount;
        }

        private static void InjectJumpReleased(IInputCommands __0, ref bool __result)
        {
            if (OwnJump(__0)) __result |= instance.jumpReleasedFrame==Time.frameCount;
        }

        private bool BeginFlow(float x, float y, float meters)
        {
            flowRoute.Clear();
            up=player.transform.up;
            var ray=view.ViewportPointToRay(new Vector3(x,1f-y,0));
            Vector3 heading=Vector3.ProjectOnPlane(ray.direction,up).normalized;
            if (heading.sqrMagnitude<0.5f) return false;
            flow=true;
            flowHeading=baseFrame.InverseTransformDirection(heading);
            flowDirection=heading;
            flowAge=Time.unscaledTime;
            flowBudget=Mathf.Clamp(meters>0f?meters:50f,5f,105f);
            flowDistance=0f;
            flowSpeed=0f;
            longestStill=0f;
            stillSince=-1f;
            replans=jumps=jumpStage=0;
            flowIndex=0;
            jumpPressedFrame=jumpReleasedFrame=-100;
            jumpHeld=false;
            previousLocal=baseFrame.InverseTransformPoint(player.transform.position);
            previousTime=Time.unscaledTime;
            nextScan=flowAge;
            walking=true;
            Measure(0);
            SetPhase(2,"Continuous walk");
            return true;
        }

        private void Measure(int stage)
        {
            mailbox.Write(56,flowDistance);
            mailbox.Write(60,flowSpeed);
            mailbox.Write(64,longestStill);
            mailbox.Write(68,replans);
            mailbox.Write(72,jumps);
            mailbox.Write(76,stage);
        }

        private void TrackMotion(float now)
        {
            var local=baseFrame.InverseTransformPoint(player.transform.position);
            float dt=now-previousTime;
            if (dt<0.001f) return;
            float step=Vector3.ProjectOnPlane(baseFrame.TransformDirection(local-previousLocal),up).magnitude;
            previousLocal=local;
            previousTime=now;
            flowDistance+=step;
            flowSpeed=Mathf.Lerp(flowSpeed,step/dt,Mathf.Clamp01(dt*17f));
            if (now-flowAge>0.33f && flowSpeed<0.32f)
            {
                if (stillSince<0f) stillSince=now;
                longestStill=Mathf.Max(longestStill,now-stillSince);
            }
            else stillSince=-1f;
        }

        private void DriveFlow(Vector3 heading, float strength, float cameraDown)
        {
            heading=Vector3.ProjectOnPlane(heading,up).normalized;
            if (heading.sqrMagnitude<0.5f) heading=flowDirection;
            flowDirection=Vector3.Slerp(flowDirection,heading,Mathf.Min(Time.unscaledDeltaTime*8f,1f));
            var axes=new Vector2(Vector3.Dot(flowDirection,player.transform.right),
                Vector3.Dot(flowDirection,player.transform.forward))*strength;
            move=Vector2.MoveTowards(move,axes,Time.unscaledDeltaTime*10f);
            Face(flowDirection+up*cameraDown,true,18f);
        }

        private void FlowUpdate()
        {
            float now=Time.unscaledTime;
            up=player.transform.up;
            Vector3 foot=Foot();
            TrackMotion(now);
            if (!exploring && (trailPlaying ? !SetTrailHeading() || now-flowAge>160f : flowDistance>=flowBudget || now-flowAge>32f))
            {
                Finish(3,"Pause to observe");
                return;
            }
            if (stillSince>=0f && now-stillSince>1.0f && jumpStage==0)
            {
                Finish(7,"Observe: path obstructed");
                return;
            }

            if (jumpStage==2)
            {
                if (!player.IsGrounded()) jumpAirborne=true;
                if (jumpAirborne && player.IsGrounded())
                {
                    Vector3 destination=baseFrame.TransformPoint(jumpTargetLocal);
                    if (exploring && Vector3.Dot(foot-destination,up)<-0.35f)
                    {
                        Finish(7,"Observe: jump did not reach the ledge");
                        return;
                    }
                    jumps++;
                    jumpStage=0;
                    nextScan=0f;
                    flowIndex=flowRoute.Count;
                    SetPhase(2,"Landed / moving");
                }
                else
                {
                    var dest=baseFrame.TransformPoint(jumpTargetLocal);
                    DriveFlow(dest+flowDirection*2.2f-foot,0.86f,-0.15f);
                    if (now-jumpBegan>1.65f) Finish(7,"Observe: landing uncertain");
                    Measure(2);
                    return;
                }
            }

            while (flowIndex<flowRoute.Count)
            {
                Vector3 point=baseFrame.TransformPoint(flowRoute[flowIndex]);
                if (Vector3.ProjectOnPlane(point-foot,up).magnitude>=0.95f) break;
                flowIndex++;
            }

            Vector3 landing=Vector3.zero;
            if (jumpStage==0 && player.IsGrounded() && now>=nextScan)
            {
                // Keep steering along the current corridor until a replacement is ready.
                if (exploring)
                {
                    if (FindExploreRoute(foot)) return;
                }
                else FindFlow(foot);
                nextScan=now+0.17f;
            }

            bool nearJump=jumpStage==0 && player.IsGrounded() && flowRoute.Count-flowIndex<5 &&
                (exploring || jumps<8) && JumpAhead(foot,out landing);
            if (jumpStage==1 || (nearJump && player.IsGrounded()))
            {
                if (jumpStage!=1)
                {
                    jumpStage=1;
                    jumpHeld=true;
                    jumpPressedFrame=Time.frameCount;
                    jumpTargetLocal=baseFrame.InverseTransformPoint(landing);
                    jumpBegan=now;
                    SetPhase(2,"Charging jump / moving");
                }
                landing=baseFrame.TransformPoint(jumpTargetLocal);
                float distance=Vector3.ProjectOnPlane(landing-foot,up).magnitude;
                DriveFlow(landing-foot,0.66f,-0.18f);
                if ((distance<1.24f && now-jumpBegan>0.13f) || now-jumpBegan>0.39f)
                {
                    jumpHeld=false;
                    jumpReleasedFrame=Time.frameCount;
                    jumpStage=2;
                    jumpAirborne=false;
                    jumpBegan=now;
                    SetPhase(2,"Jump / moving");
                }
                Measure(jumpStage);
                return;
            }

            if (flowIndex>=flowRoute.Count)
            {
                Finish(7,"Observe: no walkable route ahead");
                return;
            }
            int lookAhead=flowIndex;
            float previewDistanceSquared=exploring?2.1f:4.4f;
            while (lookAhead<flowRoute.Count-1 &&
                Vector3.ProjectOnPlane(baseFrame.TransformPoint(flowRoute[lookAhead])-foot,up).sqrMagnitude<previewDistanceSquared)
                lookAhead++;
            Vector3 waypoint=baseFrame.TransformPoint(flowRoute[lookAhead]);
            float clear=Vector3.ProjectOnPlane(baseFrame.TransformPoint(flowRoute[flowRoute.Count-1])-foot,up).magnitude;
            float maxPace=exploring?0.72f:trailPlaying?0.78f:1f;
            DriveFlow(waypoint-foot,Mathf.Clamp(clear*0.72f,exploring?0.27f:0.50f,maxPace),-0.15f);
            Measure(0);
        }

        private bool JumpAhead(Vector3 from, out Vector3 landing)
        {
            landing=Vector3.zero;
            if (!bridge.JumpPromptVisible()) return false;
            Vector3 heading=Vector3.ProjectOnPlane(flowDirection,up).normalized;
            float best=float.PositiveInfinity;
            int[] angles={0,-13,13,-25,25,-38,38};
            foreach (int angle in angles)
            {
                Vector3 way=Quaternion.AngleAxis(angle,up)*heading;
                RaycastHit wall;
                if (!RayHit(from+up*0.30f,way,2.5f,mask,QueryTriggerInteraction.Ignore,out wall) ||
                    Mathf.Abs(Vector3.Dot(wall.normal,up))>0.72f) continue;
                if (Vector3.Dot(wall.normal,way)>-0.48f) continue;
                RaycastHit overlook;
                if (RayHit(from+up*1.80f,way,wall.distance+1.0f,mask,
                    QueryTriggerInteraction.Ignore,out overlook)) continue;
                for (float behind=0.68f;behind<1.51f;behind+=0.36f)
                {
                    Vector3 trace=from+way*(wall.distance+behind);
                    RaycastHit hit;
                    if (!RayHit(trace+up*2.14f,-up,2.20f,groundMask,QueryTriggerInteraction.Ignore,out hit)) continue;
                    float rise=Vector3.Dot(hit.point-from,up);
                    if (rise<0.32f || rise>1.72f || Vector3.Dot(hit.normal,up)<0.57f || !ClearFeet(hit.point)) continue;
                    Vector3 beyond;
                    if (!ProbeFloor(hit.point+way*0.55f,out beyond) || !StepAllowed(hit.point,beyond)) continue;
                    float rank=wall.distance*0.14f+Mathf.Abs(angle)*0.026f + behind*0.19f;
                    if (rank<best)
                    {
                        best=rank;
                        landing=hit.point;
                    }
                }
            }
            return best<float.PositiveInfinity;
        }


        private bool ProbeFloor(Vector3 approx,out Vector3 point)
        {
            point=Vector3.zero;
            RaycastHit ground;
            float depth=exploring?1.33f:trailPlaying?2.00f:1.02f;
            if (!RayHit(approx+up*0.49f,-up,depth,groundMask,QueryTriggerInteraction.Ignore,out ground) ||
                Vector3.Dot(ground.normal,up)<0.59f || !ClearFeet(ground.point)) return false;
            point=ground.point;
            return true;
        }

        private void FindFlow(Vector3 start)
        {
            long began=Stopwatch.GetTimestamp();
            Vector3 preferred = Vector3.ProjectOnPlane(baseFrame.TransformDirection(flowHeading),up).normalized;
            Vector3 forward = Vector3.ProjectOnPlane(flowDirection,up).normalized;
            if (forward.sqrMagnitude<0.5f) forward=preferred;
            Vector3 bearing=trailPlaying?preferred:Vector3.Slerp(forward,preferred,0.25f);
            bestRoute.Clear();
            float highest=0f;
            foreach (int angle in ProbeAngles)
            {
                Vector3 heading=Quaternion.AngleAxis(angle,up)*bearing;
                probeRoute.Clear();
                Vector3 last=start;
                for (int i=0;i<13;i++)
                {
                    Vector3 candidate;
                    if (!ProbeFloor(last+heading*ProbeStep,out candidate)) break;
                    float drop=Vector3.Dot(last-candidate,up);
                    Vector3 sweptEnd=trailPlaying && drop>0.46f?candidate+up*drop:candidate;
                    if (!StepAllowed(last,sweptEnd)) break;
                    probeRoute.Add(baseFrame.InverseTransformPoint(candidate));
                    last=candidate;
                }
                if (probeRoute.Count<2) continue;
                float score=probeRoute.Count*ProbeStep*(0.79f+0.21f*Vector3.Dot(heading,preferred))
                    - Mathf.Abs(angle)*(trailPlaying?0.082f:0.038f);
                if (score>highest)
                {
                    highest=score;
                    bestRoute.Clear();
                    bestRoute.AddRange(probeRoute);
                }
                if (angle==0 && probeRoute.Count>=(trailPlaying?4:13)) break;
            }
            solvingMs=(int)((Stopwatch.GetTimestamp()-began)*1000.0/Stopwatch.Frequency);
            mailbox.Write(36,solvingMs);
            if (bestRoute.Count==0) return;
            flowRoute.Clear();
            flowRoute.AddRange(bestRoute);
            flowIndex=0;
            if (!trailPlaying && bestRoute.Count>=6)
            {
                Vector3 forwardStep=Vector3.ProjectOnPlane(baseFrame.TransformPoint(bestRoute[4])-start,up).normalized;
                flowHeading=Vector3.Slerp(flowHeading,baseFrame.InverseTransformDirection(forwardStep),0.21f);
            }
            replans++;
        }
    }
}

