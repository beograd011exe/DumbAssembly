using dnlib.DotNet;
using dnlib.DotNet.Writer;

if (args is ["--selftest"]) return SelfTest.Run();
if (args.Length is < 1 or > 2)
{
    Console.WriteLine("Usage: dumbassembly <in.exe|in.dll> [out dir]\n       dumbassembly --selftest");
    return 2;
}

// The input is only parsed, never loaded or executed.
var input = Path.GetFullPath(args[0]);
var outDir = Path.GetFullPath(args.Length > 1 ? args[1] : Path.GetFileNameWithoutExtension(input) + "_clean");
var output = Path.Combine(outDir, Path.GetFileName(input));
if (output.Equals(input, StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("Output would overwrite the input."); return 2; }

var module = ModuleDefMD.Load(input, ModuleDef.CreateModuleContext());   // finds framework base classes
var powered = module.Assembly?.CustomAttributes.FirstOrDefault(a => a.TypeFullName.StartsWith("SmartAssembly.Attributes.PoweredByAttribute"));
if (powered == null) { Console.Error.WriteLine("Not protected with SmartAssembly."); return 1; }
Console.WriteLine($"{module.Assembly!.Name}: {powered.ConstructorArguments.FirstOrDefault().Value}");

Directory.CreateDirectory(outDir);
var stripper = new Stripper(module, outDir);
stripper.Run();

if (module.IsStrongNameSigned)
{
    Console.WriteLine("Note: the original strong name signature is no longer valid and was dropped.");
    module.IsStrongNameSigned = false;
}
var log = new WriterLog();
module.Write(output, new ModuleWriterOptions(module) { Logger = log });
Console.WriteLine($"Wrote {output}");
if (log.Errors > 0) stripper.Problems += log.Errors;
Console.WriteLine(stripper.Problems == 0 ? "Done, no problems." : $"Done with {stripper.Problems} problem(s), see above.");
return stripper.Problems == 0 ? 0 : 1;

class WriterLog : ILogger
{
    public int Errors;
    public bool IgnoresEvent(LoggerEvent e) => e > LoggerEvent.Warning;
    public void Log(object? sender, LoggerEvent e, string format, params object[] args)
    {
        if (e == LoggerEvent.Error) Errors++;
        if (e != LoggerEvent.Error || Errors <= 20) Console.WriteLine($"  writer {e}: {string.Format(format, args)}");
    }
}
