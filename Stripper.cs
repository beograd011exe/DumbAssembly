using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

class Stripper(ModuleDefMD module, string outDir)
{
    public int Problems;
    readonly List<MethodDef> methods = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
    readonly HashSet<TypeDef> junk = [];
    byte[] key = [], iv = [];
    TypeDef? reporter;

    void Problem(string text)
    {
        if (++Problems <= 30) Console.WriteLine("  ! " + text);
    }

    static string Name(IFullName m) => string.Concat(m.FullName.Select(c => c is < ' ' or > '~' ? $"\\u{(int)c:x4}" : c.ToString()));

    void CleanFlow()
    {
        foreach (var m in methods)
            try { Flow.Clean(m.Body); }
            catch (InvalidOperationException e) { Problem($"flow {Name(m)}: {e.Message}"); }
    }

    static bool Calls(MethodDef m, string name) =>
        m.HasBody && m.Body.Instructions.Any(i => i.Operand is IMethod c && c.Name == name);

    public void Run()
    {
        CleanFlow();
        RestoreImports();
        CleanFlow();      // drops the nops left by the proxies, so patterns are contiguous again
        RemoveErrorReporting();
        CleanFlow();
        if (FindStringResolver() is { } resolver)
        {
            RestoreStrings(resolver);
            RestoreResources();
        }
        else Console.WriteLine("Strings: no resolver found, strings and resources left alone");
        RemoveStartupHooks();
        RemoveReportingCalls();
        CleanFlow();
        // The module constructor only existed for the startup hooks, unless the program put something else in it.
        if (module.GlobalType.FindStaticConstructor() is { Body.Instructions: [{ OpCode.Code: Code.Ret }] } cctor)
        {
            module.GlobalType.Methods.Remove(cctor);
            methods.Remove(cctor);
        }
        RemoveJunk();
        new Renamer(module).Run(Path.Combine(outDir, "rename-map.txt"));
        foreach (var m in methods) { m.Body.OptimizeBranches(); m.Body.KeepOldMaxStack = false; }
    }

    // --- Imports: static delegate field whose name encodes a MemberRef index -------------------------------

    const string Digits =
        "\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000e\u000f\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019" +
        "\u001a\u001b\u001c\u001d\u001e\u001f\u007f\u0080\u0081\u0082\u0083\u0084\u0086\u0087\u0088\u0089\u008a\u008b\u008c\u008d" +
        "\u008e\u008f\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009a\u009b\u009c\u009d\u009e\u009f";

