// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Bimbridge.Protocol;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// Dynamic C# inside AutoCAD (same compiler as the Revit runner, loaded on first use from roslyn\). The body receives
    /// Doc, Db, Ed and Tr (an open transaction): mode=query always aborts it, mode=write commits it when the body returns.
    /// Blocked by the same "block C# injection" switch as Revit.
    /// </summary>
    internal static class AcadExec
    {
        private static MethodInfo _compile;
        private static readonly Dictionary<string, Assembly> Cache = new Dictionary<string, Assembly>();

        private const string Template = @"using System; using System.Linq; using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices; using Autodesk.AutoCAD.DatabaseServices; using Autodesk.AutoCAD.EditorInput; using Autodesk.AutoCAD.Geometry; using Autodesk.AutoCAD.Colors;
public static class BimbridgeAcadScript { public static object Run(Document Doc, Database Db, Editor Ed, Transaction Tr) {
#line 1
%BODY%
} }";

        public static Dictionary<string, object> Run(Document doc, IDictionary<string, object> a)
        {
            var code = Arg.GetString(a, "code") ?? throw new ArgumentException("exec: code=");
            var mode = (Arg.GetString(a, "mode") ?? "query").ToLowerInvariant();
            if (mode != "query" && mode != "run") throw new ArgumentException("exec: mode=query (always rolled back) or run (commits)");
            var body = code.Contains("return ") ? code : code + "\nreturn null;";
            var src = Template.Replace("%BODY%", body);
            var key = Hash(src);
            var sw = Stopwatch.StartNew();
            string[] diags = new string[0];
            if (!Cache.TryGetValue(key, out var asm))
            {
                var bytes = Compile(src, out diags);
                if (bytes == null) throw new ArgumentException("exec: does not compile:\n" + string.Join("\n", diags.Take(10)));
                asm = Assembly.Load(bytes);
                Cache[key] = asm;
            }
            var compileMs = sw.ElapsedMilliseconds;
            var run = asm.GetType("BimbridgeAcadScript").GetMethod("Run");
            object result;
            var db = doc.Database;
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                try { result = run.Invoke(null, new object[] { doc, db, doc.Editor, tr }); }
                catch (TargetInvocationException ex) { tr.Abort(); throw new ArgumentException("exec: the script failed and was rolled back: " + ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message); }
                if (mode == "run") tr.Commit(); else tr.Abort();
            }
            return new Dictionary<string, object>
            {
                ["mode"] = mode, ["applied"] = mode == "run", ["result"] = Plain(result), ["compile_ms"] = compileMs,
                ["total_ms"] = sw.ElapsedMilliseconds, ["warnings"] = diags.Cast<object>().ToList(),
            };
        }

        private static object Plain(object v)
        {
            if (v == null || v is string || v is bool || v is long || v is int || v is double) return v;
            if (v is System.Collections.IDictionary d) { var o = new Dictionary<string, object>(); foreach (System.Collections.DictionaryEntry e in d) o[Convert.ToString(e.Key)] = Plain(e.Value); return o; }
            if (v is System.Collections.IEnumerable en) return en.Cast<object>().Take(5000).Select(Plain).ToList();
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Hash(string s) { using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", ""); }

        private static byte[] Compile(string src, out string[] diagnostics)
        {
            if (_compile == null)
            {
                var dir = Path.Combine(Path.GetDirectoryName(typeof(AcadExec).Assembly.Location), "roslyn");
                var scripting = Assembly.LoadFrom(Path.Combine(dir, "Bimbridge.Scripting.dll"));
                _compile = scripting.GetType("Bimbridge.Scripting.Compiler").GetMethod("Compile");
            }
            var refs = AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
                .Select(x => x.Location).Where(p => File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var args = new object[] { src, refs, "BimbridgeAcad_" + Guid.NewGuid().ToString("N").Substring(0, 8), null, null, 0L };
            var bytes = (byte[])_compile.Invoke(null, args);
            diagnostics = (string[])args[3] ?? new string[0];
            return bytes;
        }
    }
}
