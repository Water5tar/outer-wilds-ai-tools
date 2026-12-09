using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.Serialization;

// Load the candidate's receipt methods without constructing a Unity component or opening a named map.
internal static class RouteReceiptFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs request) {
            string file = new AssemblyName(request.Name).Name + ".dll";
            foreach (string dir in new[] {args[1], args[2]}) {
                string path = Path.Combine(dir, file);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        var flight = Assembly.LoadFrom(args[0]).GetType("LocalOuterWildsControl.LocalFlight", true);
        var instance = FormatterServices.GetUninitializedObject(flight);
        var reason = flight.GetField("routeReason", Private);
        var write = flight.GetMethod("WriteRouteMessages", Private);
        using (var map = MemoryMappedFile.CreateNew(null, 576))
        using (var box = map.CreateViewAccessor()) {
            flight.GetField("routeBox", Private).SetValue(instance, box);
            flight.GetField("side", Private).SetValue(instance, 4);
            flight.GetField("groundMargin", Private).SetValue(instance, 123f);
            box.Write(0, 0x52544501); box.Write(4, 42);
            foreach (int blocked in new[] {1, 2, 3}) {
                reason.SetValue(instance, blocked);
                flight.GetMethod("WarnRoute", Private).Invoke(instance, new object[] {blocked});
                long stamp = (long)flight.GetField("lastWarningMillis", Private).GetValue(instance);
                foreach (int age in new[] {0, 3000}) {
                    if (age > 0) reason.SetValue(instance, 0);
                    int frame = blocked * 10 + (age == 0 ? 1 : 2);
                    box.Write(8, frame);
                    write.Invoke(instance, new object[] {stamp + age});
                    box.Write(56, frame);
                    byte[] page = new byte[576];
                    box.ReadArray(0, page, 0, page.Length);
                    File.WriteAllBytes(Path.Combine(args[3], blocked + "-" + age + ".bin"), page);
                }
            }
        }
    }
}
