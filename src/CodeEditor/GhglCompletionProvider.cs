using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Rhino.Display;

namespace ghgl.CodeEditor
{
    internal static class GhglCompletionProvider
    {
        static string[] _keywords = null;
        static string[] _builtins = null;
        static string[] _slangKeywords = null;
        static string[] _slangBuiltins = null;

        private static string WordAtPosition(string txt, int pos)
        {
	        if (string.IsNullOrWhiteSpace(txt)) return "";
	        if (pos < 0 || pos > txt.Length) return "";

            char[] whitespaceChars = new char[]{' ', '\t'};

	        string txtBeforeCursor = txt.Substring(0,pos);
            int idxWs = txtBeforeCursor.LastIndexOfAny(whitespaceChars);
	        int wordStart = idxWs == -1
                ? 0
                : idxWs + 1;

	        idxWs = txt.Substring(pos).IndexOfAny(whitespaceChars);
	        int wordEnd = idxWs == -1
	        	? txt.Length
	        	: idxWs + txtBeforeCursor.Length;

	        int wordLength = wordEnd - wordStart;
	        return txt.Substring(wordStart, wordLength);
        }

        public static readonly char[] Triggers = new char[] { ' ', '_' };
        public static readonly char[] SlangTriggers = new char[] { ' ', '_', '.', ':' };

        public static Task<string[]> GetCompletion(string code, int position, char ch)
        {
           string word = WordAtPosition(code, position);
           if (_keywords == null)
           {
               string kw0 = "attribute layout uniform float int bool vec2 vec3 vec4 " +
                   "mat4 in out sampler2D if else return void flat discard";
               _keywords = kw0.Split(new char[] { ' ' });
               Array.Sort(_keywords);
           }
           if (_builtins == null)
           {
               var bis = BuiltIn.GetUniformBuiltIns();
               bis.AddRange(BuiltIn.GetAttributeBuiltIns());
               _builtins = new string[bis.Count];
               for (int i = 0; i < bis.Count; i++)
                   _builtins[i] = bis[i].Name;
               Array.Sort(_builtins);
           }
           return Task.FromResult(FindMatches(word, word.StartsWith("_") ? _builtins : _keywords));
        }

        public static Task<string[]> GetSlangCompletion(string code, int position, char ch)
        {
           if (FindModuleItems(code, position, out string[] items))
               return Task.FromResult(items);
           if (ch == '.' || ch == ':')
               return Task.FromResult(Array.Empty<string>());
           string word = IdentifierBefore(code, position);
           if (_slangKeywords == null)
           {
               string keywords = "import uniform struct float float2 float3 float4 float3x3 float4x4 int int2 int3 int4 " +
                   "uint uint2 uint3 uint4 bool Texture2D SamplerState StructuredBuffer RWStructuredBuffer RWTexture2D Texture3D RWTexture3D InterlockedAdd SV_DispatchThreadID numthreads SV_Position SV_Target " +
                   "SV_VertexID SV_InstanceID SV_IsFrontFace mul normalize dot cross lerp saturate frac " +
                   "if else for return void nointerpolation discard const static";
               _slangKeywords = keywords.Split(' ');
               Array.Sort(_slangKeywords);
               var names = new List<string>();
               foreach (var builtin in SlangBuiltIn.Uniforms)
                   names.Add(builtin.Name);
               foreach (var builtin in SlangBuiltIn.ComputeUniforms)
                   names.Add(builtin.Name);
               foreach (var builtin in SlangBuiltIn.VertexInputs)
                   names.Add(builtin.Name);
               names.Sort();
               _slangBuiltins = names.ToArray();
           }
           if (!word.StartsWith("_"))
               return Task.FromResult(FindMatches(word, _slangKeywords));
           return Task.FromResult(FindMatches(word, _slangBuiltins.Concat(ComputeNames(code)).Distinct().OrderBy(n => n).ToArray()));
        }

