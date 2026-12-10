using System;
using R = LocalOuterWildsControl.FlightRules;

internal class FlightRouteProbe
{
    static int Assess(bool low,int obstruction)
    {
        return R.Decide(true,true,low,true,obstruction);
    }
    static bool Test(string test)
    {
        switch (test)
        {
            case "height":
                return !R.HighEnough(419.9f,false) && !R.HighEnough(800f,true) && R.HighEnough(420f,false)
                    && R.LiftStroke(420,80,false)==-1 && R.LiftStroke(425,18,false)==2
                    && R.LiftStroke(425,-12,false)==1 && R.LiftStroke(425,10,true)!=2;
            case "low":
                return Assess(true,0)==R.Low && R.Decide(false,true,false,true,0)==R.View &&
                    R.Decide(true,false,false,true,0)==R.Unknown && R.Decide(true,true,false,false,0)==R.Lock;
            case "departure":
                return R.NeedsDeparture(434,10,-.68f,true) && R.NeedsDeparture(410,-23,.55f,false) &&
                    !R.NeedsDeparture(1700,28,-.1f,true) && !R.NeedsDeparture(460,42,.7f,false) &&
                    !R.NeedsDeparture(434,10,.11f,false);
            case "blocked":
                return R.Intersects(200,35*35,1000,35) && R.Intersects(1010,0,1000,35) &&
                    Assess(false,R.Body)==R.Body && Assess(false,R.Sun)==R.Sun && Assess(false,R.Terrain)==R.Terrain;
            case "wedged":
                float stalled=0f;
                for(int i=0;i<90;i++) if(R.StalledApproach(.1f,5f,1f/60,ref stalled))return false;
                if(R.StalledApproach(3f,5f,1f/60,ref stalled) || stalled!=0f)return false;
                for(int i=0;i<125;i++) R.StalledApproach(0f,4f,1f/60,ref stalled);
                return stalled>=2f && !R.StalledApproach(.03f,.1f,.1f,ref stalled);
            case "approach":
                return !R.WarnOnApproach(true,false,90) && !R.WarnOnApproach(false,false,0) &&
                    !R.WarnOnApproach(false,false,-12) && R.WarnOnApproach(false,false,4) && R.WarnOnApproach(false,true,0);
            case "clear":
                return !R.Intersects(200,36*36,1000,35) && !R.Intersects(-50,0,1000,35) &&
                    !R.Intersects(1040,0,1000,35) && Assess(false,0)==R.Clear;
            default:return false;
        }
    }
    static int Main(string[] args){return Test(args[0])?0:1;}
}
