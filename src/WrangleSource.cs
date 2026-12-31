using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Rhino.Display;

namespace ghgl
{
    enum WrangleParameterKind
    {
        /// <summary>One value for each element, like float3</summary>
        Element,
        /// <summary>StructuredBuffer with a whole list</summary>
        Buffer,
        /// <summary>StructuredBuffer with the results of the previous step</summary>
        Previous,
        /// <summary>Rhino::NeighborGrid</summary>
        NeighborGrid,
        /// <summary>Rhino::Mesh</summary>
        Mesh,
        /// <summary>One value for all elements. These are matrices, and values that are set by Rhino or ghgl</summary>
        Uniform
    }

    /// <summary>Parameter of the Main function in a wrangle</summary>
    class WrangleParameter
    {
        public string Name;
        public string TypeName;
        public WrangleParameterKind Kind;
        public bool IsInput = true; // also for parameters that are set by ghgl
        public bool IsOutput;
        public string DefaultValue; // Slang expression, or null
        /// <summary>true if the component has an input with this name</summary>
        public bool HasComponentInput;

        /// <summary>Type of the elements in a buffer. There are no buffers with bool</summary>
        public string ElementTypeName => TypeName == "bool" ? "uint" : TypeName;
    }

    /// <summary>
    /// Source of a GL Wrangle component. That is a function named Main, which runs once for each element of
    /// the lists that are connected. This makes a compute function that calls it, with the same
    /// names for variables as the code for a GL Compute component.
    /// </summary>
    class WrangleSource
    {
        public const string FunctionName = "Main";
        /// <summary>Name of the output when the function returns a value</summary>
        public const string ResultName = "result";
        /// <summary>Parameter with the index of the element</summary>
        public const string IndexName = "_index";
        /// <summary>Start of the name of a uniform with the number of elements in a StructuredBuffer</summary>
        public const string ListLengthPrefix = "wrangle_length_";
        public const int GroupSize = 64;
        /// <summary>More elements than this need several rows of groups</summary>
        public const int RowSize = GroupSize * 65535;

        const int MaxOutputs = 8; // Direct3D 11 does not support more
        const string ElementTypeNames = "float, int, uint, vectors of these like float3, or bool";

        static readonly Regex _functionPattern = new Regex(@"(?<type>[A-Za-z_][\w:]*)\s+" + FunctionName + @"\s*\(");
        static readonly Regex _elementPattern = new Regex(@"^((float|int|uint)[234]?|bool)$");
        static readonly Regex _parameterPattern = new Regex(
            @"^(?<modifiers>((in|out|inout|const|uniform)\s+)*)(?<type>[A-Za-z_][\w:]*(\s*<[^<>]*>)?)\s+(?<name>[A-Za-z_]\w*)\s*(?<rest>.*)$",
            RegexOptions.Singleline);

        readonly List<WrangleParameter> _parameters = new List<WrangleParameter>();
        readonly int _lineCount;
        bool _returnsValue;

        public WrangleSource(string code)
        {
            _lineCount = code.Count(c => c == '\n') + 1;
            Error = Parse(HideComments(code));
            if (Error == null)
                ShaderCode = code + Generate();
        }

        /// <summary>Why this can not be used, or null</summary>
        public string Error { get; }

        /// <summary>Compute shader, or null when there is an error. Starts with the code of the wrangle, so line numbers are the same</summary>
        public string ShaderCode { get; }

        public IReadOnlyList<WrangleParameter> Parameters => _parameters;

        public WrangleParameter Find(string name) => _parameters.Find(p => p.Name == name);

        /// <summary>true if something is different when this runs more than once</summary>
        public bool CanIterate => _parameters.Any(p => (p.IsInput && p.IsOutput) || IsAboutOutput(p));

        /// <summary>true for an error in the part of ShaderCode that is not in the code of the wrangle</summary>
        public bool IsGenerated(ShaderDiagnostic diagnostic) => string.IsNullOrEmpty(diagnostic.ModuleName) && diagnostic.Line > _lineCount;

        /// <summary>Names of the inputs that a component needs</summary>
        public List<string> InputNames()
        {
            var rc = _parameters.Where(p => p.HasComponentInput).Select(p => p.Name).ToList();
            if (_parameters.Any(p => p.Kind == WrangleParameterKind.NeighborGrid))
                rc.Add(ShaderInputs.NeighborRadiusName);
            rc.Add(ComputeIteration.CountName);
            if (CanIterate)
                rc.Add(ComputeIteration.IterationsName);
            return rc;
        }

