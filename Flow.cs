using dnlib.DotNet.Emit;

/// Undoes code splicing and fake conditionals, and drops dead code.
static class Flow
{
    // A try/filter/handler range, or the whole method body.
    class Scope
    {
        public int Start, End;
        public List<Scope> Children = [];
        public List<Instruction> Output = [];
        public bool Live;
    }

    class Block
    {
        public List<Instruction> Code = [];
        public Scope? Try;                 // set when this block is a whole try statement
        public List<Scope> Handlers = [];  // its filters/handlers, kept right behind it
        public bool Falls;
        public required Instruction Leader;
    }

    public static IEnumerable<Instruction> Targets(Instruction i) => i.Operand switch
    {
        Instruction t => [t],
        IList<Instruction> ts => ts,
        _ => []
    };

    public static void Clean(CilBody body)
    {
        body.SimplifyBranches();
        do
        {
            RemoveRedundant(body);
            Relayout(body);
            RemoveRedundant(body);
        } while (FoldConstantBranches(body));
        body.UpdateInstructionOffsets();
    }

    static HashSet<Instruction> Referenced(CilBody body)
    {
        var set = body.Instructions.SelectMany(Targets).ToHashSet();
        foreach (var h in body.ExceptionHandlers)
            foreach (var i in new[] { h.TryStart, h.TryEnd, h.FilterStart, h.HandlerStart, h.HandlerEnd })
                if (i != null) set.Add(i);
        return set;
    }

    // Drops nops and branches to the next instruction.
    static void RemoveRedundant(CilBody body)
    {
        var ins = body.Instructions;
        var map = new Dictionary<Instruction, Instruction>();
        for (int i = ins.Count - 2; i >= 0; i--)
        {
            // Compare against the surviving successor, so chains collapse in one pass.
            var next = map.GetValueOrDefault(ins[i + 1], ins[i + 1]);
            if (ins[i].OpCode.Code == Code.Nop ||
                ins[i].OpCode.Code == Code.Br && Resolve((Instruction)ins[i].Operand) == next)
                map[ins[i]] = next;
        }
        if (map.Count == 0) return;

        Instruction Resolve(Instruction i) => map.GetValueOrDefault(i, i);
        foreach (var i in ins)
        {
            if (i.Operand is Instruction t) i.Operand = Resolve(t);
            else if (i.Operand is IList<Instruction> ts) i.Operand = ts.Select(Resolve).ToArray();
        }
        foreach (var h in body.ExceptionHandlers)
        {
            h.TryStart = Resolve(h.TryStart);
            h.HandlerStart = Resolve(h.HandlerStart);
            if (h.TryEnd != null) h.TryEnd = Resolve(h.TryEnd);
            if (h.FilterStart != null) h.FilterStart = Resolve(h.FilterStart);
            if (h.HandlerEnd != null) h.HandlerEnd = Resolve(h.HandlerEnd);
        }
        var kept = ins.Where(i => !map.ContainsKey(i)).ToList();
        ins.Clear();
        foreach (var i in kept) ins.Add(i);
    }

    // "ldc; [dup;] brtrue/brfalse" always goes one way.
    static bool FoldConstantBranches(CilBody body)
    {
        var ins = body.Instructions;
        var referenced = Referenced(body);
        bool changed = false;
        for (int i = 1; i < ins.Count; i++)
        {
            bool brtrue = ins[i].OpCode.Code == Code.Brtrue;
            if (!brtrue && ins[i].OpCode.Code != Code.Brfalse || referenced.Contains(ins[i])) continue;
            var load = ins[i - 1];
            if (load.OpCode.Code == Code.Dup)
            {
                // The ldc stays on the stack for its other consumer; only the dup goes.
                if (i < 2 || referenced.Contains(load)) continue;
                load = ins[i - 2];
            }
            if (!load.IsLdcI4()) continue;

            bool taken = load.GetLdcI4Value() != 0 == brtrue;
            Nop(ins[i - 1]);
            if (taken) ins[i].OpCode = OpCodes.Br; else Nop(ins[i]);
            changed = true;
        }
        return changed;
    }

    public static void Nop(Instruction i) { i.OpCode = OpCodes.Nop; i.Operand = null; }

    static bool EndsFlow(Instruction i) => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw;

