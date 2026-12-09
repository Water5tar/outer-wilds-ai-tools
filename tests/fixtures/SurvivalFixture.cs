using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    class SurvivalFixture
    {
        private static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
        public static void Main()
        {
            var watch = new SurvivalMath();
            var drift = new Vector3(3.2f, -5.1f, 6.4f);
            foreach (var lateralSpeed in new[] {1.07313919f, -1.22751415f})
            {
                var motion = new Vector2(lateralSpeed, 1.18f);
                Check(SurvivalMath.IceStick(Vector2.up, motion, true).x == 0f, "ground walk never invents strafe");
                Check(SurvivalMath.IceStick(Vector2.zero, motion, true).x == 0f, "turning in place never invents strafe");
                Check(SurvivalMath.IceStick(Vector2.left, motion, true).x < 0f, "requested left stays left");
                Check(SurvivalMath.IceStick(Vector2.right, motion, true).x > 0f, "requested right stays right");
            }
            Check(watch.CheckVitals(false,100)==null, "quiet vital signs");
            Check(watch.CheckVitals(true,100)!=null, "warning");
            Check(watch.CheckVitals(true,100)==null, "persistent warning");
            Check(watch.CheckVitals(true,99.99f)!=null, "first damage");
            watch.CheckVitals(false,99.99f);
            Check(watch.CheckVitals(true,99.99f)!=null, "warning reentry");
            var gravity = new Vector3(.4f,-2f,.2f);
            var v = drift;
            for (int i=0;i<180;i++)
                v += (SurvivalMath.Jets(v,Vector3.zero,gravity,8)*8 + gravity)*.02f;
            Check(v.magnitude < .35f,"all axes stop");
            var target = new Vector3(.6f,.8f,0)*2.2f;
            for (int i=0;i<150;i++)
                v += (SurvivalMath.Jets(v,target,gravity,8)*8 + gravity)*.02f;
            Check((v-target).magnitude<.05f,"pitched aim");
            foreach (float dt in new[] {.016f,.033f,.04f})
            {
                Vector2 speed = Vector2.zero;
                // Two uninterrupted forward inputs, then a tool change while the incline keeps accelerating.
                for (int f=0; f<6f/dt; f++)
                {
                    bool forward = f*dt < 2.3f;
                    var command = SurvivalMath.IceStick(forward ? Vector2.up : Vector2.zero, speed);
                    speed += (command*12f + new Vector2(1f,7f))*dt;
                    Check(speed.magnitude<2.8f,"repeated forward and photo on slope");
                }
                Check(speed.magnitude<.5f,"coasting stopped");
            }
            foreach(float observed in new[] {5.267f,8.724f,14.467f,18.621f})
                Check(SurvivalMath.IceStick(Vector2.up,Vector2.up*observed).y<-.99f,"overspeed even on W");
            Check(SurvivalMath.OnlyBraking(Vector2.down,Vector2.up*5),"brake at edge");
            Check(!SurvivalMath.OnlyBraking(Vector2.right,Vector2.up*5),"sideways still surveyed");
            Check(!SurvivalMath.OnlyBraking(Vector2.down,Vector2.up*.2f),"cannot reverse through lip");
        }
    }
}