        /// <summary>Text for the tooltip of a component input</summary>
        public string DescribeInput(string name)
        {
            switch (name)
            {
                case ShaderInputs.NeighborRadiusName:
                    return "Neighbors are found up to this distance";
                case ComputeIteration.CountName:
                    return "Optional number of elements. The length of the longest list is used without it";
                case ComputeIteration.IterationsName:
                    return "Optional number of times to run. Each one continues with the results of the one before it";
            }
            var parameter = Find(name);
            if (parameter == null)
                return name;
            switch (parameter.Kind)
            {
                case WrangleParameterKind.Element:
                    string text = $"{parameter.TypeName} for each element. The last value of a shorter list is repeated";
                    return parameter.DefaultValue == null ? text : $"{text}. {parameter.DefaultValue} when nothing is connected";
                case WrangleParameterKind.Buffer:
                    return $"Whole list of {parameter.TypeName}";
                case WrangleParameterKind.NeighborGrid:
                    return "Points to find neighbors in";
                case WrangleParameterKind.Mesh:
                    return "Mesh";
            }
            return parameter.TypeName;
        }

        // For example _previous_position when position is written
        bool IsAboutOutput(WrangleParameter parameter)
        {
            foreach (string prefix in new[] { ComputeIteration.PreviousPrefix, ShaderInputs.NeighborsPrefix })
            {
                if (parameter.Name.StartsWith(prefix, StringComparison.Ordinal))
                    return Find(parameter.Name.Substring(prefix.Length))?.IsOutput == true;
            }
            return false;
        }

        string Parse(string code)
        {
            var functions = _functionPattern.Matches(code).Cast<Match>().Where(m => IsOutsideOfFunctions(code, m.Index)).ToList();
            if (functions.Count == 0)
                return $"The code needs a function named {FunctionName}. Its parameters are the inputs and outputs, for example void {FunctionName}(float3 position, out float3 moved)";
            if (functions.Count > 1)
                return $"There is more than one function named {FunctionName}";

            int start = functions[0].Index + functions[0].Length;
            int end = FindClosingParenthesis(code, start);
            if (end < 0)
                return $"The ) after the parameters of {FunctionName} is missing";
            foreach (string text in SplitParameters(code.Substring(start, end - start)))
            {
                string error = AddParameter(text.Trim());
                if (error != null)
                    return error;
            }

            string returnType = functions[0].Groups["type"].Value;
            if (returnType != "void")
            {
                if (!_elementPattern.IsMatch(returnType))
                    return $"{FunctionName} can not return {returnType}. Use {ElementTypeNames}";
                if (Find(ResultName) != null)
                    return $"A parameter can not be named {ResultName} when {FunctionName} returns a value";
                _parameters.Add(new WrangleParameter { Name = ResultName, TypeName = returnType, IsInput = false, IsOutput = true });
                _returnsValue = true;
            }

            foreach (var parameter in _parameters)
            {
                string error = parameter.Name[0] == '_' ? CheckSpecialParameter(parameter) : null;
                if (error != null)
                    return error;
                parameter.HasComponentInput = parameter.IsInput && parameter.Name[0] != '_';
            }

            int outputCount = _parameters.Count(p => p.IsOutput);
            if (outputCount == 0)
                return $"{FunctionName} does not have results. Add a parameter with out or inout, or return a value";
            return outputCount > MaxOutputs ? $"{FunctionName} has {outputCount} results. The most is {MaxOutputs}" : null;
        }

