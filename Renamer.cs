using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

/// Replaces obfuscated names. SmartAssembly maps each original name to one new name across the whole module, so this
/// does the same: one name map per kind of member. That keeps overrides, interface implementations and MemberRefs
/// matching, and lets a name learned in one place (property accessor, override, event handler...) apply everywhere.
partial class Renamer(ModuleDefMD module)
{
    enum Kind { Namespace, Type, Method, Field, Param }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")] private static partial Regex Identifier();

    readonly Dictionary<(Kind, string), string> map = [];
    readonly Dictionary<(Kind, string), Dictionary<(int Priority, string Name), int>> hints = [];
    readonly HashSet<string> taken = [];
    readonly Dictionary<string, int> counters = [];
    readonly List<TypeDef> types = module.GetTypes().ToList();

    public static bool IsObfuscated(string s) => s.Length == 0 || s.Contains('#') || s.Any(char.IsControl);

    void Hint(Kind kind, string old, string? name, int priority)
    {
        if (!IsObfuscated(old) || name == null || IsObfuscated(name) || !Identifier().IsMatch(name)) return;
        var votes = hints.TryGetValue((kind, old), out var v) ? v : hints[(kind, old)] = [];
        votes[(priority, name)] = votes.GetValueOrDefault((priority, name)) + 1;
    }

