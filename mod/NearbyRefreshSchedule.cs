namespace LocalOuterWildsControl
{
    internal sealed class NearbyRefreshSchedule
    {
        private float nextRefresh;
        private bool initialized, missing, emptyRetried;
        private int lastScene, lastPlayer, lastPlanet, lastSector;

        internal bool Due(float now, int scene, int player, int planet, int sectorSignature)
        {
            bool changed = !initialized || scene != lastScene || player != lastPlayer ||
                planet != lastPlanet || sectorSignature != lastSector;
            if (changed) emptyRetried = false;
            initialized = true;
            lastScene = scene;
            lastPlayer = player;
            lastPlanet = planet;
            lastSector = sectorSignature;
            return changed || missing || now >= nextRefresh;
        }

        internal void Refreshed(float now, bool anyEmpty)
        {
            // Give a loading category one early retry. An empty category can also be normal.
            nextRefresh = now + (anyEmpty && !emptyRetried ? 0.5f : 5.0f);
            emptyRetried = anyEmpty;
            missing = false;
        }

        internal void DestroyedEntry() { missing = true; }
    }
}
