using System;
using LocalOuterWildsControl;

internal static class NearbyRefreshFixture
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    public static void Main()
    {
        var cache = new NearbyRefreshSchedule();
        Check(cache.Due(0, 1, 2, 3, 0), "first scan");
        cache.Refreshed(0, false);
        Check(!cache.Due(1, 1, 2, 3, 0) && !cache.Due(4.99f, 1, 2, 3, 0), "steady cache");
        Check(cache.Due(5, 1, 2, 3, 0), "expired cache");
        cache.Refreshed(5, true);
        Check(!cache.Due(5.1f, 1, 2, 3, 0) && cache.Due(5.5f, 1, 2, 3, 0), "empty retry");
        cache.Refreshed(5.5f, true);
        Check(!cache.Due(6.5f, 1, 2, 3, 0) && cache.Due(10.5f, 1, 2, 3, 0), "empty steady state");
        cache.Refreshed(10.5f, false);
        cache.DestroyedEntry();
        cache.DestroyedEntry();
        Check(cache.Due(10.6f, 1, 2, 3, 0), "destroyed entries");
        cache.Refreshed(10.6f, false);
        Check(!cache.Due(10.7f, 1, 2, 3, 0), "one rescan");
        Check(cache.Due(10.8f, 4, 2, 3, 0), "scene changed");
        cache.Refreshed(10.8f, false);
        Check(cache.Due(10.9f, 4, 5, 3, 0), "player changed");
        cache.Refreshed(10.9f, false);
        Check(cache.Due(11, 4, 5, 0, 0), "planet changed");
        cache.Refreshed(11, true);
        Check(cache.Due(11.5f, 4, 5, 0, 0), "new context gets an empty retry");
        cache.Refreshed(11.5f, false);
        Check(cache.Due(11.6f, 4, 5, 0, 17), "sector changed");
        cache.Refreshed(11.6f, false);
        Check(!cache.Due(11.7f, 4, 5, 0, 17), "same sector");
        Check(cache.Due(11.8f, 4, 5, 0, 0), "left sector");
    }
}
