using System;
using System.Collections.Generic;
using System.Threading.Tasks;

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
           string word = WordAtPosition(code, position);
           if (_slangKeywords == null)
           {
               string keywords = "uniform struct float float2 float3 float4 float3x3 float4x4 int int2 int3 int4 " +
                   "uint uint2 uint3 uint4 bool Texture2D SamplerState StructuredBuffer RWStructuredBuffer SV_DispatchThreadID numthreads SV_Position SV_Target " +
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
           return Task.FromResult(FindMatches(word, word.StartsWith("_") ? _slangBuiltins : _slangKeywords));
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