    public void Run(string mapFile)
    {
        var methods = types.SelectMany(t => t.Methods).ToList();
        var fields = types.SelectMany(t => t.Fields).ToList();
        foreach (var n in methods.Select(m => m.Name.String).Concat(fields.Select(f => f.Name.String))
                     .Concat(types.SelectMany(t => t.Properties).Select(p => p.Name.String)).Concat(types.SelectMany(t => t.Events).Select(e => e.Name.String)))
            taken.Add(n);
        foreach (var t in types) taken.Add("type " + BaseName(t));   // types and members may share names

        CollectHints(methods);

        // Assign names first, while everything still has its old one; types first because fields are named after them.
        foreach (var t in types)
        {
            foreach (var part in t.Namespace.String.Split('.')) if (part != "") Assign(Kind.Namespace, part, "Namespace");
            Assign(Kind.Type, BaseName(t), TypePrefix(t));
        }
        foreach (var f in fields) Assign(Kind.Field, f.Name, f.IsLiteral && f.DeclaringType.IsEnum ? "Value" : Describe(f.FieldType));
        foreach (var m in methods)
        {
            Assign(Kind.Method, m.Name, "Method");
            foreach (var p in m.Parameters.Where(p => p.HasParamDef)) Assign(Kind.Param, p.ParamDef.Name, Describe(p.Type));
        }

        Apply(methods);
        File.WriteAllLines(mapFile, map.OrderBy(p => p.Key.Item1).ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{p.Key.Item1}\t{string.Concat(p.Key.Item2.Select(c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()))}\t{p.Value}"));

        int Hinted(Kind k) => map.Keys.Count(x => x.Item1 == k && hints.ContainsKey(x));
        Console.WriteLine("Renamed: " + string.Join(", ", Enum.GetValues<Kind>().Select(k => $"{map.Keys.Count(x => x.Item1 == k)} {k} ({Hinted(k)} from context)")));
        var accessors = hints.Where(h => h.Key.Item1 == Kind.Method).Select(h => h.Value.Keys.Where(k => k.Priority == 9).Count()).Where(c => c > 0).ToList();
        Console.WriteLine($"  accessor names: {accessors.Count}, ambiguous {accessors.Count(c => c > 1)}");
    }

    void Assign(Kind kind, string old, string prefix)
    {
        if (!IsObfuscated(old) || old == "" || map.ContainsKey((kind, old))) return;
        string? name = hints.GetValueOrDefault((kind, old))?.OrderByDescending(v => v.Key.Priority).ThenByDescending(v => v.Value).First().Key.Name;
        var scope = kind is Kind.Type ? "type " : kind is Kind.Namespace ? "namespace " : "";
        if (kind == Kind.Param)
        {
            // Parameter names only have to differ within a method; distinct old names get distinct new ones.
            name ??= prefix;
            for (int i = 2; !taken.Add("param " + name); i++) name = $"{name.TrimEnd("0123456789".ToCharArray())}{i}";
        }
        else if (name == null || !taken.Add(scope + name) && !IsOverrideName(kind, old, name))
        {
            var stem = name == null ? prefix : name + "_";
            do name = stem + (counters[stem] = counters.GetValueOrDefault(stem) + 1); while (!taken.Add(scope + name));
        }
        map[(kind, old)] = name;
    }

    // Names like Dispose or MoveNext come from an explicit override and must be reused as they are.
    readonly HashSet<string> overrides = [];
    bool IsOverrideName(Kind kind, string old, string name) => kind == Kind.Method && overrides.Contains(old + "\n" + name) && overrides.Add("used\n" + name);

    static string BaseName(TypeDef t) => t.Name.String.Split('`')[0];

    static string TypePrefix(TypeDef t)
    {
        if (t.IsInterface) return "IInterface";
        if (t.IsEnum) return "Enum";
        if (t.IsDelegate) return "Delegate";
        if (t.Interfaces.Any(i => i.Interface.Name == "IAsyncStateMachine")) return "StateMachine";
        if (t.IsValueType) return "Struct";
        ITypeDefOrRef? b = t.BaseType;
        while (b?.ScopeType is TypeDef d) b = d.BaseType;
        var name = b?.ScopeType.Name.String.Split('`')[0];
        return name is null or "Object" || !Identifier().IsMatch(name) ? "Class" : name + "_";
    }

    // Variable name for a value of the given type.
    string Describe(TypeSig? sig)
    {
        while (sig is ByRefSig or PtrSig or ModifierSig or PinnedSig) sig = sig.Next;
        if (sig is SZArraySig or ArraySig) return Describe(sig.Next) + "Array";
        var type = sig?.ToTypeDefOrRef()?.ScopeType;
        var name = type switch
        {
            null => "value",
            TypeDef d => map.GetValueOrDefault((Kind.Type, BaseName(d)), BaseName(d)),
            _ => type.Name.String.Split('`')[0]
        };
        name = name switch
        {
            "String" => "text", "Boolean" => "flag", "Object" => "obj", "Char" => "ch", "Byte" => "byteValue",
            "Int16" or "Int32" or "Int64" or "UInt16" or "UInt32" or "UInt64" => "num",
            "Single" or "Double" or "Decimal" => "number", "Exception" => "exception", "EventHandler" => "handler",
            _ => name
        };
        if (!Identifier().IsMatch(name)) return "value";
        name = char.ToLowerInvariant(name[0]) + name[1..];
        return char.IsDigit(name[^1]) ? name + "_" : name;
    }

    void CollectHints(List<MethodDef> methods)
    {
        foreach (var t in types)
        {
            foreach (var p in t.Properties)
            {
                foreach (var m in p.GetMethods) Hint(Kind.Method, m.Name, "get_" + p.Name, 9);
                foreach (var m in p.SetMethods) Hint(Kind.Method, m.Name, "set_" + p.Name, 9);
                // Only an accessor that touches a single field of its type identifies the backing field.
                foreach (var m in p.GetMethods.Concat(p.SetMethods).Where(m => m.HasBody))
                    if (m.Body.Instructions.Select(i => i.Operand).OfType<FieldDef>().Distinct().ToList() is [var f] && f.DeclaringType == t && m.Body.Instructions.Count <= 6)
                        Hint(Kind.Field, f.Name, "_" + p.Name, 9);
            }
            foreach (var e in t.Events)
            {
                if (e.AddMethod != null) Hint(Kind.Method, e.AddMethod.Name, "add_" + e.Name, 9);
                if (e.RemoveMethod != null) Hint(Kind.Method, e.RemoveMethod.Name, "remove_" + e.Name, 9);
                if (e.InvokeMethod != null) Hint(Kind.Method, e.InvokeMethod.Name, "raise_" + e.Name, 9);
                if (e.AddMethod is { HasBody: true } add && add.Body.Instructions.Select(i => i.Operand).OfType<FieldDef>().Distinct().ToList() is [var f])
                    Hint(Kind.Field, f.Name, e.Name + "Event", 8);
            }
        }
        foreach (var m in methods)
        {
            foreach (var o in m.Overrides)
            {
                Hint(Kind.Method, m.Name, o.MethodDeclaration.Name, 10);
                overrides.Add(m.Name + "\n" + o.MethodDeclaration.Name);
            }
            if (m.ImplMap != null) Hint(Kind.Method, m.Name, m.ImplMap.Name, 7);
            if (m.MethodSig.Params is [{ FullName: "System.Object" }, var args] && args.ToTypeDefOrRef()?.Name.String.EndsWith("EventArgs") == true)
                foreach (var p in m.Parameters.Where(p => p.HasParamDef && p.MethodSigIndex >= 0))
                    Hint(Kind.Param, p.ParamDef.Name, p.MethodSigIndex == 0 ? "sender" : "e", 5);
            if (m.HasBody) CollectFromCode(m);
        }
    }

    void CollectFromCode(MethodDef m)
    {
        var ins = m.Body.Instructions;
        var stored = new Dictionary<Local, MethodDef>();
        var property = m.DeclaringType.Properties.FirstOrDefault(p => p.SetMethods.Contains(m))?.Name.String;
        for (int i = 2; i < ins.Count; i++)
        {
            // this.Name = "..." in InitializeComponent is the original form name.
            if (ins[i].Operand is IMethod { Name.String: "set_Name" } && ins[i - 1].Operand is string s && ins[i - 2].IsLdarg() && ins[i - 2].GetParameterIndex() == 0 && !m.IsStatic)
                Hint(Kind.Type, BaseName(m.DeclaringType), s, 9);

            // new EventHandler(obj.Handler), directly or through a local, passed to owner.add_Event
            if (ins[i].OpCode.Code == Code.Newobj && ins[i - 1].OpCode.Code == Code.Ldftn && ins[i - 1].Operand is MethodDef handler)
            {
                if (i + 1 < ins.Count && ins[i + 1].IsStloc()) { if (ins[i + 1].GetLocal(m.Body.Variables) is { } l) stored[l] = handler; }
                else if (i + 1 < ins.Count && i >= 3) Event(ins[i + 1], ins[i - 3], handler);
            }
            else if (ins[i].IsLdloc() && i + 1 < ins.Count && stored.TryGetValue(ins[i].GetLocal(m.Body.Variables), out var h))
                Event(ins[i + 1], ins[i - 1], h);
        }

        void Event(Instruction add, Instruction owner, MethodDef target)
        {
            if (add.Operand is not IMethod a || !a.Name.StartsWith("add_")) return;
            var name = owner.Operand switch
            {
                IMethod { Name.String: var g } when g.StartsWith("get_") => g[4..],
                MethodDef g when g.DeclaringType.Properties.FirstOrDefault(p => p.GetMethods.Contains(g)) is { } p => p.Name.String,
                IField f when !IsObfuscated(f.Name) => f.Name.String.TrimStart('_'),
                _ => property
            } ?? (owner.IsLdarg() || owner.OpCode.Code == Code.Dup ? "This" : null);
            if (name != null) Hint(Kind.Method, target.Name, $"{name}_{a.Name.String[4..]}", 6);
        }
    }

    string New(Kind kind, string old) => map.GetValueOrDefault((kind, old), old);
    string NewNamespace(string ns) => string.Join('.', ns.Split('.').Select(p => New(Kind.Namespace, p)));

    void Apply(List<MethodDef> methods)
    {
        // References by name are separate objects; collect each once, before anything changes.
        var refs = new HashSet<MemberRef>(ReferenceEqualityComparer.Instance);
        void Ref(object? o) { if (o is MethodSpec s) o = s.Method; if (o is MemberRef r) refs.Add(r); }
        var strings = new List<Instruction>();
        foreach (var m in methods)
        {
            foreach (var o in m.Overrides) { Ref(o.MethodBody); Ref(o.MethodDeclaration); }
            if (!m.HasBody) continue;
            foreach (var i in m.Body.Instructions) { Ref(i.Operand); if (i.Operand is string s && IsObfuscated(s)) strings.Add(i); }
        }

        var fullNames = new Dictionary<string, TypeDef>();
        foreach (var t in module.Types) fullNames[t.FullName] = t;
        var resources = module.Resources.Where(r => r.Name.EndsWith(".resources") && fullNames.ContainsKey(r.Name.String[..^10]))
            .Select(r => (r, fullNames[r.Name.String[..^10]])).ToList();
        var literals = strings.Where(i => fullNames.ContainsKey((string)i.Operand)).Select(i => (i, fullNames[(string)i.Operand])).ToList();

        foreach (var r in refs) r.Name = New(r.IsFieldRef ? Kind.Field : Kind.Method, r.Name);
        foreach (var m in methods)
        {
            if (m.ImplMap is { } import && UTF8String.IsNullOrEmpty(import.Name)) import.Name = m.Name;
            m.Name = New(Kind.Method, m.Name);
            foreach (var p in m.ParamDefs) p.Name = New(Kind.Param, p.Name ?? "");
            Generics(m.GenericParameters);

            // An override that needed an explicit entry only because its name was changed is an ordinary override again.
            if (m.IsVirtual)
                foreach (var o in m.Overrides.Where(o => o.MethodDeclaration.Name == m.Name && !(o.MethodDeclaration.DeclaringType.ResolveTypeDef()?.IsInterface ?? true)).ToList())
                {
                    m.Overrides.Remove(o);
                    m.IsReuseSlot = true;
                }
        }
        foreach (var t in types)
        {
            foreach (var f in t.Fields) f.Name = New(Kind.Field, f.Name);
            Generics(t.GenericParameters);
            var name = t.Name.String;
            int tick = name.IndexOf('`');
            t.Name = New(Kind.Type, BaseName(t)) + (tick < 0 ? "" : name[tick..]);
            if (t.DeclaringType == null) t.Namespace = NewNamespace(t.Namespace);
        }
        foreach (var (r, t) in resources) r.Name = t.FullName + ".resources";
        foreach (var (i, t) in literals) i.Operand = t.FullName;

        static void Generics(IList<GenericParam> ps)
        {
            foreach (var p in ps) if (IsObfuscated(p.Name)) p.Name = p.Number == 0 ? "T" : $"T{p.Number + 1}";
        }
    }
}
