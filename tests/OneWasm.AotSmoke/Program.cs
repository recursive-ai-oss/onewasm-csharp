using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.AotSmoke;

// Published with NativeAOT in CI: publishing must produce no trim or AOT warnings and every check must pass.
if (RuntimeFeature.IsDynamicCodeSupported)
{
    Console.Error.WriteLine("smoke: this is not a NativeAOT build");
    return 1;
}

try
{
    CoreSmoke.Run();
    JavaScriptSmoke.Run();
}
catch (Exception error)
{
    Console.Error.WriteLine("smoke: " + error);
    return 1;
}

Console.WriteLine("smoke: ok");
return 0;
