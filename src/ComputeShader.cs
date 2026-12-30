using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Types;
using Rhino.Display;

namespace ghgl
{
    /// <summary>
    /// Results of GL Compute components. They stay on the GPU, so the data for an output of a
    /// component is only text that is used to find them.
    /// </summary>
    static class ComputeOutput
    {
        // More than one when a copy of a definition is open
        static readonly List<GLComputeComponent> _components = new List<GLComputeComponent>();

        public static void Register(GLComputeComponent component)
        {
            if (!_components.Contains(component))
                _components.Add(component);
        }

        public static void Unregister(GLComputeComponent component) => _components.Remove(component);

        /// <summary>Data for an output of a component</summary>
        public static string Id(Guid component, int iteration, string name) => $"{component}:buffer:{iteration}:{name}";

        static bool TryParse(string id, out Guid component, out int iteration, out string name)
        {
            component = Guid.Empty;
            iteration = 0;
            name = null;
            var parts = id?.Split(new[] { ':' }, 4);
            if (parts == null || parts.Length != 4 || parts[1] != "buffer")
                return false;
            name = parts[3];
            return Guid.TryParse(parts[0], out component) && int.TryParse(parts[2], out iteration);
        }

        public static bool IsOutput(IGH_Goo goo, out string id)
        {
            id = (goo as GH_String)?.Value;
            return TryParse(id, out _, out _, out _);
        }

        public static GLComputeComponent FindComponent(string id)
        {
            if (!TryParse(id, out Guid guid, out _, out _))
                return null;
            var matches = _components.FindAll(c => c.InstanceGuid == guid);
            if (matches.Count < 2)
                return matches.FirstOrDefault();
            var document = Grasshopper.Instances.ActiveCanvas?.Document;
            return matches.Find(c => c.OnPingDocument() == document) ?? matches.Last();
        }

        /// <returns>null if it does not exist or could not be calculated</returns>
        public static ComputeIteration FindIteration(string id)
        {
            return TryParse(id, out _, out int iteration, out _) ? FindComponent(id)?.Compute.FindIteration(iteration) : null;
        }

        /// <returns>null if it does not exist or could not be calculated</returns>
        public static ShaderBuffer FindBuffer(string id)
        {
            return TryParse(id, out _, out _, out string name) ? FindIteration(id)?.FindBuffer(name) : null;
        }
    }

    /// <summary>
    /// Counts frames. Every viewport is drawn on its own, but a simulation should not run faster
    /// when there are more of them. A new frame starts when a viewport is drawn again.
    /// </summary>
    static class ComputeFrames
    {
        // A simulation should not jump after it was hidden or Rhino was busy
        const double MaxSeconds = 0.1;
        static readonly HashSet<Guid> _viewports = new HashSet<Guid>();
        static DateTime _startTime;

        public static int Number { get; private set; }

        /// <summary>Seconds between this frame and the one before it</summary>
        public static float Seconds { get; private set; }

        /// <summary>Call before a viewport is drawn</summary>
        public static void BeginViewport(DisplayPipeline display)
        {
            var id = display.Viewport.Id;
            if (_viewports.Count == 0 || _viewports.Contains(id))
            {
                _viewports.Clear();
                Number++;
                var now = DateTime.UtcNow;
                Seconds = (float)Math.Max(0, Math.Min(MaxSeconds, (now - _startTime).TotalSeconds));
                _startTime = now;
            }
            _viewports.Add(id);
        }
    }

    /// <summary>
    /// Runs the compute function of a GL Compute component. This and ComputeIteration are the only
    /// places that use Rhino.Display.GpuCompute.
    /// </summary>
    class ComputeShader : IDisposable
    {
        readonly SlangShader _shader;
        readonly List<ComputeIteration> _iterations = new List<ComputeIteration>();
        int _iterationCount;
        string _lastError;

        /// <param name="shader">has the code</param>
        public ComputeShader(SlangShader shader)
        {
            _shader = shader;
        }

        /// <summary>
        /// true to run in every frame and continue with the results of the previous one. false to
        /// only run when something changed, always with the starting values.
        /// </summary>
        public bool RunEveryFrame { get; set; } = true;