        string AddParameter(string text)
        {
            var match = _parameterPattern.Match(text);
            if (!match.Success)
                return $"Can not read the parameter '{text}' of {FunctionName}";

            var modifiers = match.Groups["modifiers"].Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            bool isOut = modifiers.Contains("out");
            var parameter = new WrangleParameter
            {
                Name = match.Groups["name"].Value,
                TypeName = Regex.Replace(match.Groups["type"].Value, @"\s", ""),
                IsOutput = isOut || modifiers.Contains("inout"),
                IsInput = !isOut || modifiers.Contains("in")
            };
            string name = parameter.Name;
            if (Find(name) != null)
                return $"There is more than one parameter named {name}";

            string rest = match.Groups["rest"].Value.Trim();
            if (rest.StartsWith("=", StringComparison.Ordinal))
                parameter.DefaultValue = rest.Substring(1).Trim();
            else if (rest.Length > 0)
                return $"'{rest}' after the name of {name} is not supported";

            const string buffer = "StructuredBuffer<";
            string type = parameter.TypeName;
            if (_elementPattern.IsMatch(type))
                parameter.Kind = WrangleParameterKind.Element;
            else if (type.StartsWith(buffer, StringComparison.Ordinal))
            {
                parameter.Kind = WrangleParameterKind.Buffer;
                parameter.TypeName = type = type.Substring(buffer.Length).TrimEnd('>');
                if (!_elementPattern.IsMatch(type) || type == "bool")
                    return $"The elements of {name} need to be float, int, uint or vectors of these";
            }
            else if (type == "Rhino::NeighborGrid")
                parameter.Kind = WrangleParameterKind.NeighborGrid;
            else if (type == "Rhino::Mesh")
                parameter.Kind = WrangleParameterKind.Mesh;
            else if (type == "float3x3" || type == "float4x4")
                parameter.Kind = WrangleParameterKind.Uniform;
            else
                return $"The type of {name} can not be {type}. Use {ElementTypeNames}, or StructuredBuffer, Rhino::Mesh, Rhino::NeighborGrid, float3x3 or float4x4";

            if (parameter.IsOutput && parameter.Kind != WrangleParameterKind.Element)
                return $"{name} can not be out or inout, because of its type";
            if (parameter.DefaultValue != null && (parameter.IsOutput || parameter.Kind != WrangleParameterKind.Element || name[0] == '_'))
                return $"{name} can not have a default value";
            _parameters.Add(parameter);
            return null;
        }

        // Names with an underscore are the ones that ghgl and Rhino set
        string CheckSpecialParameter(WrangleParameter parameter)
        {
            string name = parameter.Name;
            string type = parameter.TypeName;
            if (parameter.IsOutput)
                return $"{name} can not be out or inout. Names that start with an underscore are for values that are set by ghgl";

            if (parameter.Kind == WrangleParameterKind.Buffer && name.StartsWith(ComputeIteration.PreviousPrefix, StringComparison.Ordinal))
            {
                parameter.Kind = WrangleParameterKind.Previous;
                string outputName = name.Substring(ComputeIteration.PreviousPrefix.Length);
                var output = Find(outputName);
                return output != null && output.IsOutput && output.ElementTypeName == type ? null :
                    $"{name} needs a parameter named {outputName} that is out or inout and has the same type";
            }
            if (parameter.Kind == WrangleParameterKind.NeighborGrid && name.StartsWith(ShaderInputs.NeighborsPrefix, StringComparison.Ordinal))
            {
                string pointsName = name.Substring(ShaderInputs.NeighborsPrefix.Length);
                var points = Find(pointsName);
                return points != null && points.Name[0] != '_' && points.DefaultValue == null && (points.TypeName == "float3" || points.TypeName == "float4") &&
                    (points.Kind == WrangleParameterKind.Element || points.Kind == WrangleParameterKind.Buffer) ? null :
                    $"{name} needs a parameter named {pointsName} with float3 or float4 values";
            }

            if (parameter.Kind == WrangleParameterKind.Element || parameter.Kind == WrangleParameterKind.Uniform)
            {
                parameter.Kind = WrangleParameterKind.Uniform;
                if (name == IndexName || name == ComputeIteration.CountName || name == ComputeIteration.StepName)
                    return type == "int" || type == "uint" ? null : $"{name} needs to be int or uint";
                if (name == ShaderInputs.NeighborRadiusName)
                {
                    if (!_parameters.Any(p => p.Kind == WrangleParameterKind.NeighborGrid))
                        return $"{name} needs a parameter with the type Rhino::NeighborGrid";
                    return type == "float" ? null : $"{name} needs to be float";
                }
                var builtIn = SlangBuiltIn.FindUniform(name);
                if (builtIn != null && builtIn.ArrayCount == 0 && builtIn.ValueType != ShaderValueType.Texture2D)
                {
                    string builtInType = builtIn.ValueType.ToString().ToLowerInvariant();
                    return type == builtInType ? null : $"{name} needs to be {builtInType}";
                }
            }
            return $"There is nothing named {name} that ghgl can set. Names for inputs can not start with an underscore";
        }

