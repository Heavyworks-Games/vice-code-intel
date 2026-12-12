using System.IO.Compression;
using System.Text;

namespace CodeIntel;

/// <summary>Saves the symbol graph between runs (compact binary, strings stored once), so a restart only re-reads changed files.</summary>
static class IndexStore
{
    const int Version = 7;

    public static void Save(CodeIndex index, string path, string key)
    {
        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(gz, Encoding.UTF8))
        {
            var strings = new Dictionary<string, int>(StringComparer.Ordinal);
            var table = new List<string>();
            int S(string? s)
            {
                s ??= "";
                if (!strings.TryGetValue(s, out var i)) { i = table.Count; strings[s] = i; table.Add(s); }
                return i;
            }
            // collect strings first
            var syms = index.Symbols.Values.ToList();
            foreach (var s in syms) { S(s.Id); S(s.Kind); S(s.Name); S(s.Display); S(s.ContainerId); S(s.Namespace); S(s.Project); foreach (var l in s.Locs) { S(l.File); S(l.Hash); } foreach (var a in s.Attrs) S(a); foreach (var b in s.Bases) S(b); }
            foreach (var f in index.Files.Values) { S(f.Path); S(f.Project); S(f.Hash); foreach (var d in f.Declared) S(d); foreach (var e in f.Edges) { S(e.From); S(e.To); } }
            foreach (var t in index.TestProjects) S(t);

            w.Write(Version);
            w.Write(key);
            w.Write(table.Count);
            foreach (var s in table) w.Write(s);
            w.Write(index.TestProjects.Count);
            foreach (var t in index.TestProjects) w.Write(S(t));
            w.Write(syms.Count);
            foreach (var s in syms)
            {
                w.Write(S(s.Id)); w.Write(S(s.Kind)); w.Write(S(s.Name)); w.Write(S(s.Display)); w.Write(S(s.ContainerId)); w.Write(S(s.Namespace)); w.Write(S(s.Project));
                w.Write((byte)((s.IsType ? 1 : 0) | (s.IsTest ? 2 : 0)));
                w.Write(s.Locs.Count);
                foreach (var l in s.Locs) { w.Write(S(l.File)); w.Write(l.Line); w.Write(l.Start); w.Write(l.End); w.Write(S(l.Hash)); }
                w.Write((ushort)s.Mods); w.Write(s.Cx);
                w.Write(s.Attrs.Count); foreach (var a in s.Attrs) w.Write(S(a));
                w.Write(s.Bases.Count); foreach (var b in s.Bases) w.Write(S(b));
            }
            w.Write(index.Files.Count);
            foreach (var f in index.Files.Values)
            {
                w.Write(S(f.Path)); w.Write(S(f.Project)); w.Write(S(f.Hash));
                w.Write(f.Declared.Count);
                foreach (var d in f.Declared) w.Write(S(d));
                w.Write(f.Edges.Count);
                foreach (var e in f.Edges) { w.Write(S(e.From)); w.Write(S(e.To)); w.Write((byte)e.Kind); w.Write(e.Line); w.Write((byte)e.Use); }
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static CodeIndex? Load(string path, string key)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(new BufferedStream(gz, 1 << 16), Encoding.UTF8);
            if (r.ReadInt32() != Version || r.ReadString() != key) return null;
            var table = new string[r.ReadInt32()];
            for (var i = 0; i < table.Length; i++) table[i] = string.Intern(r.ReadString());
            string S() => table[r.ReadInt32()];
            string? N() { var s = S(); return s.Length == 0 ? null : s; }
            var index = new CodeIndex();
            var nt = r.ReadInt32();
            for (var i = 0; i < nt; i++) index.TestProjects.Add(S());
            var ns = r.ReadInt32();
            for (var i = 0; i < ns; i++)
            {
                var s = new Sym { Id = S(), Kind = S(), Name = S(), Display = S(), ContainerId = N(), Namespace = S(), Project = S() };
                var flags = r.ReadByte();
                s.IsType = (flags & 1) != 0;
                s.IsTest = (flags & 2) != 0;
                var nl = r.ReadInt32();
                for (var j = 0; j < nl; j++) s.Locs.Add(new Loc { File = S(), Line = r.ReadInt32(), Start = r.ReadInt32(), End = r.ReadInt32(), Hash = S() });
                s.Mods = (Mod)r.ReadUInt16(); s.Cx = r.ReadInt32();
                var na = r.ReadInt32(); for (var j = 0; j < na; j++) s.Attrs.Add(S());
                var nb = r.ReadInt32(); for (var j = 0; j < nb; j++) s.Bases.Add(S());
                index.Symbols[s.Id] = s;
            }
            var nf = r.ReadInt32();
            for (var i = 0; i < nf; i++)
            {
                var f = new FileRec { Path = S(), Project = S(), Hash = S() };
                var nd = r.ReadInt32();
                for (var j = 0; j < nd; j++) f.Declared.Add(S());
                var ne = r.ReadInt32();
                for (var j = 0; j < ne; j++) f.Edges.Add(new Edge { From = S(), To = S(), Kind = (EdgeKind)r.ReadByte(), File = f.Path, Line = r.ReadInt32(), Use = (UseCtx)r.ReadByte() });
                index.Files[f.Path] = f;
                foreach (var e in f.Edges)
                {
                    if (!index.Out.TryGetValue(e.From, out var o)) index.Out[e.From] = o = new();
                    o.Add(e);
                    if (!index.In.TryGetValue(e.To, out var n)) index.In[e.To] = n = new();
                    n.Add(e);
                }
                index.EdgeCount += f.Edges.Count;
            }
            return index;
        }
        catch { return null; }
    }
}
