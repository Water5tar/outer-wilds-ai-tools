using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private const int FirstAngle=-112, AngleStep=16, ProbeCount=15, Preview=13;
        private const int Fork=8, FamiliarExit=9;
        private readonly int[] corridorLengths=new int[ProbeCount];
        private readonly bool[] forwardCorridors=new bool[ProbeCount];
        private readonly List<Vector3> bendRoute=new List<Vector3>(Preview);
        private readonly List<Vector3> bestBend=new List<Vector3>(Preview);
        private struct Visit
        {
            internal Vector3 Position;
            internal int Step;
        }
        private readonly Dictionary<Transform,Dictionary<Vector3Int,Visit>> visitedGround =
            new Dictionary<Transform,Dictionary<Vector3Int,Visit>>();
        private PlayerCharacterController visitPlayer;
        private Transform lastVisitFrame;
        private Vector3 lastVisit;
        private float nextVisitSample;
        private int visitStep;
        private MemoryMappedFile exploreMap;
        private MemoryMappedViewAccessor exploreBox;
        private bool exploring, assessInitialBearing;
        private int forkFrames, exploreSequence, repeatedSteps;
        private float commitmentUntil, forkLeft, forkRight;

        private void OpenExplore()
        {
            exploreMap=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsExplore",64);
            exploreBox=exploreMap.CreateViewAccessor();
        }

        private void CloseExplore()
        {
            if (exploreBox!=null) exploreBox.Dispose();
            if (exploreMap!=null) exploreMap.Dispose();
        }

        private void StartExplore(bool choosingBranch)
        {
            commitmentUntil=choosingBranch?5.5f:3f;
            forkFrames=repeatedSteps=0;
            assessInitialBearing=!choosingBranch;
            forkLeft=forkRight=0f;
            SetPhase(2,"Exploring nearby terrain");
            PublishExplore(2);
        }

        private void ChangeExploreBearing(float x,float y)
        {
            if (!(x>0.015f && x<0.985f && y>0.02f && y<0.98f)) return;
            Vector3 heading=Vector3.ProjectOnPlane(view.ViewportPointToRay(new Vector3(x,1f-y,0)).direction,up).normalized;
            if (heading.sqrMagnitude<0.5f) return;
            flowHeading=baseFrame.InverseTransformDirection(heading);
            assessInitialBearing=false;
            commitmentUntil=flowDistance+5.5f;
            forkFrames=repeatedSteps=0;
            nextScan=0f;
            SetPhase(2,"Continuing along selected branch");
        }

        private int ProbeCorridor(Vector3 from,Vector3 direction,int limit,List<Vector3> result)
        {
            result.Clear();
            Vector3 previous=from;
            for (int i=0;i<limit;i++)
            {
                Vector3 floor;
                if (!ProbeFloor(previous+direction*ProbeStep,out floor)) break;
                float drop=Vector3.Dot(previous-floor,up);
                Vector3 sweptEnd=drop>0.46f?floor+up*drop:floor;
                if (!StepAllowed(previous,sweptEnd)) break;
                result.Add(baseFrame.InverseTransformPoint(floor));
                previous=floor;
            }
            return result.Count;
        }

        private static Vector3Int VisitCell(Vector3 point)
        {
            return new Vector3Int(Mathf.FloorToInt(point.x),Mathf.FloorToInt(point.y),Mathf.FloorToInt(point.z));
        }

        private void RememberCurrentGround()
        {
            if (Time.unscaledTime<nextVisitSample || !Ready()) return;
            nextVisitSample=Time.unscaledTime+0.16f;
            var current=Locator.GetPlayerController();
            if (current==null || !current.IsGrounded()) return;
            if (current!=visitPlayer)
            {
                visitPlayer=current;
                visitedGround.Clear();
                lastVisitFrame=null;
                visitStep=0;
            }
            var body=current.GetGroundBody();
            if (body==null) return;
            Transform frame=body.transform;
            Vector3 center=current.transform.position;
            Vector3 vertical=current.transform.up;
            Vector3 foot=center+vertical*Vector3.Dot(current.GetGroundContactPoint()-center,vertical);
            Vector3 local=frame.InverseTransformPoint(foot);
            if (frame==lastVisitFrame && (lastVisit-local).sqrMagnitude<0.64f) return;
            lastVisitFrame=frame;
            lastVisit=local;
            visitStep++;
            Dictionary<Vector3Int,Visit> cells;
            if (!visitedGround.TryGetValue(frame,out cells))
            {
                cells=new Dictionary<Vector3Int,Visit>();
                visitedGround.Add(frame,cells);
            }
            if (exploring && flowDistance>=commitmentUntil)
            {
                Vector3 localUp=frame.InverseTransformDirection(vertical);
                repeatedSteps=PreviouslyWalked(cells,local,localUp)?repeatedSteps+1:0;
            }
            Vector3Int index=VisitCell(local);
            if (!cells.ContainsKey(index)) cells.Add(index,new Visit{Position=local,Step=visitStep});
        }

        private bool PreviouslyWalked(Dictionary<Vector3Int,Visit> cells,Vector3 local,Vector3 localUp)
        {
            if (cells==null) return false;
            Vector3Int center=VisitCell(local);
            for (int x=-2;x<=2;x++)
            for (int y=-2;y<=2;y++)
            for (int z=-2;z<=2;z++)
            {
                Visit visit;
                if (!cells.TryGetValue(center+new Vector3Int(x,y,z),out visit) || visitStep-visit.Step<5) continue;
                Vector3 offset=visit.Position-local;
                float vertical=Vector3.Dot(offset,localUp);
                if (Mathf.Abs(vertical)<0.85f && offset.sqrMagnitude-vertical*vertical<4.84f) return true;
            }
            return false;
        }

        private float Novelty(Dictionary<Vector3Int,Visit> cells,List<Vector3> path,Vector3 localUp)
        {
            int count=Mathf.Min(path.Count,6), novel=0;
            for (int i=path.Count-count;i<path.Count;i++)
                if (!PreviouslyWalked(cells,path[i],localUp)) novel++;
            return count==0?0f:(float)novel/count;
        }

        private bool FindExploreRoute(Vector3 start)
        {
            long began=Stopwatch.GetTimestamp();
            if (repeatedSteps>=4)
            {
                Finish(FamiliarExit,"Observe: returning to already explored ground");
                return true;
            }
            Dictionary<Vector3Int,Visit> history;
            visitedGround.TryGetValue(baseFrame,out history);
            Vector3 localUp=baseFrame.InverseTransformDirection(up);
            Vector3 chosen=Vector3.ProjectOnPlane(baseFrame.TransformDirection(flowHeading),up).normalized;
            if (assessInitialBearing)
            {
                assessInitialBearing=false;
                // Reject the same corridor before scoring alternatives alongside it.
                if (ProbeCorridor(start,chosen,9,probeRoute)>=6 && Novelty(history,probeRoute,localUp)<=0.34f)
                {
                    Finish(FamiliarExit,"Observe: selected direction leads back");
                    return true;
                }
            }
            Vector3 heading=flowDistance<commitmentUntil?chosen:Vector3.Slerp(flowDirection,chosen,0.25f);
            Vector3 cameraForward=Vector3.ProjectOnPlane(view.transform.forward,up).normalized;
            bool committed=flowDistance<commitmentUntil;
            bestRoute.Clear();
            float bestScore=float.NegativeInfinity;
            int bestAngle=0;
            bool foundWalkable=false;
            for (int i=0;i<ProbeCount;i++)
            {
                int angle=FirstAngle+i*AngleStep;
                forwardCorridors[i]=false;
                corridorLengths[i]=0;
                if (committed && Mathf.Abs(angle)>48) continue;
                Vector3 direction=Quaternion.AngleAxis(angle,up)*heading;
                int count=ProbeCorridor(start,direction,Preview,probeRoute);
                corridorLengths[i]=count;
                if (count<2) continue;
                foundWalkable=true;

                // Explore around the corner from the last place that supports a footstep.
                if (count>=4 && count<10 && Mathf.Abs(angle)<=80)
                {
                    Vector3 end=baseFrame.TransformPoint(probeRoute[count-1]);
                    bestBend.Clear();
                    for (int turn=-55;turn<=55;turn+=110)
                    {
                        var further=Quaternion.AngleAxis(turn,up)*direction;
                        if (ProbeCorridor(end,further,Preview-count,bendRoute)>bestBend.Count)
                        {
                            bestBend.Clear();
                            bestBend.AddRange(bendRoute);
                        }
                    }
                    probeRoute.AddRange(bestBend);
                }

                float novelty=Novelty(history,probeRoute,localUp);
                forwardCorridors[i]=count>=8 && Vector3.Dot(direction,flowDirection)>0.29f && novelty>=0.67f;
                if (!committed && novelty<0.34f) continue;
                float score=probeRoute.Count*ProbeStep*0.82f
                    - Mathf.Abs(angle)*(committed?0.069f:0.036f)
                    - (1f-novelty)*(committed?1.0f:6.0f)
                    + Vector3.Dot(direction,flowDirection)*0.42f;
                if (score<=bestScore) continue;
                bestScore=score;
                bestAngle=angle;
                bestRoute.Clear();
                bestRoute.AddRange(probeRoute);
            }

            solvingMs=(int)((Stopwatch.GetTimestamp()-began)*1000.0/Stopwatch.Frequency);
            mailbox.Write(36,solvingMs);
            if (!committed && foundWalkable && bestRoute.Count==0)
            {
                Finish(FamiliarExit,"Observe: only familiar ground ahead");
                return true;
            }
            int left,right;
            if (!committed && TryGetFork(out left,out right))
            {
                forkLeft=Vector3.SignedAngle(cameraForward,Quaternion.AngleAxis(left,up)*heading,up);
                forkRight=Vector3.SignedAngle(cameraForward,Quaternion.AngleAxis(right,up)*heading,up);
                if (++forkFrames>=2)
                {
                    Finish(Fork,"Choose a branch");
                    return true;
                }
            }
            else
            {
                forkFrames=0;
                forkLeft=forkRight=0f;
            }

            if (bestRoute.Count>0)
            {
                flowRoute.Clear();
                flowRoute.AddRange(bestRoute);
                flowIndex=0;
                replans++;
                if (!committed || Mathf.Abs(bestAngle)>32)
                {
                    Vector3 next=baseFrame.TransformPoint(bestRoute[Mathf.Min(4,bestRoute.Count-1)])-start;
                    Vector3 direction=Vector3.ProjectOnPlane(next,up).normalized;
                    flowHeading=Vector3.Slerp(flowHeading,baseFrame.InverseTransformDirection(direction),0.46f);
                }
            }
            PublishExplore(2);
            return false;
        }

        private bool TryGetFork(out int left,out int right)
        {
            left=right=0;
            for (int first=1;first<ProbeCount-4;first++)
            {
                if (!forwardCorridors[first] || !forwardCorridors[first+1]) continue;
                for (int second=first+4;second<ProbeCount-1;second++)
                {
                    if (!forwardCorridors[second-1] || !forwardCorridors[second]) continue;
                    bool gap=false;
                    for (int middle=first+2;middle<second-1;middle++)
                        if (corridorLengths[middle]<=5) { gap=true; break; }
                    if (!gap) continue;
                    left=FirstAngle+AngleStep*first+AngleStep/2;
                    right=FirstAngle+AngleStep*second-AngleStep/2;
                    return true;
                }
            }
            return false;
        }

        private void PublishExplore(int status)
        {
            if (exploreBox==null) return;
            exploreBox.Write(0,++exploreSequence);
            exploreBox.Write(4,status);
            exploreBox.Write(8,forkLeft);
            exploreBox.Write(12,forkRight);
            exploreBox.Write(16,flowDistance);
            exploreBox.Write(20,flowSpeed);
            exploreBox.Write(24,longestStill);
            exploreBox.Write(28,replans);
            exploreBox.Write(32,jumps);
            exploreBox.Write(36,solvingMs);
            exploreBox.Write(40,++exploreSequence);
        }
    }
}