        /// <summary>Names of the results, in the order that they are declared. Empty when the code is not compiled</summary>
        public IReadOnlyList<string> OutputNames
        {
            get
            {
                var program = _shader.Program;
                if (program == null || !program.IsCompiled || !program.IsCompute)
                    return Array.Empty<string>();
                return program.Parameters.Where(p => p.ValueType == ShaderValueType.RWStructuredBuffer).Select(p => p.Name).ToList();
            }
        }

        IEnumerable<ComputeIteration> Active => _iterations.Take(_iterationCount);

        /// <summary>Results of other components that are connected to the inputs</summary>
        public IEnumerable<string> InputBufferIds => Active.SelectMany(i => i.InputBufferIds);

        /// <summary>_colorBuffer and _depthBuffer, when they are used</summary>
        public IEnumerable<string> FrameTextureIds => Active.SelectMany(i => i.FrameTextureIds).Where(id => !FrameTextures.IsComponentOutput(id, out _));

        /// <summary>true if the next frame will be different</summary>
        public bool IsAnimated => RunEveryFrame && Active.Any(i => i.IsRunning);

        public ComputeIteration FindIteration(int index) => index >= 0 && index < _iterationCount ? _iterations[index] : null;

        /// <summary>Call before the first SetInputs of a solution</summary>
        public void ClearInputs()
        {
            _iterationCount = 0;
            _lastError = null;
        }

        /// <returns>Problems with the data that the user should know about</returns>
        public IReadOnlyList<string> SetInputs(int iteration, Dictionary<string, List<IGH_Goo>> inputs, string folder)
        {
            while (_iterations.Count <= iteration)
                _iterations.Add(new ComputeIteration(_iterations.Count));
            _iterationCount = Math.Max(_iterationCount, iteration + 1);
            var item = _iterations[iteration];
            item.SetInputs(inputs, folder);
            var program = _shader.Program;
            if (program == null || !program.IsCompiled || !program.IsCompute)
                return Array.Empty<string>();
            item.Update(program);
            return item.Problems;
        }

        /// <summary>Go back to the starting values</summary>
        public void Restart()
        {
            foreach (var iteration in _iterations)
                iteration.Restart();
        }

        /// <summary>
        /// Get ready to run. FrameTextureIds is up to date after this.
        /// </summary>
        /// <returns>false if there is nothing that can be run</returns>
        public bool Prepare(DisplayPipeline display)
        {
            // Solutions and the editor compile new code. See SlangShader.Prepare
            var program = _shader.Program;
            if (program == null)
                return false;
            bool wasCompiled = program.IsCompiled;
            if (!program.Compile(display.Technology))
            {
                if (wasCompiled)
                    ReportError(program.Diagnostics.FirstOrDefault(d => d.IsError)?.ToString());
                return false;
            }
            if (!program.IsCompute)
                return false;

            foreach (var unused in _iterations.Skip(_iterationCount))
                unused.Dispose();
            _iterations.RemoveRange(_iterationCount, _iterations.Count - _iterationCount);

            // The code can change without a new solution
            foreach (var iteration in _iterations)
                iteration.Update(program);
            return true;
        }

        /// <summary>
        /// Calculate the results for this frame if that has not been done yet. Call Prepare first,
        /// and run the components that this one depends on first.
        /// </summary>
        public void Run(DisplayPipeline display)
        {
            foreach (var iteration in _iterations)
            {
                string error = iteration.Run(display, RunEveryFrame);
                if (error != null)
                    ReportError(error);
            }
        }

        void ReportError(string error)
        {
            // Once, not every frame
            if (string.IsNullOrEmpty(error) || error == _lastError)
                return;
            _lastError = error;
            Rhino.RhinoApp.WriteLine($"ghgl: {error}");
        }

        /// <summary>Release the results. Everything is made again if this is used after that</summary>
        public void Dispose()
        {
            foreach (var iteration in _iterations)
                iteration.Dispose();
            _iterations.Clear();
            _iterationCount = 0;
        }
    }

    /// <summary>Data and results for one iteration of a GL Compute component</summary>
    class ComputeIteration : ShaderInputs, IDisposable
    {
        /// <summary>Input that sets how many times the function is called, and the size of the results. One to three numbers</summary>
        public const string CountName = "_count";
        /// <summary>Input that goes back to the starting values, and stays there while it is true</summary>
        public const string ResetName = "_reset";
        /// <summary>Uniform with the number of times that this ran since the start</summary>
        public const string StepName = "_step";
        /// <summary>
        /// Start of the name of a StructuredBuffer that has the results of the previous step. For
        /// example _previous_position for a RWStructuredBuffer named position.
        /// </summary>
        public const string PreviousPrefix = "_previous_";
        const string TimeDeltaName = "_timeDelta";
        const int MaxGroups = 65535;

