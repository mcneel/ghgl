using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Rhino.Display;

namespace ghgl
{
    /// <summary>
    /// The compute functions in the code of a component. Rhino compiles one function at a time, so
    /// there is a ShaderProgram for each of them. They run in the order that they are in the code.
    /// </summary>
    class ComputeProgram : IDisposable
    {
        public ComputeProgram(string source)
        {
            Source = source;
            // Rhino has to read the code to find the names, so only do that when there can be several
            var names = Regex.Matches(source, @"\[\s*shader\s*\(\s*""compute""\s*\)\s*\]").Count > 1 ?
                ShaderProgram.GetComputeFunctions(source, null) : Array.Empty<string>();
            // Without a name the variables that are not used are parameters too. There are no names when
            // the code has errors, and compiling all of it reports them
            Functions = names.Length > 1 ?
                names.Select(n => new ShaderProgram(source, null, n)).ToList() :
                new List<ShaderProgram> { new ShaderProgram(source) };
        }

        public string Source { get; }

        /// <summary>There is always at least one. ComputeFunction is empty when it is the only one</summary>
        public IReadOnlyList<ShaderProgram> Functions { get; }

        public bool HasSeveral => Functions.Count > 1;

        /// <summary>
        /// Variables that at least one of the functions uses, in the order that they are declared
        /// </summary>
        public IReadOnlyList<ShaderParameter> Parameters { get; private set; } = Array.Empty<ShaderParameter>();

        public bool IsCompiled => Functions.All(f => f.IsCompiled);

        public bool IsCompute => Functions.All(f => f.IsCompute);

        public bool Compile(DisplayTechnology technology)
        {
            bool rc = true;
            foreach (var function in Functions)
                rc = function.Compile(technology) && rc; // all of them, to get every error
            Parameters = HasSeveral ? JoinParameters() : Functions[0].Parameters;
            return rc;
        }

        /// <summary>Errors and warnings. The ones that several functions have are only in this once</summary>
        public IReadOnlyList<ShaderDiagnostic> Diagnostics => FindDiagnostics().Select(d => d.Diagnostic).ToList();

        public IEnumerable<CompileError> Errors => FindDiagnostics().Where(d => d.Diagnostic.IsError).Select(d =>
            d.Function == null ? new CompileError(d.Diagnostic) : new CompileError($"{d.Function}: {d.Diagnostic.Message.Trim()}"));

        // Function is null when the diagnostic has a location, or when there is only one function
        List<(string Function, ShaderDiagnostic Diagnostic)> FindDiagnostics()
        {
            var rc = new List<(string, ShaderDiagnostic)>();
            var known = new HashSet<string>();
            foreach (var function in Functions)
            {
                foreach (var diagnostic in function.Diagnostics)
                {
                    string name = HasSeveral && diagnostic.Line < 1 ? function.ComputeFunction : null;
                    if (known.Add($"{name}:{diagnostic.ModuleName}:{diagnostic.Line}:{diagnostic.Column}:{diagnostic.IsError}:{diagnostic.Message}"))
                        rc.Add((name, diagnostic));
                }
            }
            return rc;
        }

        List<ShaderParameter> JoinParameters()
        {
            string code = RemoveComments(Source);
            int FindDeclaration(string name)
            {
                int dot = name.IndexOf('.');
                var match = Regex.Match(code, $@"\b{Regex.Escape(dot < 0 ? name : name.Substring(0, dot))}\b");
                return match.Success ? match.Index : -1; // -1 for a variable of a module, which is imported at the start
            }
            // OrderBy does not change the order of the members of a struct
            return Functions.SelectMany(f => f.Parameters).GroupBy(p => p.Name).Select(g => g.First())
                .OrderBy(p => FindDeclaration(p.Name)).ToList();
        }

        public static string RemoveComments(string code) => Regex.Replace(code, @"//[^\n]*|/\*.*?\*/", " ", RegexOptions.Singleline);

        public void Dispose()
        {
            foreach (var function in Functions)
                function.Dispose();
        }
    }
}
