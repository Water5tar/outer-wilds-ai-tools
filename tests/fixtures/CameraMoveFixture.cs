using System;
using System.IO.MemoryMappedFiles;
using System.Reflection;

internal static class CameraMoveFixture
{
    // Exercise the shipping input driver against a private camera, with no Windows input.
    public static void Main(string[] args)
    {
        var driver = Assembly.LoadFrom(args[0]).GetType("OuterWildsInput", true);
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var move = driver.GetMethod("ForwardGuardedMove", flags);
        var select = driver.GetMethod("SelectMoveCamera", flags);
        using (var map = MemoryMappedFile.CreateNew(null, 64))
        using (var camera = map.CreateViewAccessor())
        using (var feedback = MemoryMappedFile.CreateNew(null, 64))
        using (var player = feedback.CreateViewAccessor())
        {
            driver.GetField("cameraView", flags).SetValue(null, camera);
            driver.GetField("groundState", flags).SetValue(null, player);
            driver.GetField("recordedInput", flags).SetValue(null, true);
            foreach (var pair in new[] {new[] {-10, -190}, new[] {175, 35}})
            {
                camera.Write(48, 0L);
                driver.GetField("heldCamera", flags).SetValue(null, false);
                // b has the normal marker on the first frame. c models focus arriving late.
                bool late = pair[0] > 0;
                camera.Write(40, late ? 0 : 0x4F574D31);
                player.Write(12, late ? 1 : 0);
                int x = 0, y = 0;
                for (int i = 1; i <= 12; ++i)
                {
                    int nextX = pair[0] * i / 12, nextY = pair[1] * i / 12;
                    if (!(bool)move.Invoke(null, new object[] {nextX-x, nextY-y}))
                        throw new Exception("Recorded camera delta fell through to the Windows mouse.");
                    camera.Write(40, 0);
                    player.Write(12, 0);
                    x = nextX;
                    y = nextY;
                }
                if (camera.ReadInt32(48) != x || camera.ReadInt32(52) != y)
                    throw new Exception("The camera received a duplicated or missing delta.");
                Console.WriteLine("camera dx={0}, dy={1}, Windows mouse packets=0", x, y);
            }
            driver.GetField("heldCamera", flags).SetValue(null, false);
            if ((bool)move.Invoke(null, new object[] {1, 1}))
                throw new Exception("A free menu cursor was taken over by the camera.");
            select.Invoke(null, new object[] {"D", 175, 35});
            if (!(bool)move.Invoke(null, new object[] {1, 1}))
                throw new Exception("A recorded walking turn used Windows before Unity's first live frame.");
        }
    }
}
