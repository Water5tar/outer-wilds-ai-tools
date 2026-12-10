using System;
using Input = OuterWildsInput;

internal class CruiseStartFixture
{
    static void Check(string scenario)
    {
        long now=0, firstPress=-1;
        int presses=0, turns=0;
        bool rejected=false;
        try
        {
            Input.DriveCruise(delegate {
                now+=100;
                float angle=scenario=="turn"?Math.Max(0f,125f-now*.02f):scenario=="stuck"?60f:135f;
                bool oldAlignment=(scenario=="turn" || scenario=="stuck") && angle>25;
                return new Input.RouteReading {cockpit=true,angle=angle,reason=oldAlignment?5:0,
                    flying=presses==1 && scenario!="no-ack"};
            },delegate {presses++;firstPress=now;},delegate {turns++;},delegate {return now;});
        }
        catch(InvalidOperationException) {rejected=true;}
        bool ok=scenario=="clear"?(!rejected && firstPress==100 && turns==0):
            scenario=="turn"?(!rejected && presses==1 && turns>0 && now<5500):
            scenario=="no-ack"?(rejected && presses==1 && now<=1400):
            rejected && presses==0 && now<=2400;
        if(!ok) throw new Exception(scenario+" "+presses+" "+turns+" "+now);
    }
    static void Main()
    {
        foreach(var sample in new[]{"clear","turn","no-ack","stuck"}) Check(sample);
    }
}