        class Output : IDisposable
        {
            public int ElementSize;
            public int ElementCount;
            public Array Start; // null for zeros
            public ShaderBuffer Results = new ShaderBuffer();
            public ShaderBuffer Previous; // null when the shader does not use it

            public bool SetStart()
            {
                return SetStart(Results) && (Previous == null || SetStart(Previous));
            }

            bool SetStart(ShaderBuffer buffer)
            {
                return Start == null ? buffer.SetSize(ElementSize, ElementCount) : SetElements(buffer, Start);
            }

            public void Dispose()
            {
                Results.Dispose();
                Previous?.Dispose();
            }
        }

        readonly Dictionary<string, Output> _outputs = new Dictionary<string, Output>();
        readonly Dictionary<string, object> _textures = new Dictionary<string, object>();
        readonly int[] _groupCounts = new int[3];
        int[] _counts = { 0, 0, 0 };
        GpuCompute _compute;
        ShaderProgram _program; // what _outputs were made for
        DisplayTechnology _technology = DisplayTechnology.None; // what has the results
        bool _inputsChanged = true; // Update has to be called
        bool _isValid;
        bool _restart = true;
        bool _hold; // stay at the start
        bool _dataChanged = true; // the results are for other inputs
        int _step;
        int _lastFrame = -1;
        long _version;
        long _upstreamVersion;

        public ComputeIteration(int index) : base(index)
        {
        }

        /// <summary>Results of other components that are connected to the inputs</summary>
        public IReadOnlyList<string> InputBufferIds { get; private set; } = Array.Empty<string>();

        public bool IsRunning => _isValid && !(_hold && _step > 0);

        public void Restart() => _restart = true;

        /// <returns>null if there is no result with this name, or it can not be calculated</returns>
        public ShaderBuffer FindBuffer(string name)
        {
            return _isValid && _step > 0 && _outputs.TryGetValue(name, out Output output) ? output.Results : null;
        }

        int FindElementCount(string name)
        {
            return _isValid && _outputs.TryGetValue(name, out Output output) ? output.ElementCount : 0;
        }

        public void Dispose()
        {
            foreach (var output in _outputs.Values)
                output.Dispose();
            _outputs.Clear();
            _textures.Clear();
            _compute?.Dispose();
            _compute = null;
            _program = null;
            _isValid = false;
            _restart = true;
        }

        public void SetInputs(Dictionary<string, List<IGH_Goo>> inputs, string folder)
        {
            _inputs = inputs;
            _folder = folder;
            _inputsChanged = true;
            _dataChanged = true;
            var ids = new List<string>();
            foreach (var goo in inputs.Values)
            {
                if (goo.Count > 0 && ComputeOutput.IsOutput(goo[0], out string id))
                    ids.Add(id);
            }
            InputBufferIds = ids;

            _hold = HasInput(ResetName) && inputs[ResetName][0] != null && inputs[ResetName][0].CastTo(out bool reset) && reset;
            if (_hold)
                _restart = true;
        }

        /// <param name="program">must be a compiled compute function</param>
        public void Update(ShaderProgram program)
        {
            if (!_inputsChanged && _program == program)
                return;
            if (_program != program)
                Dispose(); // the names and types of everything can be different
            _inputsChanged = false;
            _dataChanged = true;
            _program = program;
            _compute = _compute ?? new GpuCompute();
            ClearResults();

            var outputs = program.Parameters.Where(p => p.ValueType == ShaderValueType.RWStructuredBuffer).ToList();
            // Rhino can draw while an image is downloaded. Wait until everything is set
            _isValid = false;
            bool isValid = outputs.Count > 0;
            if (!isValid)
                AddProblem("The code needs a RWStructuredBuffer to write results to");
            isValid = UpdateCounts(outputs) && isValid;
            foreach (var output in outputs)
                isValid = UpdateOutput(output) && isValid;
            foreach (var parameter in program.Parameters)
            {
                switch (parameter.ValueType)
                {
                    case ShaderValueType.RWStructuredBuffer:
                        break;
                    case ShaderValueType.RWTexture2D:
                        AddProblem($"'{parameter.Name}' is a RWTexture2D, which can not be used yet. Write to a RWStructuredBuffer instead");
                        isValid = false;
                        break;
                    default:
                        isValid = UpdateVariable(parameter) && isValid;
                        break;
                }
            }
            _isValid = isValid;
        }

