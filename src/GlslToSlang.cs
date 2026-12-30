using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ghgl
{
    /// <summary>
    /// Translates a GLSL vertex and fragment shader to one Slang source.
    /// </summary>
    /// <remarks>
    /// Operators mean different things in the two languages depending on the type of their operands,
    /// so this parses the code and works out the type of every expression. Everything that does not
    /// need to change, including comments, stays the way it was written.
    ///
    /// These are different in Slang shaders drawn by Rhino
    /// - matrices are multiplied with mul(), and matrix[i] is a row instead of a column
    /// - (0,0) is the lower left of an image and the upper left of the frame. It is the other way
    ///   around in GLSL shaders drawn by ghgl. Both are flipped, so there is one way to read a texture
    /// - SV_Position and the mouse position start at the upper left of the viewport
    /// - z in clipping coordinates goes from 0 to w instead of from -w to w
    /// - == and != compare vectors by component
    /// - both functions are in one source, so names can not be used for different things in each
    ///
    /// This file does not use anything from Rhino, so it can be tested without it.
    /// </remarks>
    static class GlslToSlang
    {
        public class Result
        {
            /// <summary>null if there are errors</summary>
            public string Code { get; set; }
            /// <summary>Reasons that the shader can not be converted</summary>
            public List<string> Errors { get; } = new List<string>();
            /// <summary>Things that need to be looked at</summary>
            public List<string> Warnings { get; } = new List<string>();
        }

        /// <param name="vertexCode"></param>
        /// <param name="fragmentCode"></param>
        /// <param name="hasInput">
        /// true if there is an input for the uniform with this name. Slang shaders do not have default
        /// values for uniforms, so ones with a default and without an input become constants.
        /// </param>
        public static Result Convert(string vertexCode, string fragmentCode, Func<string, bool> hasInput)
        {
            var result = new Result();
            if (string.IsNullOrWhiteSpace(vertexCode))
                result.Errors.Add("There is no vertex shader");
            if (string.IsNullOrWhiteSpace(fragmentCode))
                result.Errors.Add("There is no fragment shader");
            if (result.Errors.Count > 0)
                return result;
            // Names from early versions of ghgl
            foreach (var name in new[] { "Color", "Depth" })
            {
                if (hasInput($"_initial{name}Buffer"))
                    continue;
                string pattern = $@"\b_initial{name}Buffer\b";
                string newName = $"_{name.ToLowerInvariant()}Buffer";
                vertexCode = System.Text.RegularExpressions.Regex.Replace(vertexCode, pattern, newName);
                fragmentCode = System.Text.RegularExpressions.Regex.Replace(fragmentCode, pattern, newName);
            }

            try
            {
                // Names in the result depend on how both shaders use them, so find that out first
                var vertex = new Stage(vertexCode, true, null);
                vertex.Parse();
                var fragment = new Stage(fragmentCode, false, null);
                fragment.Parse();

                var plan = new Plan(vertex, fragment);
                vertex = new Stage(vertexCode, true, plan);
                vertex.Parse();
                fragment = new Stage(fragmentCode, false, plan);
                fragment.Parse();
                string code = new Writer(plan, vertex, fragment, hasInput, result).Write();
                foreach (string warning in vertex.Warnings.Concat(fragment.Warnings))
                {
                    if (!result.Warnings.Contains(warning))
                        result.Warnings.Add(warning);
                }
                if (result.Errors.Count == 0)
                    result.Code = code;
            }
            catch (ConvertException e)
            {
                result.Errors.Add(e.Message);
            }
            return result;
        }

        class ConvertException : Exception
        {
            public ConvertException(string message) : base(message) { }
        }

        #region Types
        /// <summary>Type of an expression. Never changed after it is made</summary>
        class GType
        {
            public string Base;    // float, int, uint, bool, void, sampler2D, or the name of a struct or block
            public int Rows = 1;   // components in a vector or in each column of a matrix
            public int Columns = 1;
            public int Arrays;     // number of array dimensions

            public bool IsNumeric => Arrays == 0 && (Base == "float" || Base == "int" || Base == "uint" || Base == "bool" || Base == "double");
            public bool IsMatrix => IsNumeric && Columns > 1;
            public bool IsVector => IsNumeric && Columns == 1 && Rows > 1;
            public bool IsScalar => IsNumeric && Columns == 1 && Rows == 1;

            public GType Element()
            {
                if (Arrays > 0)
                    return new GType { Base = Base, Rows = Rows, Columns = Columns, Arrays = Arrays - 1 };
                if (IsMatrix)
                    return Make(Base, Rows);
                return IsVector ? Make(Base, 1) : Unknown;
            }
            public GType ArrayOf(int dimensions) => dimensions == 0 ? this :
                new GType { Base = Base, Rows = Rows, Columns = Columns, Arrays = Arrays + dimensions };
            public GType WithBase(string name) => new GType { Base = name, Rows = Rows, Columns = Columns, Arrays = Arrays };

            public static GType Make(string name, int rows = 1, int columns = 1) => new GType { Base = name, Rows = rows, Columns = columns };

            public static readonly GType Unknown = Make("?");
            public static readonly GType Float = Make("float");
            public static readonly GType Int = Make("int");
            public static readonly GType Bool = Make("bool");

            /// <summary>Slang name without array dimensions</summary>
            public string Slang
            {
                get
                {
                    if (Base == "sampler2D")
                        return "Texture2D";
                    return Columns > 1 ? $"{Base}{Rows}x{Columns}" : Rows > 1 ? $"{Base}{Rows}" : Base;
                }
            }

            static readonly Dictionary<string, GType> _builtIn = CreateBuiltIn();
            static Dictionary<string, GType> CreateBuiltIn()
            {
                var rc = new Dictionary<string, GType>();
                foreach (string name in new[] { "void", "float", "int", "uint", "bool", "double", "sampler2D" })
                    rc[name] = Make(name);
                for (int i = 2; i <= 4; i++)
                {
                    rc[$"vec{i}"] = Make("float", i);
                    rc[$"ivec{i}"] = Make("int", i);
                    rc[$"uvec{i}"] = Make("uint", i);
                    rc[$"bvec{i}"] = Make("bool", i);
                    rc[$"dvec{i}"] = Make("double", i);
                    rc[$"mat{i}"] = Make("float", i, i);
                    for (int rows = 2; rows <= 4; rows++)
                        rc[$"mat{i}x{rows}"] = Make("float", rows, i);
                }
                return rc;
            }
            public static bool TryGetBuiltIn(string glsl, out GType type) => _builtIn.TryGetValue(glsl, out type);
        }
        #endregion

        #region Tokens
        enum TokenKind { Identifier, Number, Symbol, End }

        class Token
        {
            public TokenKind Kind;
            public string Original;
            public string Text;     // what it is replaced with
            public string Leading;  // white space, comments and directives in front of it
            public string Trailing = ""; // a comment after it on the same line
            public int Line;
        }

        static readonly string[] _symbols =
        {
            "<<=", ">>=", "++", "--", "<=", ">=", "==", "!=", "&&", "||", "^^", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<", ">>"
        };

        static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        class Lexer
        {
            readonly string _code;
            readonly string _stageName;
            readonly Dictionary<string, string> _macros;

            public Lexer(string code, string stageName, Dictionary<string, string> macros)
            {
                _code = code.Replace("\r\n", "\n").Replace('\r', '\n');
                _stageName = stageName;
                _macros = macros;
            }

            public List<Token> Read()
            {
                var rc = new List<Token>();
                int line = 1;
                int i = 0;
                bool lineStart = true;
                var leading = new StringBuilder();
                while (true)
                {
                    // white space, comments and directives
                    while (i < _code.Length)
                    {
                        char c = _code[i];
                        if (c == '\n')
                        {
                            line++;
                            lineStart = true;
                            leading.Append(c);
                            i++;
                        }
                        else if (char.IsWhiteSpace(c) || c == '\0')
                        {
                            leading.Append(c == '\0' ? ' ' : c);
                            i++;
                        }
                        else if (IsComment(i))
                        {
                            int end = CommentEnd(i);
                            string comment = _code.Substring(i, end - i);
                            line += comment.Count(x => x == '\n');
                            leading.Append(comment);
                            i = end;
                        }
                        else if (c == '#' && lineStart)
                        {
                            int end = i;
                            while (end < _code.Length && _code[end] != '\n')
                            {
                                if (_code[end] == '\\' && end + 1 < _code.Length && _code[end + 1] == '\n')
                                {
                                    line++;
                                    end++;
                                }
                                end++;
                            }
                            leading.Append(Directive(_code.Substring(i, end - i)));
                            i = end;
                        }
                        else
                            break;
                    }

                    var token = new Token { Kind = TokenKind.End, Line = line, Leading = leading.ToString(), Original = "", Text = "" };
                    leading.Clear();
                    rc.Add(token);
                    if (i >= _code.Length)
                        return rc;

                    lineStart = false;
                    int start = i;
                    char first = _code[i];
                    if (char.IsDigit(first) || (first == '.' && i + 1 < _code.Length && char.IsDigit(_code[i + 1])))
                    {
                        token.Kind = TokenKind.Number;
                        bool hex = first == '0' && i + 1 < _code.Length && (_code[i + 1] == 'x' || _code[i + 1] == 'X');
                        while (i < _code.Length && (IsNameChar(_code[i]) || _code[i] == '.' ||
                            (!hex && (_code[i] == '+' || _code[i] == '-') && (_code[i - 1] == 'e' || _code[i - 1] == 'E'))))
                            i++;
                    }
                    else if (IsNameChar(first))
                    {
                        token.Kind = TokenKind.Identifier;
                        while (i < _code.Length && IsNameChar(_code[i]))
                            i++;
                    }
                    else
                    {
                        token.Kind = TokenKind.Symbol;
                        string symbol = _symbols.FirstOrDefault(s => string.CompareOrdinal(_code, i, s, 0, s.Length) == 0);
                        i += symbol?.Length ?? 1;
                    }
                    token.Original = token.Text = _code.Substring(start, i - start);
                    if (token.Kind == TokenKind.Number && token.Text.EndsWith("lf", StringComparison.OrdinalIgnoreCase))
                        token.Text = token.Text.Substring(0, token.Text.Length - 2);

                    // a comment about this line stays with it
                    int comment0 = i;
                    while (comment0 < _code.Length && (_code[comment0] == ' ' || _code[comment0] == '\t'))
                        comment0++;
                    if (IsComment(comment0))
                    {
                        int end = CommentEnd(comment0);
                        int next = end;
                        while (next < _code.Length && (_code[next] == ' ' || _code[next] == '\t'))
                            next++;
                        string comment = _code.Substring(i, end - i);
                        if (!comment.Contains('\n') && (next >= _code.Length || _code[next] == '\n'))
                        {
                            token.Trailing = comment;
                            i = next;
                        }
                    }
                }
            }

            bool IsComment(int i) => i + 1 < _code.Length && _code[i] == '/' && (_code[i + 1] == '/' || _code[i + 1] == '*');

            int CommentEnd(int i)
            {
                int end = _code[i + 1] == '/' ? _code.IndexOf('\n', i) : _code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                    return _code.Length;
                return _code[i + 1] == '/' ? end : end + 2;
            }

            // Returns what to write instead
            string Directive(string text)
            {
                string content = text.Substring(1).TrimStart();
                string name = new string(content.TakeWhile(IsNameChar).ToArray());
                if (name == "version" || name == "extension" || name == "line" || name == "pragma")
                    return "";
                if (name != "define")
                    return text;

                string definition = content.Substring(name.Length).TrimStart();
                string macro = new string(definition.TakeWhile(IsNameChar).ToArray());
                string body = definition.Substring(macro.Length);
                string parameters = "";
                if (body.StartsWith("(")) // a macro with parameters does not have a space here
                {
                    int close = body.IndexOf(')');
                    if (close > 0)
                    {
                        parameters = body.Substring(0, close + 1);
                        body = body.Substring(close + 1);
                    }
                }
                _macros[macro] = body.Replace("\\\n", " ").Trim();

                // The types of parameters are not known, so only names are replaced
                var rc = new StringBuilder("#define " + macro + parameters);
                for (int i = 0; i < body.Length;)
                {
                    int end = i + 1;
                    if (IsNameChar(body[i]))
                    {
                        while (end < body.Length && IsNameChar(body[end]))
                            end++;
                    }
                    string word = body.Substring(i, end - i);
                    if (GType.TryGetBuiltIn(word, out GType type))
                        word = type.Slang;
                    else if (_renamedFunctions.TryGetValue(word, out string function))
                        word = function;
                    rc.Append(word);
                    i = end;
                }
                return rc.ToString();
            }
        }
        #endregion

        #region Built-in functions
        // Only the name is different
        static readonly Dictionary<string, string> _renamedFunctions = new Dictionary<string, string>
        {
            { "mix", "lerp" }, { "fract", "frac" }, { "inversesqrt", "rsqrt" }, { "dFdx", "ddx" },
            { "floatBitsToInt", "asint" }, { "floatBitsToUint", "asuint" }, { "intBitsToFloat", "asfloat" }, { "uintBitsToFloat", "asfloat" },
            { "roundEven", "round" }, { "dFdxFine", "ddx_fine" }, { "dFdxCoarse", "ddx_coarse" }
        };

        // The result has as many components as the argument with the most
        static readonly HashSet<string> _componentFunctions = new HashSet<string>
        {
            "radians", "degrees", "sin", "cos", "tan", "asin", "acos", "atan", "sinh", "cosh", "tanh", "asinh", "acosh", "atanh",
            "pow", "exp", "log", "exp2", "log2", "sqrt", "inversesqrt", "abs", "sign", "floor", "trunc", "round", "roundEven", "ceil",
            "fract", "mod", "min", "max", "clamp", "mix", "step", "smoothstep", "fma", "dFdx", "dFdy", "fwidth", "dFdxFine", "dFdyFine",
            "dFdxCoarse", "dFdyCoarse", "fwidthFine", "fwidthCoarse", "normalize", "reflect", "refract", "faceforward", "cross"
        };
        // These can return integers
        static readonly HashSet<string> _integerFunctions = new HashSet<string> { "abs", "min", "max", "clamp", "mix" };

        static readonly Dictionary<string, string> _comparisons = new Dictionary<string, string>
        {
            { "lessThan", "<" }, { "lessThanEqual", "<=" }, { "greaterThan", ">" }, { "greaterThanEqual", ">=" }, { "equal", "==" }, { "notEqual", "!=" }
        };

        // Functions that are added to the result when they are used. {S} is the name of the sampler
        static readonly Dictionary<string, string> _helpers = new Dictionary<string, string>
        {
            { "texture", "// Texture coordinates start in the other corner in GLSL\nfloat4 texture(Texture2D image, float2 uv)\n{\n  return image.Sample({S}, float2(uv.x, 1 - uv.y));\n}" },
            { "textureBias", "float4 texture(Texture2D image, float2 uv, float bias)\n{\n  return image.SampleBias({S}, float2(uv.x, 1 - uv.y), bias);\n}" },
            { "textureLod", "float4 textureLod(Texture2D image, float2 uv, float lod)\n{\n  return image.SampleLevel({S}, float2(uv.x, 1 - uv.y), lod);\n}" },
            { "textureGrad", "float4 textureGrad(Texture2D image, float2 uv, float2 dx, float2 dy)\n{\n  return image.SampleGrad({S}, float2(uv.x, 1 - uv.y), float2(dx.x, -dx.y), float2(dy.x, -dy.y));\n}" },
            { "textureSize", "int2 textureSize(Texture2D image, int lod)\n{\n  uint width, height, levels;\n  image.GetDimensions(lod, width, height, levels);\n  return int2(width, height);\n}" },
            { "texelFetch", "float4 texelFetch(Texture2D image, int2 texel, int lod)\n{\n  return image.Load(int3(texel.x, textureSize(image, lod).y - 1 - texel.y, lod));\n}" },
            { "inverse2", "float2x2 inverse(float2x2 m)\n{\n  return float2x2(m[1][1], -m[0][1], -m[1][0], m[0][0]) / determinant(m);\n}" },
            { "inverse3", "float3x3 inverse(float3x3 m)\n{\n  float3 a = cross(m[1], m[2]);\n  return transpose(float3x3(a, cross(m[2], m[0]), cross(m[0], m[1]))) / dot(m[0], a);\n}" },
            { "inverse4", @"float4x4 inverse(float4x4 m)
{
  float4x4 cofactors;
  for (int i = 0; i < 4; i++)
  {
    float4 r0 = m[(i + 1) % 4], r1 = m[(i + 2) % 4], r2 = m[(i + 3) % 4];
    cofactors[i] = float4(dot(r0.yzw, cross(r1.yzw, r2.yzw)), -dot(r0.xzw, cross(r1.xzw, r2.xzw)),
      dot(r0.xyw, cross(r1.xyw, r2.xyw)), -dot(r0.xyz, cross(r1.xyz, r2.xyz))) * (i % 2 == 0 ? 1 : -1);
  }
  return transpose(cofactors) / dot(m[0], cofactors[0]);
}" },
        };

        static string ModHelper(string key)
        {
            // mod/3/1 has a float3 and a float
            string[] sizes = key.Split('/');
            string x = GType.Make("float", int.Parse(sizes[1])).Slang;
            string y = GType.Make("float", int.Parse(sizes[2])).Slang;
            return $"{x} mod({x} x, {y} y)\n{{\n  return x - y * floor(x / y);\n}}";
        }
        #endregion

        #region Parser
        enum SymbolKind { Local, Global, Uniform, Attribute, VertexOut, FragmentIn, FragmentOut, Block, Function }

        class Symbol
        {
            public string Name;
            public string NewName;
            public SymbolKind Kind;
            public GType Type;
            public string Dimensions = ""; // for example [4]
            public bool Used;
            public bool UsedInFunction; // outside of main
            public string Modifier = ""; // for values passed to the fragment function
            public string Comment = "";
            public Dictionary<string, Symbol> Members; // of a block
            public List<int> ParameterCounts; // of a function with overloads
            public List<GType> ReturnTypes;
        }

        class Uniform
        {
            public Symbol Symbol;
            public string Default; // null if there is not one
            public string LeadingComment = "";
        }

        /// <summary>Something at the top level that is not a uniform, an input or an output</summary>
        class Item
        {
            public string Name;      // null for directives
            public string Signature; // to find out if the other shader has the same one
            public HashSet<string> References = new HashSet<string>();
            public string Text;
            public bool IsFunction;
        }

        /// <summary>An expression that was parsed. The tokens from Start to End are replaced already</summary>
        struct Expression
        {
            public GType Type;
            public int Start, End;
            public int Column;       // matrix[Column] is waiting for a row. 0 when it is not
            public bool IsArrayList; // { } which can only be used to initialize a variable
        }

        class Stage
        {
            readonly bool _isVertex;
            readonly Plan _plan;
            readonly string _name;
            readonly Dictionary<string, string> _macros = new Dictionary<string, string>();
            readonly HashSet<string> _expandingMacros = new HashSet<string>();
            readonly List<Dictionary<string, Symbol>> _scopes = new List<Dictionary<string, Symbol>>();
            readonly Dictionary<string, Dictionary<string, GType>> _structs = new Dictionary<string, Dictionary<string, GType>>();
            List<Token> _tokens;
            int _at;
            bool _inMain;
            bool _inFunction;

            public Stage(string code, bool isVertex, Plan plan)
            {
                _isVertex = isVertex;
                _plan = plan;
                _name = isVertex ? "Vertex" : "Fragment";
                _tokens = new Lexer(code, _name, _macros).Read();
                foreach (var token in _tokens)
                {
                    if (token.Kind == TokenKind.Identifier)
                        Identifiers.Add(token.Original);
                }
                foreach (string word in _macros.Values.SelectMany(Words))
                {
                    Identifiers.Add(word);
                    if (word.StartsWith("gl_"))
                        Warn(1, $"{word} in a #define needs to be converted by hand");
                }
            }

            static IEnumerable<string> Words(string text)
            {
                return System.Text.RegularExpressions.Regex.Matches(text, @"[A-Za-z_]\w*").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value);
            }

            public HashSet<string> Identifiers { get; } = new HashSet<string>();
            public Dictionary<string, Symbol> Globals { get; } = new Dictionary<string, Symbol>();
            public Dictionary<string, Symbol> BuiltIns { get; } = new Dictionary<string, Symbol>(); // gl_
            public List<Uniform> Uniforms { get; } = new List<Uniform>();
            public List<Symbol> Interface { get; } = new List<Symbol>(); // inputs and outputs in order
            public List<Item> Items { get; } = new List<Item>();
            public HashSet<string> Helpers { get; } = new HashSet<string>();
            public List<string> Warnings { get; } = new List<string>();
            public bool UsesViewportSize { get; private set; }
            public string MainBody { get; private set; }
            public string MainComment { get; private set; } = "";
            public bool MainEndsWithReturn { get; private set; }
            public bool MainHasReturn { get; private set; }
            public string Indent { get; private set; } = "  ";

            void Warn(int line, string message)
            {
                string warning = $"{_name} shader line {line}: {message}";
                if (!Warnings.Contains(warning))
                    Warnings.Add(warning);
            }

            Exception Error(int line, string message) => new ConvertException($"{_name} shader line {line}: {message}");

            Token Current => _tokens[_at];
            Token Peek(int count = 1) => _tokens[Math.Min(_at + count, _tokens.Count - 1)];
            bool Is(string text) => Current.Kind != TokenKind.Number && Current.Original == text;
            bool PeekIs(int count, string text) => Peek(count).Kind != TokenKind.Number && Peek(count).Original == text;

            bool Accept(string text)
            {
                if (!Is(text))
                    return false;
                _at++;
                return true;
            }

            void Expect(string text)
            {
                if (!Accept(text))
                    throw Error(Current.Line, Current.Kind == TokenKind.End ? $"'{text}' is missing" : $"'{text}' was expected instead of '{Current.Original}'");
            }

            string ExpectName()
            {
                if (Current.Kind != TokenKind.Identifier)
                    throw Error(Current.Line, $"A name was expected instead of '{Current.Original}'");
                return _tokens[_at++].Original;
            }

            // Text of tokens after replacements. White space and comments before the first and after the last are not included
            string Render(int start, int end)
            {
                var rc = new StringBuilder();
                for (int i = start; i <= end; i++)
                {
                    var token = _tokens[i];
                    if (i > start)
                        rc.Append(token.Leading);
                    rc.Append(token.Text);
                    if (i < end)
                        rc.Append(token.Trailing);
                }
                return rc.ToString();
            }

            string Render(Expression e) => Render(e.Start, e.End);

            void Replace(int start, int end, string text)
            {
                for (int i = start; i <= end; i++)
                {
                    if (i > start)
                        _tokens[i].Leading = "";
                    if (i < end)
                        _tokens[i].Trailing = "";
                    _tokens[i].Text = "";
                }
                _tokens[start].Text = text;
            }

            // Remove tokens and the space after them
            void Remove(int start, int end)
            {
                Replace(start, end, "");
                if (end + 1 < _tokens.Count && string.IsNullOrWhiteSpace(_tokens[end + 1].Leading) && !_tokens[end + 1].Leading.Contains('\n'))
                    _tokens[end + 1].Leading = "";
            }

            #region Declarations
            static readonly HashSet<string> _qualifiers = new HashSet<string>
            {
                "layout", "uniform", "in", "out", "inout", "const", "flat", "smooth", "noperspective", "centroid", "sample", "invariant", "precise",
                "highp", "mediump", "lowp", "varying", "attribute", "buffer", "shared", "patch", "coherent", "volatile", "restrict", "readonly", "writeonly"
            };

            // Qualifiers can be in any order. The tokens are removed, except for the ones Slang also has
            HashSet<string> ParseQualifiers(bool keep)
            {
                var rc = new HashSet<string>();
                while (Current.Kind == TokenKind.Identifier && _qualifiers.Contains(Current.Original))
                {
                    string name = Current.Original;
                    // "sample" is only a qualifier in front of others
                    if (name == "sample" && !(_qualifiers.Contains(Peek().Original)))
                        break;
                    int start = _at++;
                    if (name == "layout")
                    {
                        Expect("(");
                        for (int depth = 1; depth > 0; _at++)
                        {
                            if (Current.Kind == TokenKind.End)
                                throw Error(Current.Line, "')' is missing");
                            depth += Is("(") ? 1 : Is(")") ? -1 : 0;
                            if (Current.Kind == TokenKind.Identifier)
                                rc.Add(Current.Original);
                        }
                    }
                    rc.Add(name);
                    if (!keep || !(name == "in" || name == "out" || name == "inout" || name == "const"))
                        Remove(start, _at - 1);
                }
                return rc;
            }

            bool IsType(int offset = 0)
            {
                var token = Peek(offset);
                return token.Kind == TokenKind.Identifier && (GType.TryGetBuiltIn(token.Original, out _) || _structs.ContainsKey(token.Original));
            }

            // Replaces the name of the type
            GType ParseType()
            {
                var token = Current;
                string name = token.Original;
                if (GType.TryGetBuiltIn(name, out GType type))
                    token.Text = type.Slang;
                else if (_structs.ContainsKey(name))
                {
                    type = GType.Make(name);
                    token.Text = NewGlobalName(name);
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(name, "^[iu]?(sampler|image|texture)[A-Z0-9]"))
                    throw Error(token.Line, $"{name} is not supported. Slang shaders can only use sampler2D");
                else
                    throw Error(token.Line, $"'{name}' is not a type that can be converted");
                _at++;
                return type.ArrayOf(ParseDimensions(out _));
            }

            int ParseDimensions(out string text)
            {
                int start = _at;
                int count = 0;
                while (Accept("["))
                {
                    if (!Is("]"))
                        ParseExpression();
                    Expect("]");
                    count++;
                }
                text = count > 0 ? Render(start, _at - 1) : "";
                return count;
            }

            string NewGlobalName(string name) => _plan?.NewName(_isVertex, name) ?? name;

            public void Parse()
            {
                _scopes.Add(Globals);
                while (true)
                {
                    TakeDirectives();
                    if (Current.Kind == TokenKind.End)
                        break;
                    ParseTopLevel();
                }
                if (MainBody == null)
                    throw new ConvertException($"The {_name.ToLowerInvariant()} shader does not have a main function");
            }

            // Directives are not about what comes after them, which may be written somewhere else
            void TakeDirectives()
            {
                string leading = Current.Leading;
                int last = -1;
                for (int i = 0; i < leading.Length; i++)
                {
                    bool lineStart = i == 0 || leading[i - 1] == '\n';
                    if (!lineStart || !leading.Substring(i).TrimStart(' ', '\t').StartsWith("#"))
                        continue;
                    last = leading.IndexOf('\n', i);
                    while (last > 0 && leading[last - 1] == '\\')
                        last = leading.IndexOf('\n', last + 1);
                    if (last < 0)
                        last = leading.Length;
                    i = last;
                }
                if (last < 0)
                    return;
                Items.Add(new Item { Text = leading.Substring(0, last).Trim(), Signature = leading.Substring(0, last).Trim() });
                Current.Leading = leading.Substring(last);
            }

            void ParseTopLevel()
            {
                int start = _at;
                string comment = Current.Leading.Trim();
                if (Accept(";"))
                    return;
                if (Accept("precision"))
                {
                    while (!Accept(";"))
                        _at++;
                    return;
                }

                var qualifiers = ParseQualifiers(false);
                if (qualifiers.Contains("buffer") || qualifiers.Contains("shared") || qualifiers.Contains("patch"))
                    throw Error(_tokens[start].Line, "This kind of variable is not supported");
                if (Accept(";")) // for example layout(early_fragment_tests) in;
                    return;
                if (Current.Kind == TokenKind.Identifier && (PeekIs(1, ";") || PeekIs(1, ",")) && qualifiers.Contains("invariant"))
                {
                    while (!Accept(";"))
                        _at++;
                    return;
                }
                if (qualifiers.Contains("attribute") || (qualifiers.Contains("varying") && !_isVertex))
                    qualifiers.Add("in");
                else if (qualifiers.Contains("varying"))
                    qualifiers.Add("out");

                bool isInterface = qualifiers.Contains("in") || qualifiers.Contains("out");
                if (Current.Kind == TokenKind.Identifier && PeekIs(1, "{") && !Is("struct"))
                {
                    if (!isInterface || (qualifiers.Contains("in") && _isVertex) || (qualifiers.Contains("out") && !_isVertex))
                        throw Error(Current.Line, "Uniform blocks are not supported. Use a uniform for each value");
                    ParseBlock();
                    return;
                }

                GType type;
                if (Is("struct"))
                {
                    type = ParseStruct(out string name);
                    if (Is(";"))
                    {
                        _at++;
                        AddItem(name, start, _at - 1, comment, false, "");
                        return;
                    }
                    throw Error(Current.Line, "A struct and a variable need to be declared separately");
                }
                type = ParseType();

                if (PeekIs(1, "("))
                {
                    ParseFunction(start, type, comment);
                    return;
                }

                int typeEnd = _at - 1;
                bool first = true;
                do
                {
                    int nameAt = _at;
                    int line = Current.Line;
                    string name = ExpectName();
                    var variable = type.ArrayOf(ParseDimensions(out string dimensions));
                    string initial = null;
                    int end = _at - 1;
                    if (Accept("="))
                    {
                        initial = Render(ParseInitializer());
                        end = _at - 1;
                    }
                    string typeText = Render(typeEnd, typeEnd);
                    if (typeEnd > start)
                        typeText = Render(FirstText(start, typeEnd), typeEnd);
                    var symbol = new Symbol { Name = name, NewName = NewGlobalName(name), Type = variable, Dimensions = dimensions };
                    string trailing = Is(";") ? Current.Trailing : "";
                    symbol.Comment = trailing;
                    if (qualifiers.Contains("uniform"))
                    {
                        symbol.Kind = SymbolKind.Uniform;
                        Uniforms.Add(new Uniform { Symbol = symbol, Default = initial, LeadingComment = first ? comment : "" });
                        Declare(symbol, line);
                    }
                    else if (isInterface)
                    {
                        if (name == "gl_FragCoord")
                        {
                            if (qualifiers.Contains("origin_upper_left"))
                                Warn(line, "origin_upper_left is not converted. Use the SV_Position input directly instead");
                            continue;
                        }
                        bool isIn = qualifiers.Contains("in");
                        symbol.Kind = _isVertex ? (isIn ? SymbolKind.Attribute : SymbolKind.VertexOut) : (isIn ? SymbolKind.FragmentIn : SymbolKind.FragmentOut);
                        symbol.Modifier = Modifier(qualifiers, type);
                        Interface.Add(symbol);
                        Declare(symbol, line);
                    }
                    else
                    {
                        symbol.Kind = SymbolKind.Global;
                        Declare(symbol, line);
                        string text = $"static {(qualifiers.Contains("const") ? "const " : "")}{typeText} {symbol.NewName}{dimensions}{(initial == null ? "" : " = " + initial)};{trailing}";
                        AddItem(name, nameAt, end, first ? comment : "", false, string.Join(" ", qualifiers.OrderBy(q => q)) + " " + type.Slang, text);
                    }
                    first = false;
                } while (Accept(","));
                Expect(";");
            }

            int FirstText(int start, int end)
            {
                while (start < end && _tokens[start].Text.Length == 0)
                    start++;
                return start;
            }

            static string Modifier(HashSet<string> qualifiers, GType type)
            {
                if (qualifiers.Contains("flat") || type.Base == "int" || type.Base == "uint" || type.Base == "bool")
                    return "nointerpolation ";
                return (qualifiers.Contains("noperspective") ? "noperspective " : "") + (qualifiers.Contains("centroid") ? "centroid " : "");
            }

            void Declare(Symbol symbol, int line)
            {
                var scope = _scopes[_scopes.Count - 1];
                scope[symbol.Name] = symbol;
            }

            void AddItem(string name, int start, int end, string comment, bool isFunction, string signature, string text = null)
            {
                if (text == null)
                    text = Render(FirstText(start, end), end) + _tokens[end].Trailing;
                var item = new Item { Name = name, IsFunction = isFunction, Text = comment.Length > 0 ? comment + "\n" + text : text };
                var tokens = _tokens.Skip(start).Take(end - start + 1).ToList();
                item.Signature = signature + " " + string.Join(" ", tokens.Select(t => t.Original));
                item.References.UnionWith(tokens.Where(t => t.Kind == TokenKind.Identifier).Select(t => t.Original));
                Items.Add(item);
            }

            GType ParseStruct(out string name)
            {
                Expect("struct");
                var nameToken = Current;
                name = ExpectName();
                nameToken.Text = NewGlobalName(name);
                _structs[name] = ParseMembers().ToDictionary(m => m.Name, m => m.Type);
                return GType.Make(name);
            }

            List<Symbol> ParseMembers()
            {
                var rc = new List<Symbol>();
                Expect("{");
                while (!Accept("}"))
                {
                    var qualifiers = ParseQualifiers(false);
                    var type = ParseType();
                    int first = rc.Count;
                    do
                    {
                        string name = ExpectName();
                        rc.Add(new Symbol { Name = name, NewName = name, Type = type.ArrayOf(ParseDimensions(out string dimensions)), Dimensions = dimensions, Modifier = Modifier(qualifiers, type) });
                    } while (Accept(","));
                    for (int i = first; i < rc.Count; i++)
                        rc[i].Comment = Current.Trailing;
                    Expect(";");
                }
                return rc;
            }

            // out block { ... } name;
            void ParseBlock()
            {
                _at++; // only used to match blocks
                var members = ParseMembers();
                var kind = _isVertex ? SymbolKind.VertexOut : SymbolKind.FragmentIn;
                foreach (var member in members)
                {
                    member.Kind = kind;
                    Interface.Add(member);
                }
                if (Current.Kind == TokenKind.Identifier)
                {
                    int line = Current.Line;
                    string name = ExpectName();
                    Declare(new Symbol { Name = name, NewName = name, Kind = SymbolKind.Block, Type = GType.Make("?"), Members = members.ToDictionary(m => m.Name) }, line);
                    if (Is("["))
                        throw Error(line, "Arrays of blocks are not supported");
                }
                else
                {
                    foreach (var member in members)
                        Declare(member, Current.Line);
                }
                Expect(";");
            }

            void ParseFunction(int start, GType returnType, string comment)
            {
                var nameToken = Current;
                string name = ExpectName();
                Expect("(");
                bool isMain = name == "main";
                var parameters = new List<Symbol>();
                if (Is("void") && PeekIs(1, ")"))
                    Remove(_at, _at++);
                while (!Accept(")"))
                {
                    ParseQualifiers(true);
                    var type = ParseType();
                    if (Current.Kind == TokenKind.Identifier)
                    {
                        var parameter = new Symbol { Name = Current.Original, Kind = SymbolKind.Local };
                        parameter.NewName = Current.Text = LocalName(parameter.Name);
                        _at++;
                        parameter.Type = type.ArrayOf(ParseDimensions(out _));
                        parameters.Add(parameter);
                    }
                    else
                        parameters.Add(new Symbol { Type = type });
                    if (!Is(")"))
                        Expect(",");
                }

                if (!isMain)
                {
                    if (!Globals.TryGetValue(name, out Symbol function) || function.Kind != SymbolKind.Function)
                    {
                        function = new Symbol { Name = name, NewName = NewGlobalName(name), Kind = SymbolKind.Function, Type = returnType, ParameterCounts = new List<int>(), ReturnTypes = new List<GType>() };
                        Declare(function, nameToken.Line);
                    }
                    function.ParameterCounts.Add(parameters.Count);
                    function.ReturnTypes.Add(returnType);
                    nameToken.Text = function.NewName;
                }
                if (Accept(";"))
                    return; // Slang does not need declarations before functions are used

                _scopes.Add(new Dictionary<string, Symbol>());
                foreach (var parameter in parameters.Where(p => p.Name != null))
                    Declare(parameter, nameToken.Line);
                _inMain = isMain;
                _inFunction = true;
                int open = _at;
                if (!Is("{"))
                    Expect("{");
                if (isMain)
                {
                    string leading = Peek().Leading;
                    int newLine = leading.LastIndexOf('\n');
                    string indent = leading.Substring(newLine + 1);
                    if (newLine >= 0 && indent.Length > 0 && string.IsNullOrWhiteSpace(indent))
                        Indent = indent;
                }
                ParseCompound(false);
                _inFunction = false;
                _inMain = false;
                _scopes.RemoveAt(_scopes.Count - 1);

                if (isMain)
                {
                    int close = _at - 1;
                    MainComment = comment;
                    MainBody = _tokens[open].Trailing + (close > open + 1 ? _tokens[open + 1].Leading + Render(open + 1, close - 1) + _tokens[close - 1].Trailing : "") + _tokens[close].Leading.TrimEnd();
                }
                else
                    AddItem(name, start, _at - 1, comment, true, "");
            }

            // Names that are not reserved in GLSL
            static readonly HashSet<string> _reserved = new HashSet<string>
            {
                "class", "enum", "typedef", "throw", "new", "operator", "typealias", "no_diff", "defer", "functype", "spirv_asm", "this", "extension",
                "interface", "namespace", "import", "module", "let", "var", "func", "property", "associatedtype", "cbuffer", "tbuffer", "register"
            };
            public static bool IsReserved(string name) => _reserved.Contains(name);

            string LocalName(string name)
            {
                string rc = name;
                // Slang does not allow a variable to have the name of a parameter
                bool isAttribute = _inMain && Globals.TryGetValue(name, out Symbol global) && global.Kind == SymbolKind.Attribute;
                if (isAttribute || IsReserved(name))
                {
                    do
                        rc += "_";
                    while (Identifiers.Contains(rc));
                }
                return rc;
            }
            #endregion

            #region Statements
            void ParseCompound(bool newScope = true)
            {
                Expect("{");
                if (newScope)
                    _scopes.Add(new Dictionary<string, Symbol>());
                while (!Is("}"))
                {
                    if (Current.Kind == TokenKind.End)
                        throw Error(Current.Line, "'}' is missing");
                    ParseStatement();
                }
                _at++;
                if (newScope)
                    _scopes.RemoveAt(_scopes.Count - 1);
            }

            bool IsDeclaration()
            {
                if (Current.Kind != TokenKind.Identifier)
                    return false;
                if (_qualifiers.Contains(Current.Original) && Lookup(Current.Original) == null)
                    return true;
                if (Is("struct"))
                    return true;
                if (!IsType())
                    return false;
                if (Peek().Kind == TokenKind.Identifier)
                    return true;
                if (!PeekIs(1, "["))
                    return false;
                int i = 1;
                while (PeekIs(i, "["))
                {
                    while (!PeekIs(i, "]") && Peek(i).Kind != TokenKind.End)
                        i++;
                    i++;
                }
                return Peek(i).Kind == TokenKind.Identifier;
            }

            void ParseDeclaration()
            {
                int start = _at;
                ParseQualifiers(true);
                if (Is("struct"))
                {
                    ParseStruct(out _);
                    Expect(";");
                    return;
                }
                var type = ParseType();
                do
                {
                    var token = Current;
                    string name = ExpectName();
                    var symbol = new Symbol { Name = name, Kind = SymbolKind.Local, NewName = LocalName(name) };
                    token.Text = symbol.NewName;
                    symbol.Type = type.ArrayOf(ParseDimensions(out _));
                    // the initial value can use a variable with the same name that is outside
                    if (Accept("="))
                        ParseInitializer();
                    Declare(symbol, token.Line);
                } while (Accept(","));
                Expect(";");
            }

            Expression ParseInitializer()
            {
                if (Is("{"))
                {
                    int start = _at++;
                    while (!Accept("}"))
                    {
                        ParseInitializer();
                        if (!Is("}"))
                            Expect(",");
                    }
                    return new Expression { Type = GType.Unknown, Start = start, End = _at - 1, IsArrayList = true };
                }
                return ParseAssignment(true);
            }

            void ParseStatement()
            {
                if (_inMain)
                    MainEndsWithReturn = false;
                if (Is("{"))
                {
                    ParseCompound();
                    MainEndsWithReturn = false;
                    return;
                }
                if (Accept(";"))
                    return;
                var token = Current;
                switch (token.Kind == TokenKind.Identifier ? token.Original : "")
                {
                    case "if":
                        _at++;
                        Expect("(");
                        ParseExpression();
                        Expect(")");
                        ParseStatement();
                        if (Accept("else"))
                            ParseStatement();
                        MainEndsWithReturn = false;
                        return;
                    case "for":
                        _at++;
                        Expect("(");
                        _scopes.Add(new Dictionary<string, Symbol>());
                        if (IsDeclaration())
                            ParseDeclaration();
                        else if (!Accept(";"))
                        {
                            ParseExpression();
                            Expect(";");
                        }
                        if (!Is(";"))
                            ParseExpression();
                        Expect(";");
                        if (!Is(")"))
                            ParseExpression();
                        Expect(")");
                        ParseStatement();
                        _scopes.RemoveAt(_scopes.Count - 1);
                        MainEndsWithReturn = false;
                        return;
                    case "while":
                        _at++;
                        Expect("(");
                        ParseExpression();
                        Expect(")");
                        ParseStatement();
                        MainEndsWithReturn = false;
                        return;
                    case "do":
                        _at++;
                        ParseStatement();
                        Expect("while");
                        Expect("(");
                        ParseExpression();
                        Expect(")");
                        Expect(";");
                        MainEndsWithReturn = false;
                        return;
                    case "switch":
                        _at++;
                        Expect("(");
                        ParseExpression();
                        Expect(")");
                        ParseCompound();
                        MainEndsWithReturn = false;
                        return;
                    case "case":
                        _at++;
                        ParseExpression();
                        Expect(":");
                        return;
                    case "default":
                        _at++;
                        Expect(":");
                        return;
                    case "break":
                    case "continue":
                    case "discard":
                        _at++;
                        Expect(";");
                        return;
                    case "return":
                        int start = _at++;
                        if (!Is(";"))
                            ParseExpression();
                        Expect(";");
                        if (_inMain && _plan != null)
                            Replace(start, _at - 1, _plan.ReturnStatement(_isVertex));
                        if (_inMain)
                            MainEndsWithReturn = MainHasReturn = true;
                        return;
                }
                if (IsDeclaration())
                {
                    ParseDeclaration();
                    return;
                }
                ParseExpression();
                Expect(";");
            }
            #endregion

            #region Expressions
            Symbol Lookup(string name)
            {
                for (int i = _scopes.Count - 1; i >= 0; i--)
                {
                    if (_scopes[i].TryGetValue(name, out Symbol symbol))
                        return symbol;
                }
                return null;
            }

            Expression ParseExpression()
            {
                var rc = ParseAssignment();
                while (Accept(","))
                {
                    var next = ParseAssignment();
                    rc = new Expression { Type = next.Type, Start = rc.Start, End = next.End };
                }
                return rc;
            }

            static readonly HashSet<string> _assignments = new HashSet<string> { "=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=" };

            Expression ParseAssignment(bool allowArrayList = false)
            {
                int columnLine = Current.Line;
                var left = ParseConditional(true);
                if (Current.Kind == TokenKind.Symbol && _assignments.Contains(Current.Original))
                {
                    if (left.Column > 0)
                        throw Error(columnLine, "Changing a column of a matrix is not supported, because Slang matrices have rows");
                    int operatorAt = _at++;
                    var right = ParseAssignment(true);
                    if (_tokens[operatorAt].Original == "*=" && right.Type.IsMatrix)
                    {
                        // vector *= matrix is vector = vector * matrix
                        string leftText = Render(left);
                        _tokens[operatorAt].Text = "=";
                        Replace(right.Start, right.End, $"mul({leftText}, {Render(right)})");
                    }
                    return new Expression { Type = left.Type, Start = left.Start, End = right.End };
                }
                left = FinishColumn(left);
                if (left.IsArrayList && !allowArrayList)
                    Warn(columnLine, "An array can only be made where a variable is declared");
                return left;
            }

            // matrix[i] that is not followed by a row
            Expression FinishColumn(Expression e)
            {
                if (e.Column == 0)
                    return e;
                // tokens are: matrix [ index ]
                string matrix = Render(e.Start, e.Column - 1);
                Replace(e.Start, e.End, $"transpose({matrix}){Render(e.Column, e.End)}");
                e.Column = 0;
                return e;
            }

            Expression ParseConditional(bool allowColumn = false)
            {
                var condition = ParseBinary(0, allowColumn);
                if (!Is("?"))
                    return condition;
                condition = FinishColumn(condition);
                _at++;
                var first = ParseAssignment();
                Expect(":");
                var second = ParseAssignment();
                return new Expression { Type = Combine(first.Type, second.Type), Start = condition.Start, End = second.End };
            }

            static readonly string[][] _precedence =
            {
                new[] { "||" }, new[] { "^^" }, new[] { "&&" }, new[] { "|" }, new[] { "^" }, new[] { "&" }, new[] { "==", "!=" },
                new[] { "<", ">", "<=", ">=" }, new[] { "<<", ">>" }, new[] { "+", "-" }, new[] { "*", "/", "%" }
            };

            Expression ParseBinary(int level, bool allowColumn = false)
            {
                if (level == _precedence.Length)
                {
                    var unary = ParseUnary();
                    return unary;
                }
                var left = ParseBinary(level + 1, true);
                while (Current.Kind == TokenKind.Symbol && _precedence[level].Contains(Current.Original))
                {
                    left = FinishColumn(left);
                    int operatorAt = _at++;
                    string op = _tokens[operatorAt].Original;
                    var right = FinishColumn(ParseBinary(level + 1, true));
                    var rc = new Expression { Start = left.Start, End = right.End };
                    if (op == "*" && (left.Type.IsMatrix || right.Type.IsMatrix) && !left.Type.IsScalar && !right.Type.IsScalar)
                    {
                        Replace(rc.Start, rc.End, $"mul({Render(left)}, {Render(right)})");
                        if (left.Type.IsMatrix && right.Type.IsMatrix)
                            rc.Type = GType.Make("float", left.Type.Rows, right.Type.Columns);
                        else if (left.Type.IsMatrix)
                            rc.Type = GType.Make("float", left.Type.Rows);
                        else
                            rc.Type = GType.Make("float", right.Type.Columns);
                    }
                    else if (op == "==" || op == "!=")
                    {
                        if (left.Type.IsVector || right.Type.IsVector)
                            Replace(rc.Start, rc.End, $"{(op == "==" ? "all" : "any")}({Render(rc)})");
                        else if (left.Type.IsMatrix || !left.Type.IsNumeric && left.Type != GType.Unknown)
                            Warn(_tokens[operatorAt].Line, $"{op} only works for numbers and vectors in Slang");
                        rc.Type = GType.Bool;
                    }
                    else if (op == "^^")
                    {
                        Replace(rc.Start, rc.End, $"(({Render(left)}) != ({Render(right)}))");
                        rc.Type = GType.Bool;
                    }
                    else if (level <= 7 && op != "|" && op != "^" && op != "&")
                        rc.Type = GType.Bool;
                    else
                        rc.Type = Combine(left.Type, right.Type);
                    left = rc;
                }
                return allowColumn ? left : FinishColumn(left);
            }

            // Type of an operator that works on each component
            static GType Combine(GType a, GType b)
            {
                if (!a.IsNumeric)
                    return b.IsVector || b.IsMatrix || !b.IsNumeric ? (a.Base == "?" ? b : a) : a;
                if (!b.IsNumeric)
                    return a.IsScalar ? b : a;
                var shape = a.Rows * a.Columns >= b.Rows * b.Columns ? a : b;
                string[] order = { "bool", "int", "uint", "float", "double" };
                return shape.WithBase(Array.IndexOf(order, a.Base) >= Array.IndexOf(order, b.Base) ? a.Base : b.Base);
            }

            Expression ParseUnary()
            {
                if (Current.Kind == TokenKind.Symbol)
                {
                    switch (Current.Original)
                    {
                        case "+":
                        case "-":
                        case "!":
                        case "~":
                        case "++":
                        case "--":
                            int start = _at++;
                            var e = FinishColumn(ParseUnary());
                            return new Expression { Type = e.Type, Start = start, End = e.End };
                    }
                }
                return ParsePostfix();
            }

            Expression ParsePostfix()
            {
                var rc = ParsePrimary();
                while (Current.Kind == TokenKind.Symbol)
                {
                    if (Is("["))
                    {
                        int open = _at++;
                        ParseExpression();
                        Expect("]");
                        int close = _at - 1;
                        if (rc.Column > 0)
                        {
                            // matrix[column][row] is matrix[row][column]
                            string matrix = Render(rc.Start, rc.Column - 1);
                            string column = Render(rc.Column, rc.End);
                            Replace(rc.Start, close, matrix + Render(open, close) + column);
                            rc = new Expression { Type = GType.Float, Start = rc.Start, End = close };
                        }
                        else
                            rc = new Expression { Type = rc.Type.Element(), Start = rc.Start, End = close, Column = rc.Type.IsMatrix ? open : 0 };
                    }
                    else if (Is("."))
                    {
                        int dot = _at++;
                        var member = Current;
                        string name = ExpectName();
                        if (name == "length" && Is("("))
                        {
                            Expect("(");
                            Expect(")");
                            member.Text = "getCount";
                            rc = new Expression { Type = GType.Int, Start = rc.Start, End = _at - 1 };
                            continue;
                        }
                        if (rc.Column > 0 && name.Length == 1 && "xyzwrgbastpq".IndexOf(name[0]) >= 0)
                        {
                            string matrix = Render(rc.Start, rc.Column - 1);
                            string column = Render(rc.Column, rc.End);
                            Replace(rc.Start, _at - 1, $"{matrix}[{"xyzwrgbastpq".IndexOf(name[0]) % 4}]{column}");
                            rc = new Expression { Type = GType.Float, Start = rc.Start, End = _at - 1 };
                            continue;
                        }
                        rc = FinishColumn(rc);
                        var type = GType.Unknown;
                        if (rc.Type.IsVector || rc.Type.IsScalar)
                        {
                            type = GType.Make(rc.Type.Base, name.Length);
                            if (name.All(c => "stpq".IndexOf(c) >= 0))
                                member.Text = new string(name.Select(c => "xyzw"["stpq".IndexOf(c)]).ToArray());
                        }
                        else if (rc.Type.Arrays == 0 && _structs.TryGetValue(rc.Type.Base, out var members) && members.TryGetValue(name, out GType memberType))
                            type = memberType;
                        rc = new Expression { Type = type, Start = rc.Start, End = _at - 1 };
                    }
                    else if (Is("++") || Is("--"))
                    {
                        rc = FinishColumn(rc);
                        _at++;
                        rc.End = _at - 1;
                    }
                    else
                        break;
                }
                return rc;
            }

            Expression ParsePrimary()
            {
                int start = _at;
                var token = Current;
                if (Accept("("))
                {
                    var inner = ParseExpression();
                    Expect(")");
                    return new Expression { Type = inner.Type, Start = start, End = _at - 1 };
                }
                if (token.Kind == TokenKind.Number)
                {
                    _at++;
                    string text = token.Original;
                    bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                    bool isFloat = !hex && text.IndexOfAny(new[] { '.', 'e', 'E', 'f', 'F' }) >= 0;
                    return new Expression { Type = isFloat ? GType.Float : text.EndsWith("u", StringComparison.OrdinalIgnoreCase) ? GType.Make("uint") : GType.Int, Start = start, End = start };
                }
                if (token.Kind != TokenKind.Identifier)
                    throw Error(token.Line, token.Kind == TokenKind.End ? "The code ends too early" : $"'{token.Original}' was not expected");

                string name = token.Original;
                if (name == "true" || name == "false")
                {
                    _at++;
                    return new Expression { Type = GType.Bool, Start = start, End = start };
                }
                if (IsType() && Lookup(name) == null)
                    return ParseConstructor();

                _at++;
                if (Is("(") && !(Lookup(name) is Symbol variable && variable.Kind != SymbolKind.Function))
                    return ParseCall(start, name);

                var symbol = Lookup(name) ?? BuiltInVariable(name, token.Line);
                if (symbol == null)
                    return new Expression { Type = MacroType(name), Start = start, End = start };

                symbol.Used = true;
                if (!_inMain && _inFunction)
                    symbol.UsedInFunction = true;
                if (symbol.Kind == SymbolKind.Block)
                {
                    if (!_inMain)
                        throw Error(token.Line, $"'{name}' is a block, which can only be used in main");
                    Expect(".");
                    string memberName = ExpectName();
                    if (!symbol.Members.TryGetValue(memberName, out Symbol member))
                        throw Error(token.Line, $"'{name}' does not have '{memberName}'");
                    member.Used = true;
                    if (_plan != null)
                        Replace(start, _at - 1, _plan.InterfaceName(member, _isVertex, true));
                    return new Expression { Type = member.Type, Start = start, End = _at - 1 };
                }
                if (_plan != null)
                    token.Text = ReferenceTo(symbol);
                else if (symbol.Kind == SymbolKind.Local)
                    token.Text = symbol.NewName;
                if (name == "_mousePosition" || name == "_mouseDownPosition")
                    UsesViewportSize = true;
                return new Expression { Type = symbol.Type, Start = start, End = start };
            }

            string ReferenceTo(Symbol symbol)
            {
                switch (symbol.Kind)
                {
                    case SymbolKind.Attribute:
                    case SymbolKind.VertexOut:
                    case SymbolKind.FragmentIn:
                    case SymbolKind.FragmentOut:
                        return _plan.InterfaceName(symbol, _isVertex, _inMain);
                    case SymbolKind.Uniform:
                        // from the lower left in GLSL
                        if (symbol.Name == "_mousePosition" || symbol.Name == "_mouseDownPosition")
                            return $"float2({symbol.Name}.x, _viewportSize.y - 1 - {symbol.Name}.y)";
                        break;
                }
                return symbol.NewName;
            }

            GType MacroType(string name)
            {
                if (!_macros.TryGetValue(name, out string body) || body.Length == 0 || !_expandingMacros.Add(name))
                    return GType.Unknown;
                var tokens = _tokens;
                int at = _at;
                var type = GType.Unknown;
                try
                {
                    _tokens = new Lexer(body, _name, new Dictionary<string, string>()).Read();
                    _at = 0;
                    var e = ParseExpression();
                    if (Current.Kind == TokenKind.End)
                        type = e.Type;
                }
                catch (ConvertException) { /* not an expression */ }
                _tokens = tokens;
                _at = at;
                _expandingMacros.Remove(name);
                return type;
            }

            Symbol BuiltInVariable(string name, int line)
            {
                if (!name.StartsWith("gl_"))
                    return null;
                if (BuiltIns.TryGetValue(name, out Symbol symbol))
                    return symbol;
                symbol = new Symbol { Name = name, NewName = name };
                if (_isVertex)
                {
                    switch (name)
                    {
                        case "gl_Position":
                            symbol.Kind = SymbolKind.VertexOut;
                            symbol.Type = GType.Make("float", 4);
                            break;
                        case "gl_PointSize":
                            symbol.Kind = SymbolKind.VertexOut;
                            symbol.Type = GType.Float;
                            Warn(line, "gl_PointSize is not used in Slang shaders. Right click on the component and set glPointSize");
                            break;
                        case "gl_VertexID":
                        case "gl_InstanceID":
                            symbol.Kind = SymbolKind.Attribute;
                            symbol.Type = GType.Int;
                            break;
                    }
                }
                else
                {
                    switch (name)
                    {
                        case "gl_FragCoord":
                            symbol.Kind = SymbolKind.FragmentIn;
                            symbol.Type = GType.Make("float", 4);
                            UsesViewportSize = true;
                            break;
                        case "gl_FrontFacing":
                            symbol.Kind = SymbolKind.FragmentIn;
                            symbol.Type = GType.Bool;
                            break;
                        case "gl_FragColor":
                            symbol.Kind = SymbolKind.FragmentOut;
                            symbol.Type = GType.Make("float", 4);
                            break;
                        case "gl_FragDepth":
                            symbol.Kind = SymbolKind.FragmentOut;
                            symbol.Type = GType.Float;
                            break;
                    }
                }
                if (symbol.Type == null)
                    throw Error(line, $"{name} is not available in Slang shaders");
                BuiltIns[name] = symbol;
                return symbol;
            }

            List<Expression> ParseArguments()
            {
                var rc = new List<Expression>();
                Expect("(");
                if (Is("void") && PeekIs(1, ")"))
                    Remove(_at, _at++);
                while (!Accept(")"))
                {
                    rc.Add(ParseAssignment());
                    if (!Is(")"))
                        Expect(",");
                }
                return rc;
            }

            Expression ParseConstructor()
            {
                int start = _at;
                var nameToken = Current;
                var type = ParseType();
                if (type.Arrays > 0)
                {
                    // vec2[](a, b) is { a, b }
                    int open = _at;
                    ParseArrayArguments();
                    int close = _at - 1;
                    _tokens[open].Text = "{ ";
                    _tokens[close].Text = " }";
                    Replace(start, open - 1, "");
                    _tokens[open].Leading = "";
                    return new Expression { Type = type, Start = start, End = close, IsArrayList = true };
                }

                if (!Is("("))
                    throw Error(nameToken.Line, $"'(' was expected after '{nameToken.Original}'");
                var arguments = ParseArguments();
                var rc = new Expression { Type = type, Start = start, End = _at - 1 };
                if (type.IsMatrix)
                    ConvertMatrix(rc, arguments, nameToken.Line);
                else if (type.IsVector || type.IsScalar)
                {
                    // Extra components are ignored in GLSL
                    int count = 0;
                    foreach (var argument in arguments)
                    {
                        if (argument.Type.IsMatrix)
                            Warn(nameToken.Line, $"{nameToken.Original} can not be made from a matrix in Slang");
                        int size = argument.Type.IsVector ? argument.Type.Rows : 1;
                        int needed = type.Rows - count;
                        if (size > needed && needed > 0)
                        {
                            string text = Render(argument);
                            bool simple = argument.Start == argument.End || text.EndsWith(")") && IsCall(argument);
                            Replace(argument.Start, argument.End, (simple ? text : $"({text})") + "." + "xyzw".Substring(0, needed));
                        }
                        count += size;
                    }
                }
                return rc;
            }

            bool IsCall(Expression e)
            {
                // name(...) without anything after it
                if (_tokens[e.Start].Kind != TokenKind.Identifier && _tokens[e.Start].Original != "(")
                    return false;
                int depth = 0;
                for (int i = e.Start; i <= e.End; i++)
                {
                    string text = _tokens[i].Original;
                    depth += text == "(" ? 1 : text == ")" ? -1 : 0;
                    if (depth == 0 && i > e.Start && i < e.End)
                        return false;
                }
                return true;
            }

            void ParseArrayArguments()
            {
                Expect("(");
                while (!Accept(")"))
                {
                    ParseAssignment(true);
                    if (!Is(")"))
                        Expect(",");
                }
            }

            void ConvertMatrix(Expression e, List<Expression> arguments, int line)
            {
                var type = e.Type;
                if (arguments.Count == 1 && arguments[0].Type.IsMatrix)
                {
                    var from = arguments[0].Type;
                    string text = Render(arguments[0]);
                    if (from.Rows == type.Rows && from.Columns == type.Columns)
                        Replace(e.Start, e.End, $"({text})");
                    else if (from.Rows >= type.Rows && from.Columns >= type.Columns)
                        Replace(e.Start, e.End, $"(({type.Slang})({text}))");
                    else if (from.Rows == 3 && from.Columns == 3 && type.Rows == 4 && type.Columns == 4)
                    {
                        string row(int i) => $"float4(({text})[{i}], 0)";
                        Replace(e.Start, e.End, $"float4x4({row(0)}, {row(1)}, {row(2)}, float4(0, 0, 0, 1))");
                    }
                    else
                        Warn(line, "Making a larger matrix from a smaller one needs to be converted by hand");
                    return;
                }
                if (arguments.Count == 1)
                {
                    // the diagonal
                    string text = Render(arguments[0]);
                    var values = new List<string>();
                    for (int row = 0; row < type.Rows; row++)
                    {
                        for (int column = 0; column < type.Columns; column++)
                            values.Add(row == column ? "1" : "0");
                    }
                    string identity = $"{type.Slang}({string.Join(", ", values)})";
                    bool isOne = text == "1" || text == "1." || text == "1.0" || text == "1.0f";
                    Replace(e.Start, e.End, isOne ? identity : $"(({text}) * {identity})");
                    return;
                }
                // The arguments are columns in GLSL and rows in Slang
                string rows = GType.Make("float", type.Columns, type.Rows).Slang;
                _tokens[e.Start].Text = $"transpose({rows}";
                _tokens[e.End].Text += ")";
            }

            Expression ParseCall(int start, string name)
            {
                var nameToken = _tokens[start];
                var symbol = Lookup(name);
                var arguments = ParseArguments();
                var rc = new Expression { Type = GType.Unknown, Start = start, End = _at - 1 };
                if (symbol != null)
                {
                    symbol.Used = true;
                    nameToken.Text = symbol.NewName;
                    int overload = symbol.ParameterCounts.IndexOf(arguments.Count);
                    rc.Type = overload >= 0 ? symbol.ReturnTypes[overload] : symbol.Type;
                    return rc;
                }
                if (_macros.ContainsKey(name))
                {
                    rc.Type = MacroType(name);
                    return rc;
                }

                GType argument(int i) => i < arguments.Count ? arguments[i].Type : GType.Unknown;
                var widest = GType.Float;
                foreach (var a in arguments)
                    widest = Combine(widest, a.Type);
                if (_integerFunctions.Contains(name) && arguments.Count > 0)
                    widest = arguments.Skip(1).Aggregate(arguments[0].Type, (t, a) => Combine(t, a.Type));

                if (_componentFunctions.Contains(name))
                    rc.Type = widest;
                if (_renamedFunctions.TryGetValue(name, out string newName))
                    nameToken.Text = newName;
                if (_comparisons.TryGetValue(name, out string comparison) && arguments.Count == 2)
                {
                    rc.Type = widest.WithBase("bool");
                    Replace(rc.Start, rc.End, $"(({Render(arguments[0])}) {comparison} ({Render(arguments[1])}))");
                    return rc;
                }

                switch (name)
                {
                    case "atan":
                        if (arguments.Count == 2)
                            nameToken.Text = "atan2";
                        break;
                    case "mix":
                        if (argument(2).Base == "bool" && argument(2).IsNumeric)
                        {
                            Replace(rc.Start, rc.End, $"select({Render(arguments[2])}, {Render(arguments[1])}, {Render(arguments[0])})");
                            rc.Type = argument(0);
                        }
                        break;
                    case "mod":
                        for (int i = 0; i < arguments.Count; i++)
                        {
                            // so that only one of the overloads matches
                            if (argument(i).IsNumeric && argument(i).Base != "float")
                                Replace(arguments[i].Start, arguments[i].End, $"{argument(i).WithBase("float").Slang}({Render(arguments[i])})");
                        }
                        Helpers.Add($"mod/{(widest.IsNumeric ? widest.Rows : 1)}/{(argument(1).IsVector ? argument(1).Rows : 1)}");
                        break;
                    case "sign": // returns integers in Slang
                        Replace(rc.Start, rc.End, $"{widest.Slang.Replace("?", "float")}({Render(rc)})");
                        break;
                    case "dFdy":
                    case "dFdyFine":
                    case "dFdyCoarse":
                        // y goes down
                        nameToken.Text = "ddy" + (name == "dFdyFine" ? "_fine" : name == "dFdyCoarse" ? "_coarse" : "");
                        Replace(rc.Start, rc.End, $"(-{Render(rc)})");
                        break;
                    case "fwidthFine":
                    case "fwidthCoarse":
                        nameToken.Text = "fwidth";
                        break;
                    case "length":
                    case "distance":
                    case "dot":
                    case "determinant":
                        rc.Type = GType.Float;
                        break;
                    case "any":
                    case "all":
                        rc.Type = GType.Bool;
                        break;
                    case "not":
                        rc.Type = argument(0);
                        Replace(rc.Start, rc.End, $"(!({string.Join(", ", arguments.Select(Render))}))");
                        break;
                    case "isnan":
                    case "isinf":
                        rc.Type = argument(0).WithBase("bool");
                        break;
                    case "floatBitsToInt":
                        rc.Type = argument(0).WithBase("int");
                        break;
                    case "floatBitsToUint":
                        rc.Type = argument(0).WithBase("uint");
                        break;
                    case "intBitsToFloat":
                    case "uintBitsToFloat":
                        rc.Type = argument(0).WithBase("float");
                        break;
                    case "transpose":
                        rc.Type = GType.Make("float", argument(0).Columns, argument(0).Rows);
                        break;
                    case "matrixCompMult":
                        rc.Type = argument(0);
                        if (arguments.Count == 2)
                            Replace(rc.Start, rc.End, $"(({Render(arguments[0])}) * ({Render(arguments[1])}))");
                        break;
                    case "outerProduct":
                        rc.Type = GType.Make("float", argument(0).Rows, argument(1).Rows);
                        if (arguments.Count == 2 && argument(0).IsVector && argument(1).IsVector)
                        {
                            string c = Render(arguments[0]), r = Render(arguments[1]);
                            Replace(rc.Start, rc.End, $"{rc.Type.Slang}({string.Join(", ", Enumerable.Range(0, argument(0).Rows).Select(i => $"({c}).{"xyzw"[i]} * ({r})"))})");
                        }
                        break;
                    case "inverse":
                        rc.Type = argument(0);
                        if (argument(0).IsMatrix)
                            Helpers.Add($"inverse{argument(0).Rows}");
                        break;
                    case "texture":
                    case "texture2D":
                        rc.Type = GType.Make("float", 4);
                        nameToken.Text = "texture";
                        if (_isVertex) // there is nothing to choose the size with
                        {
                            Helpers.Add("textureLod");
                            if (arguments.Count >= 2)
                                Replace(rc.Start, rc.End, $"textureLod({Render(arguments[0])}, {Render(arguments[1])}, 0)");
                        }
                        else
                            Helpers.Add(arguments.Count > 2 ? "textureBias" : "texture");
                        break;
                    case "textureLod":
                    case "texture2DLod":
                        rc.Type = GType.Make("float", 4);
                        nameToken.Text = "textureLod";
                        Helpers.Add("textureLod");
                        break;
                    case "textureGrad":
                        rc.Type = GType.Make("float", 4);
                        Helpers.Add("textureGrad");
                        break;
                    case "texelFetch":
                        rc.Type = GType.Make("float", 4);
                        Helpers.Add("textureSize");
                        Helpers.Add("texelFetch");
                        break;
                    case "textureSize":
                        rc.Type = GType.Make("int", 2);
                        Helpers.Add("textureSize");
                        break;
                    default:
                        if (!_componentFunctions.Contains(name))
                            Warn(nameToken.Line, $"{name}() is not converted");
                        break;
                }
                return rc;
            }
            #endregion
        }
        #endregion

        #region Names
        /// <summary>Decides what everything is called, from how both shaders use it</summary>
        class Plan
        {
            readonly HashSet<string> _taken = new HashSet<string>();
            readonly Dictionary<string, string> _vertexNames = new Dictionary<string, string>();
            readonly Dictionary<string, string> _fragmentNames = new Dictionary<string, string>();
            readonly HashSet<string> _static = new HashSet<string>();
            readonly bool _depthIsInClipRange;

            public Plan(Stage vertex, Stage fragment)
            {
                _taken.UnionWith(vertex.Identifiers);
                _taken.UnionWith(fragment.Identifiers);
                OutputStruct = Unique("VertexOutput");
                Output = Unique("o", "vertexOutput");
                Input = Unique("i", "vertexInput");
                Sampler = Unique("_sampler");
                FragCoord = Unique("fragCoord");
                FragColor = Unique("color", "fragColor");
                FragDepth = Unique("fragDepth");
                FrontFacing = Unique("frontFacing");
                VertexId = Unique("vertexId");
                InstanceId = Unique("instanceId");
                PointSize = Unique("pointSize");
                StaticPosition = Unique("outputPosition");
                VertexMain = Unique("vertexMain");
                FragmentMain = Unique("fragmentMain");

                // A value that was written by the vertex shader can be called position
                Position = "position";
                var varyings = vertex.Interface.Concat(fragment.Interface).Where(s => s.Kind == SymbolKind.VertexOut || s.Kind == SymbolKind.FragmentIn).ToList();
                if (varyings.Any(s => s.Name == Position))
                    Position = Unique("clipPosition");

                foreach (var symbol in vertex.Interface.Concat(vertex.BuiltIns.Values).Where(s => s.UsedInFunction))
                    _static.Add("v " + symbol.Name);
                foreach (var symbol in fragment.Interface.Concat(fragment.BuiltIns.Values).Where(s => s.UsedInFunction))
                    _static.Add("f " + symbol.Name);

                // Without one of these matrices the shader calculates clipping coordinates for OpenGL
                _depthIsInClipRange = vertex.Uniforms.Any(u => u.Symbol.Used && (u.Symbol.Name == "_worldToClip" || u.Symbol.Name == "_cameraToClip"));

                FindConflicts(vertex, fragment);

                FragmentOutput = fragment.Interface.FirstOrDefault(s => s.Kind == SymbolKind.FragmentOut);
                if (FragmentOutput == null)
                    fragment.BuiltIns.TryGetValue("gl_FragColor", out FragmentOutput);

                // What a return statement does
                var statements = new List<string>();
                foreach (var symbol in VertexOutputs(vertex, fragment).Where(s => IsStatic(true, s)))
                    statements.Add($"{Output}.{symbol.Name} = {InterfaceName(symbol, true, true)};");
                if (vertex.BuiltIns.TryGetValue("gl_Position", out Symbol position) && IsStatic(true, position))
                    statements.Add($"{Output}.{Position} = {InterfaceName(position, true, true)};");
                if (!_depthIsInClipRange)
                    statements.Add($"{Output}.{Position}.z = 0.5 * ({Output}.{Position}.z + {Output}.{Position}.w); // OpenGL uses -w to w");
                statements.Add($"return {Output};");
                VertexEnd = statements;

                string color = FragmentOutput == null ? "float4(0)" : InterfaceName(FragmentOutput, false, true);
                var type = FragmentOutput?.Type;
                if (type != null && type.IsVector && type.Rows == 3)
                    color = $"float4({color}, 1)";
                else if (type != null && type.IsVector && type.Rows == 2)
                    color = $"float4({color}, 0, 1)";
                else if (type != null && type.IsScalar)
                    color = $"float4({color}, 0, 0, 1)";
                FragmentEnd = new List<string>();
                if (fragment.BuiltIns.TryGetValue("gl_FragDepth", out Symbol depth) && IsStatic(false, depth))
                    FragmentEnd.Add($"{FragDepth}Out = {FragDepth};");
                FragmentEnd.Add($"return {color};");
            }

            public string OutputStruct, Output, Input, Sampler, FragCoord, FragColor, FragDepth, FrontFacing, VertexId, InstanceId, PointSize, VertexMain, FragmentMain, Position, StaticPosition;
            public readonly Symbol FragmentOutput;
            public readonly List<string> VertexEnd, FragmentEnd;

            string Unique(params string[] names)
            {
                string rc = names.FirstOrDefault(n => !_taken.Contains(n));
                for (int i = 2; rc == null; i++)
                {
                    if (!_taken.Contains(names[0] + i))
                        rc = names[0] + i;
                }
                _taken.Add(rc);
                return rc;
            }

            public string NewName(bool isVertex, string name)
            {
                return (isVertex ? _vertexNames : _fragmentNames).TryGetValue(name, out string rc) ? rc : name;
            }

            /// <summary>true for inputs and outputs that functions use, so they need to be in a global variable</summary>
            public bool IsStatic(bool isVertex, Symbol symbol) => _static.Contains((isVertex ? "v " : "f ") + symbol.Name);

            /// <summary>Outputs of the vertex shader that the fragment shader uses</summary>
            public static IEnumerable<Symbol> VertexOutputs(Stage vertex, Stage fragment)
            {
                var used = new HashSet<string>(fragment.Interface.Where(s => s.Kind == SymbolKind.FragmentIn && s.Used).Select(s => s.Name));
                // Without a use in either shader there is no reason to keep it
                return vertex.Interface.Where(s => s.Kind == SymbolKind.VertexOut && (s.Used || used.Contains(s.Name)));
            }

            public string InterfaceName(Symbol symbol, bool isVertex, bool inMain)
            {
                switch (symbol.Name)
                {
                    case "gl_Position": return IsStatic(true, symbol) ? StaticPosition : $"{Output}.{Position}";
                    case "gl_PointSize": return PointSize;
                    case "gl_VertexID": return IsStatic(true, symbol) ? VertexId + "_" : $"int({VertexId})";
                    case "gl_InstanceID": return IsStatic(true, symbol) ? InstanceId + "_" : $"int({InstanceId})";
                    case "gl_FragCoord": return FragCoord;
                    case "gl_FrontFacing": return IsStatic(false, symbol) ? FrontFacing + "_" : FrontFacing;
                    case "gl_FragColor": return FragColor;
                    case "gl_FragDepth": return FragDepth;
                }
                bool isStatic = IsStatic(isVertex, symbol);
                switch (symbol.Kind)
                {
                    case SymbolKind.Attribute: return isStatic && !inMain ? StaticName(symbol, true) : symbol.NewName;
                    case SymbolKind.VertexOut: return isStatic ? StaticName(symbol, true) : $"{Output}.{symbol.Name}";
                    case SymbolKind.FragmentIn: return isStatic ? StaticName(symbol, false) : $"{Input}.{symbol.Name}";
                    default: return symbol.NewName;
                }
            }

            /// <summary>Global variable for an input or output. The parameter with the same name can not be hidden by it</summary>
            public string StaticName(Symbol symbol, bool isVertex)
            {
                if (symbol.Kind == SymbolKind.Attribute)
                    return symbol.Name + "_";
                return NewName(isVertex, symbol.Name);
            }

            public string ReturnStatement(bool isVertex)
            {
                var statements = isVertex ? VertexEnd : FragmentEnd;
                if (statements.Count == 1)
                    return statements[0];
                return "{ " + string.Join(" ", statements.Select(s => s.Contains("//") ? s.Substring(0, s.IndexOf("//", StringComparison.Ordinal)).TrimEnd() : s)) + " }";
            }

            // Both shaders can use a name for different things
            void FindConflicts(Stage vertex, Stage fragment)
            {
                var vertexItems = vertex.Items.Where(i => i.Name != null).ToLookup(i => i.Name);
                var fragmentItems = fragment.Items.Where(i => i.Name != null).ToLookup(i => i.Name);
                var rename = new HashSet<string>();
                bool found = true;
                while (found)
                {
                    found = false;
                    foreach (string name in fragmentItems.Select(g => g.Key).Where(n => vertexItems.Contains(n) && !rename.Contains(n)))
                    {
                        bool same = vertexItems[name].Select(i => i.Signature).SequenceEqual(fragmentItems[name].Select(i => i.Signature)) &&
                            !fragmentItems[name].Any(i => i.References.Overlaps(rename));
                        if (same)
                            continue;
                        rename.Add(name);
                        found = true;
                        break;
                    }
                }
                foreach (string name in rename)
                    _fragmentNames[name] = Unique(name + "Fragment");

                // inputs and outputs in global variables
                foreach (var symbol in vertex.Interface.Where(s => s.Kind == SymbolKind.VertexOut && IsStatic(true, s) && fragmentItems.Contains(s.Name)))
                    _vertexNames[symbol.Name] = Unique(symbol.Name + "Vertex");
                foreach (var symbol in fragment.Interface.Where(s => IsStatic(false, s) && vertexItems.Contains(s.Name)))
                    _fragmentNames[symbol.Name] = Unique(symbol.Name + "Fragment");

                // Uniforms have the names of component inputs
                foreach (var uniform in fragment.Uniforms.Where(u => vertexItems.Contains(u.Symbol.Name) || (vertex.Interface.Any(s => s.Name == u.Symbol.Name && s.Kind == SymbolKind.VertexOut && IsStatic(true, s)))))
                    _vertexNames[uniform.Symbol.Name] = Unique(uniform.Symbol.Name + "Vertex");
                foreach (var uniform in vertex.Uniforms.Where(u => fragmentItems.Contains(u.Symbol.Name) || (fragment.Interface.Any(s => s.Name == u.Symbol.Name && IsStatic(false, s)))))
                    _fragmentNames[uniform.Symbol.Name] = Unique(uniform.Symbol.Name + "Fragment");

                foreach (var names in new[] { new { Stage = vertex, Names = _vertexNames }, new { Stage = fragment, Names = _fragmentNames } })
                {
                    foreach (string name in names.Stage.Globals.Keys.Where(n => Stage.IsReserved(n) && !names.Names.ContainsKey(n)))
                        names.Names[name] = name + "_";
                }
            }
        }
        #endregion

        #region Writer
        class Writer
        {
            readonly Plan _plan;
            readonly Stage _vertex;
            readonly Stage _fragment;
            readonly Func<string, bool> _hasInput;
            readonly Result _result;
            readonly StringBuilder _text = new StringBuilder();

            public Writer(Plan plan, Stage vertex, Stage fragment, Func<string, bool> hasInput, Result result)
            {
                _plan = plan;
                _vertex = vertex;
                _fragment = fragment;
                _hasInput = hasInput;
                _result = result;
            }

            void Line(string text = "") => _text.Append(text).Append('\n');

            public string Write()
            {
                WriteUniforms();
                if (_text.Length > 0)
                    Line();

                WriteStruct();
                var helpers = _vertex.Helpers.Concat(_fragment.Helpers).Distinct().ToList();
                foreach (string helper in helpers.Where(h => h.StartsWith("mod/")).OrderBy(h => h, StringComparer.Ordinal))
                    WriteBlock(ModHelper(helper));
                foreach (var helper in _helpers.Where(h => helpers.Contains(h.Key)))
                    WriteBlock(helper.Value.Replace("\r\n", "\n").Replace("{S}", _plan.Sampler));

                WriteStatics(_vertex, true, null);
                WriteItems(_vertex, null);
                WriteVertexMain();
                Line();
                WriteStatics(_fragment, false, _vertex);
                WriteItems(_fragment, _vertex);
                WriteFragmentMain();
                return _text.ToString();
            }

            void WriteBlock(string text)
            {
                Line(text);
                Line();
            }

            void WriteUniforms()
            {
                var written = new Dictionary<string, Uniform>();
                bool usesTexture = false;
                foreach (var stage in new[] { _vertex, _fragment })
                {
                    foreach (var uniform in stage.Uniforms)
                    {
                        var symbol = uniform.Symbol;
                        string name = symbol.Name;
                        if (written.TryGetValue(name, out Uniform other))
                        {
                            if (other.Symbol.Type.Slang != symbol.Type.Slang || other.Symbol.Type.Arrays != symbol.Type.Arrays)
                                _result.Errors.Add($"The type of uniform '{name}' is not the same in the vertex and fragment shader");
                            continue;
                        }
                        written.Add(name, uniform);
                        if (uniform.LeadingComment.Length > 0)
                            Line(uniform.LeadingComment);

                        string type = symbol.Type.Slang;
                        string newName = symbol.NewName;
                        if (newName != name)
                            _result.Warnings.Add($"The input '{name}' needs to be renamed to '{newName}', because Slang uses that name for something else");
                        if (name == "_lightInCameraSpace")
                            type = "int";
                        if (symbol.Type.Base == "sampler2D")
                        {
                            usesTexture = true;
                            Line($"Texture2D {newName}{symbol.Dimensions};{symbol.Comment}");
                        }
                        else if (uniform.Default != null && !_hasInput(name))
                            Line($"static const {type} {newName}{symbol.Dimensions} = {uniform.Default}; // make this a uniform to use an input{InsideComment(symbol.Comment)}");
                        else
                            Line($"uniform {type} {newName}{symbol.Dimensions};{symbol.Comment}");
                    }
                }
                if ((_vertex.UsesViewportSize || _fragment.UsesViewportSize) && !written.ContainsKey("_viewportSize"))
                    Line("uniform float2 _viewportSize;");
                if (usesTexture)
                    Line($"SamplerState {_plan.Sampler};");
            }

            static string InsideComment(string comment)
            {
                comment = comment.Trim();
                return comment.StartsWith("//") ? ". " + comment.Substring(2).Trim() : comment.Length > 0 ? " " + comment : "";
            }

            void WriteStruct()
            {
                Line($"struct {_plan.OutputStruct}");
                Line("{");
                Line($"  float4 {_plan.Position} : SV_Position;");
                var fields = new HashSet<string>();
                foreach (var symbol in Plan.VertexOutputs(_vertex, _fragment))
                {
                    if (!fields.Add(symbol.Name))
                        continue;
                    // int values and flat can be declared in only one of the shaders
                    var input = _fragment.Interface.Find(s => s.Kind == SymbolKind.FragmentIn && s.Name == symbol.Name);
                    string modifier = symbol.Modifier.Length > 0 ? symbol.Modifier : input?.Modifier ?? "";
                    Line($"  {modifier}{TypeName(_vertex, symbol)} {symbol.Name}{symbol.Dimensions};{symbol.Comment}");
                }
                Line("};");
                Line();
                foreach (var symbol in _fragment.Interface.Where(s => s.Kind == SymbolKind.FragmentIn && s.Used && !fields.Contains(s.Name)))
                    _result.Errors.Add($"The vertex shader does not have an output for the fragment shader input '{symbol.Name}'");
            }

            string TypeName(Stage stage, Symbol symbol)
            {
                return _plan.NewName(stage == _vertex, symbol.Type.Slang);
            }

            // Global variables for inputs and outputs that are used by functions
            void WriteStatics(Stage stage, bool isVertex, Stage other)
            {
                bool any = false;
                foreach (var symbol in stage.Interface.Concat(stage.BuiltIns.Values).Where(s => _plan.IsStatic(isVertex, s)))
                {
                    string name = _plan.InterfaceName(symbol, isVertex, false);
                    bool declared = other != null && other.Interface.Any(s => _plan.IsStatic(true, s) && _plan.InterfaceName(s, true, false) == name);
                    if (declared)
                        continue;
                    if (!any)
                        Line($"// Set in {(isVertex ? _plan.VertexMain : _plan.FragmentMain)}, so functions can use them");
                    any = true;
                    Line($"static {TypeName(stage, symbol)} {name}{symbol.Dimensions};");
                }
                if (any)
                    Line();
            }

            void WriteItems(Stage stage, Stage other)
            {
                bool separate = false;
                foreach (var item in stage.Items)
                {
                    // Conflicts have a new name, so ones with the same name are the same
                    if (other != null && item.Name != null && _plan.NewName(false, item.Name) == item.Name && other.Items.Any(i => i.Name == item.Name && i.Signature == item.Signature))
                        continue;
                    if (other != null && item.Name == null && item.Text.StartsWith("#define") && other.Items.Any(i => i.Name == null && i.Signature == item.Signature))
                        continue;
                    if (item.IsFunction && separate)
                        Line();
                    Line(item.Text);
                    if (item.IsFunction)
                        Line();
                    separate = !item.IsFunction;
                }
                if (separate)
                    Line();
            }

            void WriteMain(Stage stage, List<string> start, List<string> end)
            {
                Line("{");
                foreach (string line in start)
                    Line(stage.Indent + line);
                string body = stage.MainBody.TrimEnd();
                // start on the next line
                if (body.Length > 0)
                    Line(body[0] == '\n' ? body.Substring(1) : stage.Indent + body.TrimStart());
                if (!stage.MainEndsWithReturn)
                {
                    foreach (string line in end)
                        Line(stage.Indent + line);
                }
                Line("}");
            }

            void WriteVertexMain()
            {
                var attributes = _vertex.Interface.Where(s => s.Kind == SymbolKind.Attribute).ToList();
                // Every parameter needs data, so do not keep the ones that are not used. Without any of them
                // the number of vertices is not known
                if (attributes.Any(a => a.Used))
                    attributes = attributes.Where(a => a.Used).ToList();
                var parameters = attributes.Select(a => $"{TypeName(_vertex, a)} {a.NewName}{a.Dimensions}").ToList();
                foreach (var attribute in attributes.Where(a => a.NewName != a.Name))
                    _result.Warnings.Add($"The input '{attribute.Name}' needs to be renamed to '{attribute.NewName}', because Slang uses that name for something else");

                var start = new List<string>();
                if (_vertex.BuiltIns.ContainsKey("gl_VertexID"))
                    parameters.Add($"uint {_plan.VertexId} : SV_VertexID");
                if (_vertex.BuiltIns.ContainsKey("gl_InstanceID"))
                    parameters.Add($"uint {_plan.InstanceId} : SV_InstanceID");
                bool writesAll = !_vertex.MainHasReturn && _vertex.BuiltIns.ContainsKey("gl_Position") && Plan.VertexOutputs(_vertex, _fragment).All(s => s.Used);
                start.Add($"{_plan.OutputStruct} {_plan.Output}{(writesAll ? "" : " = {}")};");
                foreach (var attribute in attributes.Where(a => _plan.IsStatic(true, a)))
                    start.Add($"{_plan.InterfaceName(attribute, true, false)} = {attribute.NewName};");
                if (_vertex.BuiltIns.TryGetValue("gl_VertexID", out Symbol id) && _plan.IsStatic(true, id))
                    start.Add($"{_plan.InterfaceName(id, true, false)} = int({_plan.VertexId});");
                if (_vertex.BuiltIns.TryGetValue("gl_InstanceID", out id) && _plan.IsStatic(true, id))
                    start.Add($"{_plan.InterfaceName(id, true, false)} = int({_plan.InstanceId});");
                if (_vertex.BuiltIns.TryGetValue("gl_PointSize", out Symbol size) && !_plan.IsStatic(true, size))
                    start.Add($"float {_plan.PointSize}; // not used");

                if (_vertex.MainComment.Length > 0)
                    Line(_vertex.MainComment);
                Line("[shader(\"vertex\")]");
                Line($"{_plan.OutputStruct} {_plan.VertexMain}({string.Join(", ", parameters)})");
                WriteMain(_vertex, start, _plan.VertexEnd);
            }

            void WriteFragmentMain()
            {
                var parameters = new List<string> { $"{_plan.OutputStruct} {_plan.Input}" };
                var start = new List<string>();
                if (_fragment.BuiltIns.TryGetValue("gl_FrontFacing", out Symbol front))
                {
                    parameters.Add($"bool {_plan.FrontFacing} : SV_IsFrontFace");
                    if (_plan.IsStatic(false, front))
                        start.Add($"{_plan.InterfaceName(front, false, true)} = {_plan.FrontFacing};");
                }
                if (_fragment.BuiltIns.TryGetValue("gl_FragDepth", out Symbol depth))
                {
                    bool isStatic = _plan.IsStatic(false, depth);
                    parameters.Add($"out float {_plan.FragDepth}{(isStatic ? "Out" : "")} : SV_Depth");
                    start.Add($"{_plan.FragDepth} = {_plan.Input}.{_plan.Position}.z;");
                }
                if (_fragment.BuiltIns.TryGetValue("gl_FragCoord", out Symbol coordinate))
                {
                    string position = $"{_plan.Input}.{_plan.Position}";
                    start.Add("// gl_FragCoord starts at the lower left");
                    start.Add($"{(_plan.IsStatic(false, coordinate) ? "" : "float4 ")}{_plan.FragCoord} = float4({position}.x, _viewportSize.y - {position}.y, {position}.zw);");
                }
                foreach (var symbol in _fragment.Interface.Where(s => s.Kind == SymbolKind.FragmentIn && s.Used && _plan.IsStatic(false, s)))
                    start.Add($"{_plan.InterfaceName(symbol, false, true)} = {_plan.Input}.{symbol.Name};");

                var output = _plan.FragmentOutput;
                var outputs = _fragment.Interface.Where(s => s.Kind == SymbolKind.FragmentOut).ToList();
                if (outputs.Count == 0 && output != null)
                    outputs.Add(output);
                foreach (var symbol in outputs)
                {
                    string name = _plan.InterfaceName(symbol, false, true);
                    if (_plan.IsStatic(false, symbol))
                        start.Add($"{name} = {symbol.Type.Slang}(0);");
                    else
                        start.Add($"{symbol.Type.Slang} {name} = {symbol.Type.Slang}(0);");
                    if (symbol.Name != output.Name)
                        _result.Warnings.Add($"Only one color can be written. '{symbol.Name}' is not used");
                }

                if (_fragment.MainComment.Length > 0)
                    Line(_fragment.MainComment);
                Line("[shader(\"fragment\")]");
                Line($"float4 {_plan.FragmentMain}({string.Join(", ", parameters)}) : SV_Target");
                WriteMain(_fragment, start, _plan.FragmentEnd);
            }
        }
        #endregion
    }
}
