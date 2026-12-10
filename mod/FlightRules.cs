using System;

namespace LocalOuterWildsControl
{
    // Distances are measured from the outside of the body's envelope, in metres.
    internal static class FlightRules
    {
        internal const float LaunchHeight=420f, MinimumHeight=300f;
        internal const int Clear=0, Low=1, Body=2, Sun=3, Terrain=4, Align=5, Lock=6, View=7, Unknown=8;
        internal static bool HighEnough(float clearance,bool inAir)
        {
            return !inAir && clearance>=LaunchHeight && !float.IsInfinity(clearance);
        }
        internal static int LiftStroke(float margin,float outward,bool air)
        {
            if(HighEnough(margin,air) && outward>=-2f && outward<=18f)return 2;
            float desired=(float)Math.Sqrt(2f*12f*Math.Max(0f,LaunchHeight+22f-margin));
            desired=Math.Max(10f,Math.Min(72f,desired));
            if(outward>desired+4f)return -1;
            return outward<desired-3f?1:0;
        }
        internal const int Departure=9;
        internal static bool NeedsDeparture(float margin,float outward,float elevation,bool departureBodyBlocks)
        {
            return margin>=MinimumHeight && margin<1400f && ((departureBodyBlocks && elevation<.28f) || outward< -12f);
        }
        internal static bool Intersects(float along,float offsetSquared,float length,float radius)
        {
            if (length<=0f || offsetSquared>radius*radius) return false;
            float half=(float)Math.Sqrt(Math.Max(0f,radius*radius-offsetSquared));
            return along+half>=0f && along-half<=length;
        }
        internal static bool StalledApproach(float relativeSpeed,float requestedSpeed,float dt,ref float elapsed)
        {
            elapsed=relativeSpeed<.65f && requestedSpeed>1.5f ? elapsed+dt : 0f;
            return elapsed>=2f;
        }
        internal static int Decide(bool cockpit,bool valid,bool low,bool lockable,int obstruction)
        {
            if (!cockpit) return View;
            if (!valid) return Unknown;
            if (low) return Low;
            if (!lockable) return Lock;
            if (obstruction!=Clear) return obstruction;
            return Clear;
        }
        internal static bool WarnOnApproach(bool landed,bool flying,float closingSpeed)
        {
            return !landed && (flying || closingSpeed>3f);
        }
        internal static string Message(int reason,int side,float height,float angle)
        {
            string where=new[]{"正前方","左前方","右前方","上方","下方"}[Math.Max(0,Math.Min(4,side))];
            switch(reason)
            {
                case Low: return "仍在近地层或大气中，先继续向上拉升。当前安全余量约 "+Math.Max(0f,height).ToString("F0")+" 米。";
                case Body: case Sun: case Terrain:
                    return where+"有"+(reason==Sun?"太阳":reason==Body?"星体":"地形")+"挡路，先手动绕开，再从驾驶舱复查航线。";
                case Align: return "目标在"+where+"方向，船头相差 "+angle.ToString("F0")+" 度。先转向目标标记。";
                case Lock: return "先在地图或驾驶舱锁定可自动驾驶的目标，再回驾驶舱看路。";
                case Departure: return "航线贴近出发星球，先向外爬升并沿星球侧面拉开。";
                case View: return "先回正驾驶视角，看清目标和航线。";
                case Clear: return "到锁定目标的航线净空，可以启动巡航。";
                default: return "航线读数尚未就绪，请看驾驶舱后再试。";
            }
        }
    }
}