    void RestoreImports()
    {
        var proxies = new Dictionary<IField, (MemberRef Target, bool Virtual, MethodDef Invoke)>();
        foreach (var type in module.GetTypes().Where(t => t.IsDelegate))
        {
            // .cctor is "ldc.i4 <own row - 1>; call CreateMemberRefsDelegates; ret"
            if (type.FindStaticConstructor()?.Body?.Instructions is not [var ldc, { Operand: MethodDef setup }, _] ||
                !ldc.IsLdcI4() || ldc.GetLdcI4Value() != type.Rid - 1 || !Calls(setup, "ResolveMethodHandle")) continue;
            junk.Add(type);
            junk.Add(setup.DeclaringType);
            var invoke = type.FindMethod("Invoke");
            foreach (var field in type.Fields.Where(f => f.IsStatic))
            {
                var name = field.Name.String;
                int tilde = name.LastIndexOf('~');
                uint row = 0;
                foreach (var d in name.Skip(tilde + 1).Reverse().Select(c => Digits.IndexOf(c)).Where(d => d >= 0)) row = row * 58 + (uint)d;
                var target = module.ResolveMemberRef(row + 1);
                if (target?.MethodSig is not { } sig || sig.Params.Count + (sig.HasThis ? 1 : 0) != invoke.MethodSig.Params.Count)
                    Problem($"proxy {Name(field)} does not fit its target");
                else proxies[field] = (target, tilde >= 0, invoke);
            }
        }

        int restored = 0;
        foreach (var m in methods)
        {
            if (junk.Contains(m.DeclaringType) || !m.Body.Instructions.Any(i => i.Operand is FieldDef f && proxies.ContainsKey(f))) continue;
            var loads = m.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldsfld && i.Operand is FieldDef f && proxies.ContainsKey(f)).ToHashSet();
            foreach (var (call, load) in MatchDelegates(m))
            {
                if (load == null || !loads.Contains(load)) continue;
                var p = proxies[(FieldDef)load.Operand];
                if (call.Operand != p.Invoke) continue;
                call.OpCode = p.Virtual ? OpCodes.Callvirt : OpCodes.Call;
                call.Operand = p.Target;
                Flow.Nop(load);
                loads.Remove(load);
                restored++;
            }
            if (loads.Count > 0) Problem($"{loads.Count} unmatched proxy loads in {Name(m)}");
        }
        Console.WriteLine($"Imports: {proxies.Count} proxies, {restored} calls restored");
    }

    // For each delegate Invoke call, finds the instruction that pushed the delegate below its arguments.
    static List<(Instruction Call, Instruction? Load)> MatchDelegates(MethodDef m)
    {
        var ins = m.Body.Instructions;
        var index = ins.Select((x, i) => (x, i)).ToDictionary(p => p.x, p => p.i);
        var result = new List<(Instruction, Instruction?)>();
        var seen = new bool[ins.Count];
        var work = new Stack<(int, ImmutableStack<Instruction?>)>();
        var empty = ImmutableStack<Instruction?>.Empty;
        work.Push((0, empty));
        foreach (var h in m.Body.ExceptionHandlers)
        {
            work.Push((index[h.TryStart], empty));
            work.Push((index[h.HandlerStart], h.IsCatch || h.IsFilter ? empty.Push(null) : empty));
            if (h.FilterStart != null) work.Push((index[h.FilterStart], empty.Push(null)));
        }
        while (work.TryPop(out var state))
        {
            var (i, stack) = state;
            for (; i < ins.Count && !seen[i]; i++)
            {
                seen[i] = true;
                var x = ins[i];
                x.CalculateStackUsage(m.HasReturnType, out int pushes, out int pops);
                Instruction? deepest = null;
                if (pops < 0) stack = empty;
                for (; pops > 0 && !stack.IsEmpty; pops--) stack = stack.Pop(out deepest);
                if (x.Operand is MethodDef { Name.String: "Invoke" }) result.Add((x, deepest));
                for (; pushes > 0; pushes--) stack = stack.Push(x);
                foreach (var t in Flow.Targets(x)) work.Push((index[t], stack));
                if (x.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw) break;
            }
        }
        return result;
    }

    // --- Error reporting: catch (Exception e) { Report(e, locals...); throw; } around whole methods ---------

    void RemoveErrorReporting()
    {
        // The reporting class is the one nearly all such handlers call.
        var found = methods.SelectMany(m => m.Body.ExceptionHandlers.Select(h => (M: m, H: h, Type: ReporterOf(m.Body, h)))).Where(x => x.Type != null).ToList();
        reporter = found.GroupBy(x => x.Type).MaxBy(g => g.Count())?.Key;
        if (reporter == null) return;
        junk.Add(reporter);
        int removed = 0;
        foreach (var (m, h, _) in found.Where(x => x.Type == reporter))
        {
            if (Unwrap(m, h)) removed++;
        }
        Console.WriteLine($"Error reporting: {removed} wrappers removed");
    }

    // Removes a catch clause together with its handler, leaving the try body as plain code.
    bool Unwrap(MethodDef m, ExceptionHandler h)
    {
        var body = m.Body;
        var ins = body.Instructions;
        // Only when nothing else shares the try range, so its leaves can become plain branches.
        if (body.ExceptionHandlers.Any(o => o != h && o.TryStart == h.TryStart && o.TryEnd == h.TryEnd)) { Problem($"shared try in {Name(m)}"); return false; }
        int At(Instruction? i) => i == null ? ins.Count : ins.IndexOf(i);
        int ts = At(h.TryStart), te = At(h.TryEnd), hs = At(h.HandlerStart), he = At(h.HandlerEnd);
        var inner = body.ExceptionHandlers.Where(o => o != h)
            .SelectMany(o => new[] { (S: At(o.TryStart), E: At(o.TryEnd)), (S: At(o.FilterStart ?? o.HandlerStart), E: At(o.HandlerEnd)) })
            .Where(r => r.S >= ts && r.E <= te).ToList();
        for (int i = ts; i < te; i++)
            if (ins[i].OpCode.Code is Code.Leave or Code.Leave_S && !inner.Any(r => i >= r.S && i < r.E)) ins[i].OpCode = OpCodes.Br;

        // Clauses ending where the handler starts must now end behind it.
        var after = he < ins.Count ? ins[he] : null;
        foreach (var o in body.ExceptionHandlers.Where(o => o != h))
        {
            if (o.TryEnd == ins[hs]) o.TryEnd = after;
            if (o.HandlerEnd == ins[hs]) o.HandlerEnd = after;
        }
        body.ExceptionHandlers.Remove(h);
        for (int i = he - 1; i >= hs; i--) ins.RemoveAt(i);
        return true;
    }

    static TypeDef? ReporterOf(CilBody body, ExceptionHandler h)
    {
        if (h.HandlerType != ExceptionHandlerType.Catch || h.CatchType?.FullName != "System.Exception") return null;
        TypeDef? type = null;
        Code last = Code.Nop;
        for (int i = body.Instructions.IndexOf(h.HandlerStart); i < body.Instructions.Count && body.Instructions[i] != h.HandlerEnd; i++)
        {
            var x = body.Instructions[i];
            last = x.OpCode.Code;
            if (last == Code.Call)
            {
                if (type != null || x.Operand is not MethodDef { IsStatic: true } r || r.MethodSig.Params.Count == 0 ||
                    r.MethodSig.Params[0].FullName != "System.Exception" ||
                    r.MethodSig.Params.Skip(1).Any(p => p.FullName is not ("System.Object" or "System.Object[]"))) return null;
                type = r.DeclaringType;
            }
            // Anything beyond collecting values means the handler is not (only) generated code.
            else if (!(x.IsLdloc() || x.IsLdarg() || x.IsLdcI4() || x.IsStloc() || x.OpCode.Name.StartsWith("ldind") ||
                       last is Code.Ldnull or Code.Box or Code.Newarr or Code.Dup or Code.Stelem_Ref or Code.Ldobj or Code.Rethrow)) return null;
        }
        return last == Code.Rethrow ? type : null;
    }

    // --- Strings: base64 table inside an encrypted resource, addressed by an obfuscated offset --------------

    record Resolver(TypeDef Type, byte[] Table, int Subtract, int Xor);

    Resolver? FindStringResolver()
    {
        var decoder = methods.FirstOrDefault(m => m.IsStatic && m.MethodSig.ToString() == "System.String (System.Int32)" &&
                                                  Calls(m, "FromBase64String") && Calls(m, "Intern"));
        if (decoder?.DeclaringType is not { } type || type.FindStaticConstructor() is not { HasBody: true } cctor) return null;

        // .cctor: ldstr <cache flag>; ldstr <subtract>; ...; ldstr <resource name>; ... table = Unpack(bytes)
        var strings = cctor.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldstr).Select(i => (string)i.Operand).ToList();
        var resource = strings.Select(s => module.Resources.FindEmbeddedResource(s)).FirstOrDefault(r => r != null);
        var unpack = cctor.Body.Instructions.Select(i => i.Operand).OfType<MethodDef>().FirstOrDefault(m => m.MethodSig.ToString() == "System.Byte[] (System.Byte[])");
        if (resource == null || unpack == null || strings.Count < 2 || !int.TryParse(strings[1], out int subtract))
            throw new InvalidDataException("String resolver has an unknown layout.");

        // The unpacker initializes key, then IV, from static data.
        var blobs = unpack.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldtoken).Select(i => i.Operand).OfType<FieldDef>()
            .Select(f => f.InitialValue).Where(b => b?.Length == 16).ToList();
        if (blobs.Count == 2) (key, iv) = (blobs[0], blobs[1]);

        // Added in newer versions: "arg ^= const" in a method of the resolver or a nested class.
        int xor = 0;
        foreach (var m in type.NestedTypes.Append(type).SelectMany(t => t.Methods).Where(m => m.HasBody && m.MethodSig.ToString() == "System.String (System.Int32)"))
        {
            var ins = m.Body.Instructions;
            for (int i = 1; i < ins.Count; i++)
                if (ins[i].OpCode.Code == Code.Xor && ins[i - 1].IsLdcI4()) xor = ins[i - 1].GetLdcI4Value();
        }
        junk.Add(type);
        junk.Add(unpack.DeclaringType);
        module.Resources.Remove(resource);
        Console.WriteLine($"Strings: table {resource.Name}, xor 0x{xor:X}, subtract {subtract}");
        return new(type, Unpack(resource.CreateReader().ToArray()), subtract, xor);
    }

    byte[] Unpack(byte[] data)
    {
        while (data is [(byte)'{', (byte)'z', (byte)'}', var tag, ..])
            data = tag switch
            {
                1 => Inflate(data),
                3 when key.Length == 16 => DecryptAes(data),
                // ponytail: tag 2 (DES, SmartAssembly <= 6) not ported, no sample to test it on
                _ => throw new InvalidDataException($"Unsupported resource layer {tag}.")
            };
        return data;
    }

    byte[] DecryptAes(byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data.AsSpan(4), iv);
    }

    static byte[] Inflate(byte[] data)
    {
        var reader = new BinaryReader(new MemoryStream(data, 4, data.Length - 4));
        var result = new byte[reader.ReadInt32()];
        for (int done = 0; done < result.Length;)
        {
            int packed = reader.ReadInt32(), size = reader.ReadInt32();
            if (size <= 0) throw new InvalidDataException("Bad compressed chunk.");
            using var inflater = new DeflateStream(new MemoryStream(reader.ReadBytes(packed)), CompressionMode.Decompress);
            inflater.ReadExactly(result, done, size);
            done += size;
        }
        return result;
    }

    static string ReadString(Resolver r, int id)
    {
        int p = (id ^ r.Xor) - r.Subtract;
        int len = r.Table[p++];
        if ((len & 0xC0) == 0x80) len = (len & 0x3F) << 8 | r.Table[p++];
        else if ((len & 0x80) != 0) len = (len & 0x1F) << 24 | r.Table[p++] << 16 | r.Table[p++] << 8 | r.Table[p++];
        return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(Encoding.ASCII.GetString(r.Table, p, len)));
    }

    void RestoreStrings(Resolver r)
    {
        // Helper(Type) fills the per-class delegate fields; classes call it first thing in their .cctor.
        var helper = methods.FirstOrDefault(m => m.IsStatic && m.MethodSig.ToString() == "System.Void (System.Type)" && Calls(m, "GetFields") &&
                                                 m.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldtoken && i.Operand is ITypeDefOrRef t && (t == r.Type || t.ResolveTypeDef()?.DeclaringType == r.Type)));
        var getString = helper?.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldtoken).Select(i => i.Operand).OfType<TypeDef>().FirstOrDefault(t => t.IsDelegate);
        if (helper != null) junk.Add(helper.DeclaringType);
        if (getString != null) junk.Add(getString);

        int count = 0;
        var fields = new HashSet<FieldDef>();
        foreach (var m in methods.Where(m => !IsIn(m.DeclaringType, r.Type) && m.DeclaringType != helper?.DeclaringType))
        {
            var ins = m.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (i + 2 < ins.Count && ins[i].OpCode.Code == Code.Ldtoken && ins[i + 2].Operand == helper && helper != null)
                {
                    for (int k = 0; k < 3; k++) Flow.Nop(ins[i + k]);
                    continue;
                }
                Instruction load, call;
                int id;
                if (ins[i].OpCode.Code == Code.Ldsfld && ins[i].Operand is FieldDef f && getString != null && f.FieldType.TryGetTypeDef() == getString)
                {
                    fields.Add(f);
                    if (i + 2 >= ins.Count || !ins[i + 1].IsLdcI4() || (ins[i + 2].Operand as MethodDef)?.DeclaringType != getString)
                    {
                        Problem($"unusual string load in {Name(m)}");
                        continue;
                    }
                    (load, call) = (ins[i + 1], ins[i + 2]);
                    id = load.GetLdcI4Value() - (int)f.Rid;
                    Flow.Nop(ins[i]);
                }
                else if (i + 1 < ins.Count && ins[i].IsLdcI4() && ins[i + 1].Operand is MethodDef { IsStatic: true } d && IsIn(d.DeclaringType, r.Type) &&
                         d.MethodSig.ToString() == "System.String (System.Int32)")
                {
                    (load, call) = (ins[i], ins[i + 1]);
                    id = load.GetLdcI4Value();
                }
                else continue;

                try
                {
                    var s = ReadString(r, id);
                    load.OpCode = OpCodes.Ldstr;
                    load.Operand = s;
                    Flow.Nop(call);
                    count++;
                }
                catch (Exception e) when (e is FormatException or IndexOutOfRangeException or ArgumentException) { Problem($"bad string id in {Name(m)}"); }
            }
        }
        if (Problems == 0) foreach (var f in fields) f.DeclaringType.Fields.Remove(f);
        Console.WriteLine($"Strings: {count} calls restored");
    }

    // --- Resources and embedded assemblies -----------------------------------------------------------------

    void RestoreResources()
    {
        foreach (var res in module.Resources.OfType<EmbeddedResource>().ToList())
        {
            var data = res.CreateReader().ToArray();
            if (!data.AsSpan().StartsWith("{z}"u8)) continue;
            data = Unpack(data);
            ModuleDefMD? inner = null;
            try { inner = ModuleDefMD.Load(data); } catch (BadImageFormatException) { }
            var name = inner?.Assembly?.Name.String;
            if (name != null && Guid.TryParse(name, out _))
            {
                foreach (var r in inner!.Resources.OfType<EmbeddedResource>())
                    module.Resources.Add(new EmbeddedResource(r.Name, r.CreateReader().ToArray(), r.Attributes));
                Console.WriteLine($"Resources: {inner.Resources.Count} merged back");
            }
            else
            {
                // The name comes from the untrusted file: keep it a plain file name.
                var file = string.Concat((name ?? res.Name.String).Split(Path.GetInvalidFileNameChars())) + (name != null ? ".dll" : ".bin");
                File.WriteAllBytes(Path.Combine(outDir, file), data);
                Console.WriteLine($"Extracted: {file} ({data.Length} bytes)");
            }
            module.Resources.Remove(res);
        }
    }

    // <Module>.cctor calls that only install AssemblyResolve/ResourceResolve handlers for the above.
    void RemoveStartupHooks()
    {
        if (key.Length == 0 || module.GlobalType.FindStaticConstructor() is not { HasBody: true } cctor) return;
        foreach (var i in cctor.Body.Instructions)
            if (i.Operand is MethodDef { HasBody: true } m && m.MethodSig.ToString() == "System.Void ()")
            {
                var chain = m.Body.Instructions.Select(x => x.Operand).OfType<MethodDef>().Append(m).ToList();
                if (!chain.Any(c => Calls(c, "add_AssemblyResolve") || Calls(c, "add_ResourceResolve"))) continue;
                junk.UnionWith(chain.Select(c => c.DeclaringType));
                Flow.Nop(i);
                Console.WriteLine($"Startup hook removed: {Name(m)}");
            }
    }

    // --- Calls into the reporting runtime that remain in application code ------------------------------------

    void RemoveReportingCalls()
    {
        if (reporter == null) return;
        static bool Uses(MethodDef m, TypeDef t) => m.HasBody && m.Body.Instructions.Any(i => i.Operand is IMethod c && c.DeclaringType.ScopeType == t);
        static bool Is(MethodDef m, string sig) => m.IsStatic && m.MethodSig.ToString() == sig;

        // The crash handler base class is what still passes locals to the reporter; the usage reporter is known by its registry value.
        var crash = methods.FirstOrDefault(m => Is(m, "System.Void (System.Exception,System.Object[])") && m.DeclaringType != reporter && Uses(m, reporter))?.DeclaringType;
        var usage = methods.FirstOrDefault(m => m.Body.Instructions.Any(i => i.Operand is "SmartAssemblyReportUsage"))?.DeclaringType;
        var install = methods.Where(m => Is(m, "System.Boolean ()") && crash != null && Uses(m, crash)).ToHashSet();
        var reportException = methods.Where(m => Is(m, "System.Void (System.Exception)") && crash != null && m.DeclaringType != crash &&
                                                 m.DeclaringType.Methods.Any(o => Uses(o, crash))).ToHashSet();
        var reportUsage = methods.Where(m => Is(m, "System.Void (System.String)") && usage != null && m.DeclaringType != usage && Uses(m, usage)).ToHashSet();

        foreach (var t in new[] { crash, usage }.Concat(install.Concat(reportException).Concat(reportUsage).Select(m => m.DeclaringType)))
            if (t != null) junk.Add(t);

        if (module.EntryPoint is MethodDef { HasBody: true } main)
        {
            foreach (var i in main.Body.Instructions.Where(i => i.Operand is MethodDef d && install.Contains(d)))
            {
                i.OpCode = OpCodes.Ldc_I4_1;    // the installer reports success
                i.Operand = null;
                Console.WriteLine("Crash handler installer removed from entry point");
            }
            foreach (var h in main.Body.ExceptionHandlers.Where(h => h.IsCatch && h.CatchType?.FullName == "System.Exception").ToList())
            {
                var code = main.Body.Instructions.SkipWhile(i => i != h.HandlerStart).TakeWhile(i => i != h.HandlerEnd);
                if (code.Any(i => i.Operand is MethodDef d && d.DeclaringType == crash)) Unwrap(main, h);
            }
        }
        int exceptions = 0, features = 0;
        foreach (var m in methods.Where(m => !IsJunk(m.DeclaringType)))
            foreach (var i in m.Body.Instructions)
            {
                if (i.OpCode.Code != Code.Call || i.Operand is not MethodDef d) continue;
                if (reportException.Contains(d)) exceptions++; else if (reportUsage.Contains(d)) features++; else continue;
                i.OpCode = OpCodes.Pop;
                i.Operand = null;
            }
        Console.WriteLine($"Reporting calls removed: {exceptions} ReportException, {features} ReportUsage");
    }

    // --- Protection classes ---------------------------------------------------------------------------------

    static bool IsIn(TypeDef? t, TypeDef outer) { for (; t != null; t = t.DeclaringType) if (t == outer) return true; return false; }
    bool IsJunk(TypeDef? t) { for (; t != null; t = t.DeclaringType) if (junk.Contains(t)) return true; return false; }

    static TypeDef Top(TypeDef t) { while (t.DeclaringType != null) t = t.DeclaringType; return t; }

    static IEnumerable<TypeDef> Named(TypeSig? s) => s switch
    {
        null => [],
        GenericInstSig g => g.GenericArguments.SelectMany(Named).Concat(Named(g.GenericType)),
        TypeDefOrRefSig { TypeDef: { } d } => [d],
        FnPtrSig { MethodSig: { } f } => f.Params.Append(f.RetType).SelectMany(Named),
        _ => Named(s.Next)
    };

    static IEnumerable<TypeDef> Named(ITypeDefOrRef? t) => t switch { TypeDef d => [d], TypeSpec s => Named(s.TypeSig), _ => [] };

    // Every type of this module that a type refers to, in metadata or code.
    static IEnumerable<TypeDef> References(TypeDef t)
    {
        IEnumerable<TypeDef> Attributes(IHasCustomAttribute o) => o.CustomAttributes.SelectMany(a =>
            Named(a.AttributeType).Concat(a.ConstructorArguments.Concat(a.NamedArguments.Select(n => n.Argument)).SelectMany(x => Named(x.Type).Concat(Named(x.Value as TypeSig)))));
        IEnumerable<TypeDef> Generics(ITypeOrMethodDef o) => o.GenericParameters.SelectMany(g => g.GenericParamConstraints.SelectMany(c => Named(c.Constraint)));

        var result = Named(t.BaseType).Concat(t.Interfaces.SelectMany(i => Named(i.Interface))).Concat(Attributes(t)).Concat(Generics(t)).Concat(t.NestedTypes.SelectMany(References))
            .Concat(t.Fields.SelectMany(f => Named(f.FieldType).Concat(Attributes(f))))
            .Concat(t.Properties.SelectMany(p => p.PropertySig.Params.Append(p.PropertySig.RetType).SelectMany(Named).Concat(Attributes(p))))
            .Concat(t.Events.SelectMany(e => Named(e.EventType).Concat(Attributes(e))));
        foreach (var m in t.Methods)
        {
            result = result.Concat(m.MethodSig.Params.Append(m.MethodSig.RetType).SelectMany(Named)).Concat(Attributes(m)).Concat(Generics(m))
                .Concat(m.ParamDefs.SelectMany(Attributes)).Concat(m.Overrides.SelectMany(o => Named(o.MethodDeclaration.DeclaringType)));
            if (!m.HasBody) continue;
            result = result.Concat(m.Body.Variables.SelectMany(v => Named(v.Type))).Concat(m.Body.ExceptionHandlers.SelectMany(h => Named(h.CatchType)))
                .Concat(m.Body.Instructions.SelectMany(i => i.Operand switch
                {
                    ITypeDefOrRef o => Named(o),
                    MethodSpec o => Named(o.DeclaringType).Concat(o.GenericInstMethodSig.GenericArguments.SelectMany(Named)),
                    IMemberRef o => Named(o.DeclaringType),
                    _ => []
                }));
        }
        return result;
    }

    // Deletes the protection runtime: known protection classes plus everything only they use.
    void RemoveJunk()
    {
        var uses = module.Types.ToDictionary(t => t, t => References(t).Select(Top).Where(x => x != t).ToHashSet());
        var usedBy = uses.SelectMany(p => p.Value.Select(x => (x, p.Key))).ToLookup(p => p.x, p => p.Key);
        var entry = module.EntryPoint is { } main ? Top(main.DeclaringType) : null;
        bool Root(TypeDef t) => t == module.GlobalType || t == entry || t.IsPublic;

        // Unused internal helpers of the runtime: classes that call it, and bare marker attributes.
        var seeds = junk.Select(Top).ToHashSet();
        foreach (var t in module.Types.Where(t => !seeds.Contains(t) && !Root(t) && !usedBy[t].Any()).ToList())
            if (uses[t].Overlaps(seeds) || t.BaseType?.FullName == "System.Attribute" && !t.HasFields && t.Methods.All(m => m.IsConstructor))
                seeds.Add(t);

        var remove = new HashSet<TypeDef>();
        var work = new Stack<TypeDef>(seeds);
        while (work.TryPop(out var t))
            if (remove.Add(t)) foreach (var x in uses[t]) work.Push(x);
        // Whatever surviving code still needs has to stay, with all it needs itself.
        foreach (var t in module.Types.Where(t => !remove.Contains(t) || t == entry || t == module.GlobalType)) work.Push(t);
        while (work.TryPop(out var t))
        {
            remove.Remove(t);
            foreach (var x in uses[t].Where(remove.Contains))
            {
                if (seeds.Contains(x)) Console.WriteLine($"Kept {Name(x)}, used by {Name(t)}");
                work.Push(x);
            }
        }
        // Unused classes in a namespace that is otherwise entirely protection runtime.
        foreach (var ns in module.Types.GroupBy(t => t.Namespace.String).Where(g => g.Key != "" && g.Any(remove.Contains)))
        {
            var rest = ns.Where(t => !remove.Contains(t)).ToList();
            if (rest.All(t => !Root(t) && !usedBy[t].Any())) remove.UnionWith(rest);
        }
        foreach (var t in remove) module.Types.Remove(t);
        foreach (var r in module.Resources.Where(r => remove.Any(t => r.Name == t.FullName + ".resources")).ToList()) module.Resources.Remove(r);

        // Images of the error report dialogs.
        if (reporter != null && remove.Contains(reporter))
            foreach (var r in module.Resources.Where(r => r.Name.StartsWith("SmartAssembly.Smart")).ToList()) module.Resources.Remove(r);
        junk.Clear();
        junk.UnionWith(remove);
        methods.RemoveAll(m => IsJunk(m.DeclaringType));
        foreach (var owner in new IHasCustomAttribute[] { module, module.Assembly })
            foreach (var a in owner.CustomAttributes.Where(a => a.TypeFullName.StartsWith("SmartAssembly.Attributes.PoweredBy") || a.TypeFullName.EndsWith(".SuppressIldasmAttribute")).ToList())
            {
                owner.CustomAttributes.Remove(a);
                if (a.AttributeType is TypeDef { DeclaringType: null } t && module.Types.Remove(t)) junk.Add(t);
            }
        Console.WriteLine($"Removed {junk.Count} protection classes");
    }
}
