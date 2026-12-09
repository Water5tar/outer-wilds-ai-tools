using System;

namespace LocalOuterWildsControl
{
    internal static class OutdoorLeapRules
    {
        internal const float FuelReserve = .28f;

        internal static bool CanLaunch(float gravity,float fuel,float range,float rise,bool rough=false,float groundSpeed=0f)
        {
            float slopeAllowance = Math.Min(12f, 1.8f + range * .55f);
            if (gravity < 1.4f || gravity >= 1.4f * 12f || fuel <= FuelReserve + .05f) return false;
            // A charged jump leaves the ground at about 6 m/s even with no jets.
            // Skip it if the existing run would carry us beyond the point on that
            // shortest possible arc. Downhill targets take longer to reach.
            float descentSpeed=(float)Math.Sqrt(Math.Max(0f,36f-2f*gravity*Math.Min(0f,rise)));
            float minimumTravel=groundSpeed*(.20f+(6f+descentSpeed)/gravity);
            return range >= Math.Max(rough ? 3.5f : 5.5f, minimumTravel+1f) && Math.Abs(rise) <= slopeAllowance;
        }

        internal static float ClimbSeconds(float gravity,float thrust,float distance)
        {
            float nominal = Math.Max(.45f, Math.Min(2.05f, .155f * gravity + .08f));
            float net = Math.Max(1f, thrust - gravity);
            float usualNet = Math.Max(1f, 23f - gravity);
            float powerScale = Math.Min(1f, (float)Math.Sqrt(usualNet / net));
            return Math.Min(nominal * powerScale, Math.Max(.16f, (distance - 2f) / 12f));
        }

        internal static bool ContinueClimb(float airborneTime,float duration,float fuel,float vertical,
            float gravity,float height,float room,float ahead,float speed)
        {
            float coastRise = Math.Max(0f, vertical) * Math.Max(0f, vertical) / (2f * gravity);
            return airborneTime < duration && fuel > FuelReserve && vertical >= 0f &&
                height + coastRise < 18f && room > coastRise + .75f &&
                ahead > Math.Max(1.8f, speed * Math.Min(1.5f, vertical / gravity + .45f));
        }

        internal static float TravelSpeed(float distance,float gravity,float duration)
        {
            // Count the unpowered part too. A low-gravity jump can spend several
            // seconds in the air after the pilot has already released thrust-up.
            float flightTime=duration+(float)Math.Sqrt(30f/gravity)+6.5f/gravity+.55f;
            return Math.Max(1.5f,Math.Min(9f,(distance-1f)/flightTime));
        }

        internal static bool Cushion(float vertical,float clearance,float gravity,float thrust)
        {
            const float safeSink = 5.6f;
            if (vertical >= -safeSink) return false;
            float net = Math.Max(1f, thrust - gravity);
            float brakeDistance = (vertical * vertical - safeSink * safeSink) / (2f * net);
            return clearance <= brakeDistance + .15f * -vertical + .35f;
        }
    }
}
