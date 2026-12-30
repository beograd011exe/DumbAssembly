using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

/// Splices up a small method the way SmartAssembly does, cleans it, and checks it still computes the same.
static class SelfTest
{
    public static int Run()
    {
        int[] inputs = [-3, 0, 1, 5];
        var before = inputs.Select(Build(false, out int dirty)).ToArray();
        var after = inputs.Select(Build(true, out int clean)).ToArray();
        bool ok = before.SequenceEqual(after) && before.SequenceEqual([-1, 0, 1, 15]) && clean == 0 && dirty > 0;
        Console.WriteLine($"{(ok ? "ok" : "FAILED")}: [{string.Join(",", before)}] -> [{string.Join(",", after)}], br {dirty} -> {clean}");
        return ok ? 0 : 1;
    }

    // f(n) = n < 0 ? -1 : 1 + 2 + ... + n, inside a try/finally
    static Func<int, int> Build(bool clean, out int branches)
    {
        var mod = new ModuleDefUser("t.dll") { Kind = ModuleKind.Dll };
        new AssemblyDefUser("t" + clean).Modules.Add(mod);
        var type = new TypeDefUser("T", mod.CorLibTypes.Object.TypeDefOrRef) { Attributes = dnlib.DotNet.TypeAttributes.Public };
        mod.Types.Add(type);
        var i4 = mod.CorLibTypes.Int32;
        var f = new MethodDefUser("F", MethodSig.CreateStatic(i4, i4), dnlib.DotNet.MethodAttributes.Public | dnlib.DotNet.MethodAttributes.Static);
        type.Methods.Add(f);
        var body = f.Body = new CilBody { InitLocals = true };
        var sum = body.Variables.Add(new Local(i4));

        Instruction I(OpCode o) => o.ToInstruction();
        Instruction B(OpCode o, Instruction t) => o.ToInstruction(t);
        Instruction arg = I(OpCodes.Ldarg_0), zero = I(OpCodes.Ldc_I4_0), neg = I(OpCodes.Ldc_I4_M1), head = I(OpCodes.Ldarg_0), test = I(OpCodes.Ldc_I4_0),
            loop = OpCodes.Ldloc.ToInstruction(sum), add = I(OpCodes.Add), dec = I(OpCodes.Ldc_I4_1), fin = I(OpCodes.Ldc_I4_5), pop = I(OpCodes.Pop),
            fake = I(OpCodes.Ldc_I4_0), end = OpCodes.Ldloc.ToInstruction(sum), start = B(OpCodes.Br, arg);
        Instruction[] code =
        [
            start,
            zero, B(OpCodes.Bge, fake), neg, OpCodes.Stloc.ToInstruction(sum), B(OpCodes.Leave, end),
            loop, I(OpCodes.Ldarg_0), B(OpCodes.Br, add), dec, I(OpCodes.Sub), OpCodes.Starg.ToInstruction(f.Parameters[0]),
            head, B(OpCodes.Br, test), arg, B(OpCodes.Br, zero),
            add, OpCodes.Stloc.ToInstruction(sum), I(OpCodes.Ldarg_0), B(OpCodes.Br, dec),
            test, B(OpCodes.Bgt, loop), B(OpCodes.Leave, end),
            fake, B(OpCodes.Brtrue, neg), B(OpCodes.Br, head),      // never goes to neg
            fin, I(OpCodes.Dup), B(OpCodes.Brfalse, pop), pop, I(OpCodes.Endfinally),
            end, I(OpCodes.Ret)
        ];
        foreach (var i in code) body.Instructions.Add(i);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = start, TryEnd = fin, HandlerStart = fin, HandlerEnd = end });

        if (clean) Flow.Clean(body);
        else (body.KeepOldMaxStack, body.MaxStack) = (true, 8);   // dnlib cannot follow the spliced version
        branches = body.Instructions.Count(i => i.OpCode.Code == Code.Br) - (clean ? 1 : 0);   // the loop itself needs one
        var ms = new MemoryStream();
        mod.Write(ms);
        return Assembly.Load(ms.ToArray()).GetType("T")!.GetMethod("F")!.CreateDelegate<Func<int, int>>();
    }
}
