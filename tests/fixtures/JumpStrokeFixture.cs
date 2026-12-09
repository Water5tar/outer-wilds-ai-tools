using System;
using System.Collections.Generic;

internal static class JumpStrokeFixture
{
    private static void Check(bool value) { if (!value) throw new Exception("Jump input sequence"); }
    public static void Main()
    {
        var trace=new List<string>();
        var held=new HashSet<string>();
        Action<string,bool> key=delegate(string name,bool down) {
            Check(down ? held.Add(name) : held.Remove(name));
            trace.Add(name+(down?"+":"-"));
        };
        var jump=new OuterWildsInput.JumpStroke(13);
        for(int i=0;i<8;i++) jump.Step(.05,false,true,true,i,0,key);
        jump.Step(.05,false,false,true,8,.1,key);
        jump.Step(.05,false,false,true,9,.2,key);
        Check(String.Join(",",trace)=="SP+,SP-,W+,SHIFT+,SP+");
        for(int i=0;i<300;i++) Check(jump.Step(1,true,false,false,10+i,0,key)==null);
        Check(held.SetEquals(new[]{"SP","SHIFT","W"}));
        for(int i=0;i<20;i++) jump.Step(.05,false,false,true,310+i,2+i*.4,key);
        Check(trace.Count==5);
        jump.Step(.05,false,false,true,331,12.8,key);
        Check(held.Count==0);
        Check(jump.Step(.05,false,true,true,332,13,key)=="landed");
        var stalled=new OuterWildsInput.JumpStroke(2);
        string end=null;
        for(int i=0;i<30 && end==null;i++) end=stalled.Step(.05,false,true,true,i,0,key);
        Check(end=="inspect");
    }
}