        bool UpdateCounts(List<ShaderParameter> outputs)
        {
            var counts = new[] { 0, 1, 1 };
            if (HasInput(CountName))
            {
                var goo = _inputs[CountName];
                for (int i = 0; i < goo.Count && i < counts.Length; i++)
                {
                    var value = new float[1];
                    if (!GooConverter.TryGetInt(goo[i], out counts[i]) && GooConverter.ToFloats(goo[i], value, 0, 1))
                        counts[i] = (int)value[0];
                }
            }
            else
            {
                // The longest list of starting values. Otherwise the longest list that is read
                counts[0] = outputs.Select(p => ListLength(p.Name)).DefaultIfEmpty(0).Max();
                if (counts[0] == 0)
                {
                    counts[0] = _program.Parameters.Where(p => p.ValueType == ShaderValueType.StructuredBuffer)
                        .Select(p => ListLength(p.Name)).DefaultIfEmpty(0).Max();
                }
                if (counts[0] == 0)
                    AddProblem($"Add an input named {CountName} with the number of results, or connect a list of starting values to an input with the name of a RWStructuredBuffer");
            }

            if (!counts.SequenceEqual(_counts))
                _restart = true;
            _counts = counts;
            if (counts.Any(c => c < 1))
                return false;

            _program.GetThreadGroupSize(out int x, out int y, out int z);
            var sizes = new[] { x, y, z };
            for (int i = 0; i < 3; i++)
            {
                long size = Math.Max(1, sizes[i]);
                long groups = (counts[i] + size - 1) / size;
                if (groups > MaxGroups)
                {
                    AddProblem($"{CountName} is too large. The most for this shader is {MaxGroups * size}. Use larger values for [numthreads] to increase that");
                    return false;
                }
                _groupCounts[i] = (int)groups;
            }
            return true;
        }

        int ListLength(string name)
        {
            if (!HasInput(name))
                return 0;
            if (ComputeOutput.IsOutput(_inputs[name][0], out string id))
                return ComputeOutput.FindIteration(id)?.FindElementCount(id.Substring(id.LastIndexOf(':') + 1)) ?? 0;
            return _inputs[name].Count;
        }

        bool UpdateOutput(ShaderParameter parameter)
        {
            string name = parameter.Name;
            if (!_outputs.TryGetValue(name, out Output output))
                _outputs[name] = output = new Output();

            Array start = null;
            long count = (long)_counts[0] * _counts[1] * _counts[2];
            if (HasInput(name))
            {
                var goo = _inputs[name];
                if (ComputeOutput.IsOutput(goo[0], out _))
                {
                    AddProblem($"The starting values for '{name}' can not come from another GL Compute component. Read its results with a StructuredBuffer instead");
                    return false;
                }
                // One value is used for all of them. A list can have a different length than the others
                if (goo.Count > 1)
                    count = goo.Count;
                if (!IsPossibleSize(parameter, count))
                    return false;
                start = CreateElements(parameter, goo, (int)count);
                if (start == null)
                    return false;
            }
            else if (!IsPossibleSize(parameter, count))
                return false;

            // Moving a slider for something else does not start over
            if (output.ElementCount != count || output.ElementSize != parameter.BufferElementSize || !SameElements(output.Start, start))
                _restart = true;
            output.ElementCount = (int)count;
            output.ElementSize = parameter.BufferElementSize;
            output.Start = start;
            return true;
        }

        bool IsPossibleSize(ShaderParameter parameter, long count)
        {
            if (count > 0 && count * parameter.BufferElementSize <= int.MaxValue)
                return true;
            if (count > 0)
                AddProblem($"'{parameter.Name}' is too large");
            return false;
        }