        static string IdentifierBefore(string code, int position)
        {
            if (code == null || position < 0 || position > code.Length)
                return "";
            int start = position;
            while (start > 0 && (char.IsLetterOrDigit(code[start - 1]) || code[start - 1] == '_'))
                start--;
            return code.Substring(start, position - start);
        }

        /// <summary>Names that ghgl knows because of the variables and functions in the code of a GL Compute component</summary>
        static IEnumerable<string> ComputeNames(string code)
        {
            code = ComputeProgram.RemoveComments(code);
            foreach (Match match in Regex.Matches(code, @"\bRW(StructuredBuffer|Texture2D|Texture3D)\s*<\s*(\w+)\s*>\s*(\w+(?:\s*,\s*\w+)*)\s*;"))
            {
                foreach (string name in match.Groups[3].Value.Split(',').Select(n => n.Trim()))
                {
                    yield return ComputeIteration.PreviousPrefix + name;
                    if (match.Groups[1].Value == "StructuredBuffer" && (match.Groups[2].Value == "float3" || match.Groups[2].Value == "float4"))
                        yield return ShaderInputs.NeighborsPrefix + name;
                }
            }
            var functions = Regex.Matches(code, @"\[\s*shader\s*\(\s*""compute""\s*\)\s*\]\s*(?:\[[^\]]*\]\s*)*void\s+(\w+)");
            if (functions.Count < 2)
                yield break;
            foreach (Match match in functions)
            {
                yield return ComputeIteration.CountPrefix + match.Groups[1].Value;
                yield return ComputeIteration.RepeatPrefix + match.Groups[1].Value;
            }
        }

        /// <summary>
        /// Get the names of modules after "import", and what is in the imported ones after "Rhino::"
        /// </summary>
        /// <returns>false if the position is not after one of these</returns>
        static bool FindModuleItems(string code, int position, out string[] items)
        {
            items = null;
            if (code == null || position < 0 || position > code.Length)
                return false;
            string line = code.Substring(0, position);
            line = line.Substring(line.LastIndexOfAny(new[] { '\r', '\n' }) + 1);

            var import = Regex.Match(line, @"^\s*import\s+([\w.]*)$");
            if (import.Success)
            {
                // The editor only replaces the part after the last dot
                string typed = import.Groups[1].Value;
                string start = typed.Substring(0, typed.LastIndexOf('.') + 1);
                items = ShaderLibrary.GetRhinoModuleNames().Where(n => n.StartsWith(start, StringComparison.Ordinal))
                    .Select(n => n.Substring(start.Length)).ToArray();
                return true;
            }

            var member = Regex.Match(line, @"\bRhino::(\w*)$");
            if (!member.Success)
                return false;
            var imported = Regex.Matches(code, @"^\s*import\s+([\w.]+)\s*;", RegexOptions.Multiline).Cast<Match>().Select(m => m.Groups[1].Value);
            items = imported.Distinct().SelectMany(PublicNames)
                .Where(n => n.StartsWith(member.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Distinct().OrderBy(n => n).ToArray();
            return true;
        }

        /// <summary>Functions and structs that a module from Rhino has. Members of structs are not in the list</summary>
        static IEnumerable<string> PublicNames(string module)
        {
            string source = ShaderLibrary.GetRhinoModuleSource(module);
            if (source == null)
                return Array.Empty<string>();
            // Everything is in a namespace, so members of structs are indented more
            return Regex.Matches(source, @"^ {0,2}public\s+(?:struct\s+(\w+)|[\w<>]+\s+(\w+)\s*\()", RegexOptions.Multiline)
                .Cast<Match>().Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        }

        static string[] FindMatches(string word, string[] list)
        {
           List<string> items = new List<string>();
           foreach (var kw in list)
           {
               int startIndex = 0;
               bool add = true;
               foreach (var c in word)
               {
                   startIndex = kw.IndexOf(c, startIndex);
                   if (startIndex < 0)
                   {
                       add = false;
                       break;
                   }
               }
               if (add)
                   items.Add(kw);
           }
          return items.ToArray();
        }
    }
}