        string Generate()
        {
            var variables = new StringBuilder();
            var before = new StringBuilder();
            var after = new StringBuilder();
            var arguments = new List<string>();
            foreach (var parameter in _parameters)
            {
                string name = parameter.Name;
                string type = parameter.TypeName;
                string argument = name;
                switch (parameter.Kind)
                {
                    case WrangleParameterKind.Element:
                        argument = $"wrangle_value_{name}";
                        if (parameter.IsOutput)
                        {
                            variables.Append($"RWStructuredBuffer<{parameter.ElementTypeName}> {name};\n");
                            after.Append($"  {name}[wrangle_index] = {(type == "bool" ? $"{argument} ? 1u : 0u" : argument)};\n");
                        }
                        if (!parameter.IsInput)
                        {
                            before.Append($"  {type} {argument} = {type}(0);\n");
                            break;
                        }
                        if (parameter.IsOutput)
                        {
                            // Everything reads the previous step while this one is written
                            name = ComputeIteration.PreviousPrefix + name;
                            if (Find(name) == null)
                                variables.Append($"StructuredBuffer<{parameter.ElementTypeName}> {name};\n");
                            before.Append($"  {type} {argument} = {Convert(type, $"{name}[wrangle_index]")};\n");
                            break;
                        }
                        string length = ListLengthPrefix + name;
                        variables.Append($"StructuredBuffer<{parameter.ElementTypeName}> {name};\nuniform int {length};\n");
                        string value = Convert(type, $"{name}[min(wrangle_index, uint(max({length}, 1) - 1))]");
                        if (parameter.DefaultValue == null)
                            before.Append($"  {type} {argument} = {value};\n");
                        else
                            before.Append($"  {type} {argument} = {type}(0);\n  if ({length} > 0)\n    {argument} = {value};\n  else\n    {argument} = {parameter.DefaultValue};\n");
                        break;
                    case WrangleParameterKind.Buffer:
                    case WrangleParameterKind.Previous:
                        variables.Append($"StructuredBuffer<{type}> {name};\n");
                        break;
                    case WrangleParameterKind.NeighborGrid:
                    case WrangleParameterKind.Mesh:
                        variables.Append($"{type} {name};\n");
                        break;
                    case WrangleParameterKind.Uniform when name == IndexName:
                        argument = $"{type}(wrangle_index)";
                        break;
                    case WrangleParameterKind.Uniform when name == ComputeIteration.CountName:
                        argument = $"{type}({name})";
                        break;
                    case WrangleParameterKind.Uniform when name == ComputeIteration.StepName:
                        variables.Append($"uniform int {name};\n");
                        argument = $"{type}({name})";
                        break;
                    case WrangleParameterKind.Uniform:
                        variables.Append($"uniform {type} {name};\n");
                        break;
                }
                if (!_returnsValue || parameter.Name != ResultName)
                    arguments.Add(argument);
            }

            string call = $"{FunctionName}({string.Join(", ", arguments)});";
            if (_returnsValue)
                call = $"wrangle_value_{ResultName} = {call}";
            return $@"

// This part is made by ghgl
{variables}uniform int {ComputeIteration.CountName};

[shader(""compute"")]
[numthreads({GroupSize}, 1, 1)]
void wrangle_compute(uint3 wrangle_id : SV_DispatchThreadID)
{{
  uint wrangle_index = wrangle_id.x + wrangle_id.y * {RowSize}u;
  if (wrangle_index >= uint({ComputeIteration.CountName}))
    return;
{before}  {call}
{after}}}
";
        }

        static string Convert(string type, string value) => type == "bool" ? $"{value} != 0u" : value;

        // Replace comments and strings with spaces, so everything stays in the same place
        static string HideComments(string code)
        {
            return Regex.Replace(code, @"//[^\n]*|/\*.*?(\*/|$)|""(\\.|[^""\\\n])*""?",
                m => Regex.Replace(m.Value, @"[^\n]", " "), RegexOptions.Singleline);
        }

        static bool IsOutsideOfFunctions(string code, int index)
        {
            int depth = 0;
            for (int i = 0; i < index; i++)
                depth += code[i] == '{' ? 1 : code[i] == '}' ? -1 : 0;
            return depth == 0;
        }

        static int FindClosingParenthesis(string code, int start)
        {
            int depth = 1;
            for (int i = start; i < code.Length; i++)
            {
                if (code[i] == '(')
                    depth++;
                else if (code[i] == ')' && --depth == 0)
                    return i;
            }
            return -1;
        }

        static IEnumerable<string> SplitParameters(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                yield break;
            int depth = 0;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if ("([{<".IndexOf(text[i]) >= 0)
                    depth++;
                else if (")]}>".IndexOf(text[i]) >= 0)
                    depth--;
                else if (text[i] == ',' && depth == 0)
                {
                    yield return text.Substring(start, i - start);
                    start = i + 1;
                }
            }
            yield return text.Substring(start);
        }
    }
}