    // Moves blocks reached only by one "br" back behind that br, scope by scope, and drops unreachable blocks.
    static void Relayout(CilBody body)
    {
        var ins = body.Instructions.ToList();
        var index = new Dictionary<Instruction, int>();
        for (int i = 0; i < ins.Count; i++) index[ins[i]] = i;
        int At(Instruction? i) => i == null ? ins.Count : index[i];

        var refs = new Dictionary<Instruction, List<int>>();
        for (int i = 0; i < ins.Count; i++)
            foreach (var t in Targets(ins[i]))
                (refs.TryGetValue(t, out var l) ? l : refs[t] = []).Add(i);

        // Scope tree. Clauses sharing one try range share its scope.
        var tries = new Dictionary<(int, int), Scope>();
        var clauses = new List<(ExceptionHandler H, Scope Try, Scope? Filter, Scope Handler)>();
        var all = new List<Scope>();
        Scope New(int s, int e) { var x = new Scope { Start = s, End = e }; all.Add(x); return x; }
        foreach (var h in body.ExceptionHandlers)
        {
            var range = (At(h.TryStart), At(h.TryEnd));
            if (!tries.TryGetValue(range, out var t)) tries[range] = t = New(range.Item1, range.Item2);
            clauses.Add((h, t, h.FilterStart == null ? null : New(At(h.FilterStart), At(h.HandlerStart)), New(At(h.HandlerStart), At(h.HandlerEnd))));
        }
        var root = new Scope { Start = 0, End = ins.Count, Live = true };
        foreach (var s in all.OrderBy(s => s.Start).ThenByDescending(s => s.End))
        {
            var parent = root;
            while (parent.Children.LastOrDefault() is { } c && s.Start < c.End)
            {
                if (s.End > c.End) throw new InvalidOperationException("overlapping exception regions");
                parent = c;
            }
            parent.Children.Add(s);
        }

        Layout(root);

        body.Instructions.Clear();
        foreach (var i in root.Output) body.Instructions.Add(i);
        var pos = new Dictionary<Instruction, int>();
        for (int i = 0; i < root.Output.Count; i++) pos[root.Output[i]] = i;
        Instruction? After(Scope s) => pos[s.Output[^1]] + 1 is var n && n < root.Output.Count ? root.Output[n] : null;
        foreach (var (h, t, f, c) in clauses)
        {
            if (!t.Live) { body.ExceptionHandlers.Remove(h); continue; }
            h.TryStart = t.Output[0]; h.TryEnd = After(t);
            h.FilterStart = f?.Output[0];
            h.HandlerStart = c.Output[0]; h.HandlerEnd = After(c);
        }

        void Layout(Scope scope)
        {
            scope.Live = true;
            var handlerScopes = clauses.SelectMany(c => new[] { c.Filter, c.Handler }).ToHashSet();
            var blocks = new List<Block>();
            var owner = new Dictionary<int, Block>();
            var children = scope.Children.ToDictionary(c => c.Start);
            Block? cur = null;
            for (int i = scope.Start; i < scope.End;)
            {
                if (children.TryGetValue(i, out var child))
                {
                    if (!handlerScopes.Contains(child))
                    {
                        if (cur != null) cur.Falls = true;
                        var b = new Block { Leader = ins[i], Try = child };
                        foreach (var c in clauses.Where(c => c.Try == child))
                        {
                            if (c.Filter != null) b.Handlers.Add(c.Filter);
                            b.Handlers.Add(c.Handler);
                        }
                        foreach (var s in b.Handlers.Prepend(child))
                            for (int k = s.Start; k < s.End; k++) owner[k] = b;
                        blocks.Add(b);
                    }
                    cur = null;
                    i = child.End;
                    continue;
                }
                if (cur == null || refs.ContainsKey(ins[i]))
                {
                    if (cur != null) cur.Falls = true;
                    blocks.Add(cur = new Block { Leader = ins[i] });
                }
                cur.Code.Add(ins[i]);
                owner[i] = cur;
                if (EndsFlow(ins[i])) cur = null;
                i++;
            }
            if (cur != null) throw new InvalidOperationException("code falls out of its region");

            var order = new Dictionary<Block, int>();
            for (int i = 0; i < blocks.Count; i++) order[blocks[i]] = i;

            // Reachability: entry, plus blocks entered from outside (VB can leave a handler into its try).
            var live = new HashSet<Block>();
            var work = new Stack<Block>();
            void Mark(Block b) { if (live.Add(b)) work.Push(b); }
            Mark(blocks[0]);
            foreach (var (t, from) in refs)
                if (owner.TryGetValue(index[t], out var b) && from.Any(f => f < scope.Start || f >= scope.End)) Mark(b);
            while (work.TryPop(out var b))
            {
                if (b.Falls) Mark(blocks[order[b] + 1]);
                IEnumerable<Instruction> code = b.Code;
                if (b.Try != null)
                {
                    foreach (var s in b.Handlers.Prepend(b.Try)) Layout(s);
                    code = b.Handlers.Prepend(b.Try).SelectMany(s => s.Output);
                }
                foreach (var t in code.SelectMany(Targets))
                    if (owner.TryGetValue(index[t], out var o)) Mark(o);
            }

            var placed = new HashSet<Block>();
            foreach (var start in blocks.Where(live.Contains))
                for (var b = start; b != null && placed.Add(b);)
                {
                    if (b.Try != null)
                    {
                        foreach (var s in b.Handlers.Prepend(b.Try)) scope.Output.AddRange(s.Output);
                        b = null;
                        continue;
                    }
                    scope.Output.AddRange(b.Code);
                    if (b.Falls)
                    {
                        var next = blocks[order[b] + 1];
                        if (placed.Contains(next)) scope.Output.Add(OpCodes.Br.ToInstruction(next.Leader));
                        b = next;
                        continue;
                    }
                    var last = b.Code[^1];
                    b = last.OpCode.Code == Code.Br && last.Operand is Instruction to
                        && refs[to].Count == 1 && owner.TryGetValue(index[to], out var o) && o.Leader == to && o != blocks[0]
                        && !(order[o] > 0 && blocks[order[o] - 1] is { Falls: true } p && live.Contains(p))
                        ? o : null;
                }
        }
    }
}