        bool UpdateVariable(ShaderParameter parameter)
        {
            string name = parameter.Name;
            if (parameter.ValueType == ShaderValueType.StructuredBuffer && name.StartsWith(PreviousPrefix, StringComparison.Ordinal))
            {
                string outputName = name.Substring(PreviousPrefix.Length);
                if (!_outputs.TryGetValue(outputName, out Output output) || output.ElementSize != parameter.BufferElementSize)
                {
                    AddProblem($"'{name}' needs a RWStructuredBuffer named '{outputName}' with the same type");
                    return false;
                }
                if (output.Previous == null)
                {
                    output.Previous = new ShaderBuffer();
                    _restart = true;
                }
                return true;
            }

            // Run sets the values of these
            if (name == CountName || name == StepName)
            {
                if (SlangBuiltIn.FindComputeUniform(name).IsDeclaredAs(parameter))
                    return true;
                if (name == CountName && (parameter.ValueType == ShaderValueType.Int2 || parameter.ValueType == ShaderValueType.Int3))
                    return true;
                AddProblem($"'{name}' needs to be declared as {SlangBuiltIn.FindComputeUniform(name).UniformDeclaration}");
                return false;
            }

            bool rc = UpdateParameter(_compute, _textures, parameter, 0);
            if (_frameTextures.TryGetValue(name, out string texture) && FrameTextures.IsComponentOutput(texture, out _))
                AddProblem($"'{name}' can not use the output of a GL Shader component, because that is drawn later");
            return rc;
        }

        /// <returns>reason that it could not run, or null</returns>
        public string Run(DisplayPipeline display, bool everyFrame)
        {
            if (!_isValid)
                return null;

            // Results are not copied to another display technology
            bool restart = _restart || _technology != display.Technology;
            long upstreamVersion = _computeBuffers.Values.Sum(id => ComputeOutput.FindIteration(id)?._version ?? 0);
            if (!everyFrame)
                restart = restart || _dataChanged || upstreamVersion != _upstreamVersion;
            if (!restart && (!everyFrame || _hold || _lastFrame == ComputeFrames.Number))
                return null;

            // Wait for the results that this reads. Their component reports why there are none
            if (!SetComputeBuffers(_compute, _program, out string error))
                return error;

            if (restart)
            {
                foreach (var output in _outputs)
                {
                    if (!output.Value.SetStart())
                        return $"Could not create a buffer for '{output.Key}'";
                }
                _step = 0;
                _restart = false;
                _technology = display.Technology;
            }

            foreach (var parameter in _program.Parameters)
            {
                switch (parameter.Name)
                {
                    case CountName:
                        SetCount(parameter);
                        break;
                    case StepName:
                        _compute.SetUniform(StepName, _step);
                        break;
                    case TimeDeltaName when !HasInput(TimeDeltaName):
                        _compute.SetUniform(TimeDeltaName, _step == 0 ? 0.0 : ComputeFrames.Seconds);
                        break;
                    default:
                        if (!HasInput(parameter.Name))
                            SlangBuiltIn.Set(_compute, parameter, display);
                        break;
                }
            }
            SetFrameTextures(_compute);
            foreach (var output in _outputs)
            {
                if (output.Value.Previous != null)
                {
                    // Read what was written the last time
                    var results = output.Value.Results;
                    output.Value.Results = output.Value.Previous;
                    output.Value.Previous = results;
                    _compute.SetBuffer(PreviousPrefix + output.Key, output.Value.Previous);
                }
                _compute.SetBuffer(output.Key, output.Value.Results);
            }

            _lastFrame = ComputeFrames.Number;
            if (!_compute.Dispatch(display, _program, _groupCounts[0], _groupCounts[1], _groupCounts[2], out error))
            {
                _restart = true; // do not continue with results that were not calculated
                _step = 0;
                return error;
            }
            _step++;
            _version++;
            _upstreamVersion = upstreamVersion;
            _dataChanged = false;
            return null;
        }

        void SetCount(ShaderParameter parameter)
        {
            if (parameter.ValueType == ShaderValueType.Int2)
                _compute.SetUniformArray(CountName, 2, new[] { _counts[0], _counts[1] });
            else if (parameter.ValueType == ShaderValueType.Int3)
                _compute.SetUniformArray(CountName, 3, _counts);
            else
                _compute.SetUniform(CountName, _counts[0] * _counts[1] * _counts[2]);
        }
    }
}
