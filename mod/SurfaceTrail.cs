using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private const string TrailChannel="Local\\CodexOuterWildsTrail";
        private const int TrailCapacity=2048;
        private MemoryMappedFile trailMap;
        private MemoryMappedViewAccessor trailBox;
        private Transform trailFrame;
        private long trailCommand;
        private int trailSequence, trailIndex;
        private bool trailPlaying;
        private readonly List<Vector3> trailPoints=new List<Vector3>();

        private void OpenTrail()
        {
            trailMap=MemoryMappedFile.CreateOrOpen(TrailChannel,128+TrailCapacity*12);
            trailBox=trailMap.CreateViewAccessor();
            trailCommand=trailBox.ReadInt64(0);
        }

        private void CloseTrail()
        {
            if (trailBox!=null) trailBox.Dispose();
            if (trailMap!=null) trailMap.Dispose();
        }

        private void PollTrail()
        {
            var avatar=Locator.GetPlayerController();
            bool available=avatar!=null && Ready();
            long id=trailBox.ReadInt64(0);
            if (id!=trailCommand && (id&1)==0)
            {
                int action=trailBox.ReadInt32(8), count=trailBox.ReadInt32(12);
                if (id==trailBox.ReadInt64(0))
                {
                    trailCommand=id;
                    if (available && avatar.IsGrounded())
                    {
                        var ground=avatar.GetGroundBody();
                        if (ground!=null) trailFrame=ground.transform;
                        if (action==2 && trailFrame!=null && count>=2 && count<=TrailCapacity)
                            FollowTrail(count,id,avatar);
                    }
                    trailBox.Write(16,trailCommand);
                }
            }
            trailBox.Write(32,++trailSequence);
            trailBox.Write(36,available && trailFrame!=null?1:0);
            if (available && trailFrame!=null)
            {
                Vector3 position=trailFrame.InverseTransformPoint(avatar.transform.position);
                Vector3 facing=trailFrame.InverseTransformDirection(avatar.transform.forward);
                for (int j=0;j<3;j++)
                {
                    trailBox.Write(40+j*4,position[j]);
                    trailBox.Write(52+j*4,facing[j]);
                }
                trailBox.Write(64,avatar.IsGrounded()?1:0);
            }
            trailBox.Write(68,trailPlaying?phase:0);
            trailBox.Write(72,trailIndex);
            trailBox.Write(76,++trailSequence);
        }

        private void FollowTrail(int count,long id,PlayerCharacterController avatar)
        {
            trailPoints.Clear();
            for (int i=0;i<count;i++)
            {
                int index=128+i*12;
                var p=new Vector3(trailBox.ReadSingle(index),trailBox.ReadSingle(index+4),trailBox.ReadSingle(index+8));
                if (float.IsNaN(p.sqrMagnitude) || p.sqrMagnitude>100000000f ||
                    (i>0 && (trailPoints[i-1]-p).sqrMagnitude>36f)) return;
                trailPoints.Add(p);
            }
            if (id!=trailBox.ReadInt64(0) ||
                Vector3.Distance(trailFrame.TransformPoint(trailPoints[0]),avatar.transform.position)>2.5f) return;
            StartPath(3,0.5f,0.5f,105f,0f);
            trailPlaying=flow;
            trailIndex=1;
            move=Vector2.zero;
        }

        private bool SetTrailHeading()
        {
            Vector3 position=player.transform.position;
            Vector3 target=trailFrame.TransformPoint(trailPoints[trailIndex]);
            Vector3 offset=Vector3.ProjectOnPlane(target-position,up);
            while (trailIndex<trailPoints.Count-1 && offset.magnitude<1.20f)
            {
                target=trailFrame.TransformPoint(trailPoints[++trailIndex]);
                offset=Vector3.ProjectOnPlane(target-position,up);
            }
            if (trailIndex==trailPoints.Count-1 && offset.magnitude<0.85f) return false;
            Vector3 heading=offset.normalized;
            if (heading.sqrMagnitude>0.5f) flowHeading=baseFrame.InverseTransformDirection(heading);
            return true;
        }
    }
}
