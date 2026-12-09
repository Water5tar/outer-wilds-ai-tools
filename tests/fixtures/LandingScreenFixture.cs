using System;
using System.IO;
using System.Reflection;

internal static class LandingScreenFixture
{
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender,ResolveEventArgs requested) {
            var file=new AssemblyName(requested.Name).Name+".dll";
            foreach(var dir in new[]{args[1],args[2]}) {
                var path=Path.Combine(dir,file);
                if(File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        var assembly=Assembly.LoadFrom(args[0]);
        var screen=assembly.GetType("LocalOuterWildsControl.LandingScreen",true);
        var method=screen.GetMethod("Intersect",BindingFlags.Static|BindingFlags.NonPublic);
        var vector=method.GetParameters()[0].ParameterType;
        // Barycentre of a triangle close to the curved upper-left rim.
        var target=Activator.CreateInstance(vector,new object[]{-.26112499f,3.8733194f,4.5004334f});
        var forward=Activator.CreateInstance(vector,new object[]{0f,0f,1f});
        var query=new object[]{target,forward,null};
        if(!(bool)method.Invoke(null,query)) return 1;
        var uv=query[2];var type=uv.GetType();
        float x=(float)type.GetField("x").GetValue(uv),y=(float)type.GetField("y").GetValue(uv);
        if(Math.Abs(x-.1783007f)>.0001f || Math.Abs(y-.939602f)>.0001f) return 2;
        query[0]=Activator.CreateInstance(vector,new object[]{-.8f,3.87f,4.5f});
        return (bool)method.Invoke(null,query)?3:0;
    }
}
