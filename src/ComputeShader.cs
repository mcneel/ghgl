using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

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

        /// <returns>ShaderBuffer or ShaderTexture. null if it does not exist or could not be calculated</returns>
        public static IDisposable FindResults(string id)
        {
            return TryParse(id, out _, out _, out string name) ? FindIteration(id)?.FindResults(name) : null;
        }

        public static string FindName(string id) => TryParse(id, out _, out _, out string name) ? name : null;

        /// <summary>Copy results to the CPU. See ComputeIteration.Read</summary>
        public static double[] Read(string id, out int componentCount, out string error)
        {
            componentCount = 0;
            error = "There are no results";
            TryParse(id, out _, out _, out string name);
            return FindIteration(id)?.Read(name, out componentCount, out error);
        }
    }

    /// <summary>
    /// Counts frames. Every viewport is drawn on its own, but a simulation should not run faster
    /// when there are more of them. A new frame starts when a viewport is drawn again.
    /// </summary>
    static class ComputeFrames
    {
        // A simulation should not jump after it was hidden or Rhino was busy
        public const double MaxSeconds = 0.1;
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
    /// Runs the compute functions of a GL Compute component. This and ComputeIteration are the only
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

        /// <summary>Variables that are written, in the order that they are declared. Empty when the code is not compiled</summary>
        public IReadOnlyList<ShaderParameter> Outputs
        {
            get
            {
                var program = _shader.ComputeProgram;
                if (program == null || !program.IsCompiled || !program.IsCompute)
                    return Array.Empty<ShaderParameter>();
                return program.Parameters.Where(ComputeIteration.IsOutput).ToList();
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
            var program = _shader.ComputeProgram;
            if (program == null || !program.IsCompiled || !program.IsCompute)
                return Array.Empty<string>();
            item.Update(program, _shader.Wrangle);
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
        public bool Prepare(DisplayTechnology technology)
        {
            // Solutions and the editor compile new code. See SlangShader.Prepare
            var program = _shader.ComputeProgram;
            if (program == null)
                return false;
            bool wasCompiled = program.IsCompiled;
            if (!program.Compile(technology))
            {
                if (wasCompiled)
                    ReportError(program.Errors.FirstOrDefault()?.ToString());
                return false;
            }
            if (!program.IsCompute)
                return false;

            foreach (var unused in _iterations.Skip(_iterationCount))
                unused.Dispose();
            _iterations.RemoveRange(_iterationCount, _iterations.Count - _iterationCount);

            // The code can change without a new solution
            foreach (var iteration in _iterations)
                iteration.Update(program, _shader.Wrangle);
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
                string error = iteration.Run(display, display.Technology, RunEveryFrame);
                if (error != null)
                    ReportError(error);
            }
        }

        /// <summary>
        /// Calculate results during a solution if they are missing or out of date. Call Prepare
        /// first, and run the components that this one depends on first.
        /// </summary>
        /// <returns>reason that it could not run, or null</returns>
        public string RunWithoutView(DisplayTechnology technology)
        {
            string rc = null;
            foreach (var iteration in _iterations)
                rc = iteration.Run(null, technology, RunEveryFrame) ?? rc;
            return rc;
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
        /// <summary>
        /// Name of a RWStructuredBuffer with one uint that is 0 at the start of every step. Functions that
        /// make a list use it to count, and the output can be a count for other components
        /// </summary>
        public const string CounterName = "_counter";
        /// <summary>Input with the width, height and depth of textures that are written, when that is not _count</summary>
        public const string TextureSizeName = "_textureSize";
        /// <summary>Input that goes back to the starting values, and stays there while it is true</summary>
        public const string ResetName = "_reset";
        /// <summary>Uniform with the number of times that this ran since the start</summary>
        public const string StepName = "_step";
        /// <summary>Input with the number of steps to run at a time. 1 without it</summary>
        public const string IterationsName = "_iterations";
        /// <summary>
        /// Start of the name of a StructuredBuffer, Texture2D or Texture3D that has the results of the previous
        /// step. For example _previous_position for a RWStructuredBuffer named position.
        /// </summary>
        public const string PreviousPrefix = "_previous_";
        /// <summary>Start of the name of an input with the number of times to run a function in every step. 1 without it</summary>
        public const string RepeatPrefix = "_repeat_";
        /// <summary>Start of the name of an input that is used instead of _count for a function</summary>
        public const string CountPrefix = "_count_";
        /// <summary>Uniform with the number of times that this function already ran in this step</summary>
        public const string RepeatName = "_repeat";
        const string TimeDeltaName = "_timeDelta";
        const int MaxGroups = 65535;
        // The GPU runs behind the CPU. Without waiting now and then a lot of iterations could not be canceled
        const int RunsBeforeWaiting = 32;
        // A step of several functions has a lot of small runs, and waiting in every frame would be slow
        const int RunsBeforeWaitingForSeveral = 256;

        const int MaxTextureSize = 16384;
        const int MaxTextureSize3D = 2048;

        /// <summary>Something that the compute function writes</summary>
        abstract class Output : IDisposable
        {
            /// <summary>ShaderBuffer or ShaderTexture</summary>
            public IDisposable Results { get; private set; }
            /// <summary>Results before the last run. null when no function needs both</summary>
            public IDisposable Previous { get; private set; }
            /// <summary>true when a function wrote to this since the start</summary>
            public bool IsWritten { get; private set; }

            protected Output()
            {
                Results = Create();
            }

            protected abstract IDisposable Create();
            protected abstract bool SetStart(IDisposable results);
            protected abstract void SetVariable(GpuCompute compute, string name, IDisposable results);

            public void AddPrevious() => Previous = Create();

            public bool SetStart()
            {
                IsWritten = false;
                return SetStart(Results) && (Previous == null || SetStart(Previous));
            }

            /// <summary>Write to the other one, and read what was written the last time</summary>
            public void Switch() => (Results, Previous) = (Previous, Results);

            /// <summary>Set the variables for the next run of a function</summary>
            /// <param name="compute"></param>
            /// <param name="name"></param>
            /// <param name="writes">the function has a variable to write this</param>
            /// <param name="reads">the function has a variable to read what was written before</param>
            /// <param name="canSwitch">false when Switch was already called for this step</param>
            public void SetVariables(GpuCompute compute, string name, bool writes, bool reads, bool canSwitch)
            {
                if (writes && reads && canSwitch)
                    Switch();
                if (reads)
                    SetVariable(compute, PreviousPrefix + name, writes || !canSwitch ? Previous : Results);
                if (writes)
                {
                    SetVariable(compute, name, Results);
                    IsWritten = true;
                }
            }

            public void Dispose()
            {
                Results.Dispose();
                Previous?.Dispose();
            }
        }

        class BufferOutput : Output
        {
            public int ElementSize;
            public int ElementCount;
            public Array Start; // null for zeros
            /// <summary>Results of another component to start with, or null. See ComputeOutput</summary>
            public string StartId;
            /// <summary>The buffer for StartId. Only used in the first step, and null when that was copied</summary>
            public ShaderBuffer Upstream;

            protected override IDisposable Create() => new ShaderBuffer();

            /// <summary>Call after SetStart when there is a StartId</summary>
            /// <returns>false if upstream could not be copied</returns>
            public bool SetUpstream(ShaderBuffer upstream, out string error)
            {
                error = null;
                Upstream = upstream;
                if (upstream.ElementCount >= ElementCount)
                    return true; // it can be read without a copy
                Upstream = null;
                switch (ElementSize)
                {
                    case 4: return CopyRepeated<float>(upstream, out error);
                    case 8: return CopyRepeated<Point2f>(upstream, out error);
                    case 12: return CopyRepeated<Point3f>(upstream, out error);
                    default: return CopyRepeated<Vec4>(upstream, out error);
                }
            }

            // T only needs to have the right size
            bool CopyRepeated<T>(ShaderBuffer upstream, out string error) where T : unmanaged
            {
                var elements = new T[ElementCount];
                int count = upstream.ElementCount;
                var data = new T[count];
                if (!upstream.GetData(0, data, out error))
                    return false;
                Array.Copy(data, elements, count);
                Array.Fill(elements, data[count - 1], count, elements.Length - count);
                return ((ShaderBuffer)Results).SetData(elements) && (Previous == null || ((ShaderBuffer)Previous).SetData(elements));
            }

            protected override bool SetStart(IDisposable results)
            {
                var buffer = (ShaderBuffer)results;
                return Start == null ? buffer.SetSize(ElementSize, ElementCount) : SetElements(buffer, Start);
            }

            protected override void SetVariable(GpuCompute compute, string name, IDisposable results) => compute.SetBuffer(name, (ShaderBuffer)results);
        }

        class TextureOutput : Output
        {
            public ShaderTextureFormat Format;
            public int Width;
            public int Height;
            public int Depth; // 0 for a RWTexture2D
            public byte[] Start; // null for zeros
            public object StartKey; // different when the image is different

            protected override IDisposable Create() => new ShaderTexture();

            protected override bool SetStart(IDisposable results)
            {
                var texture = (ShaderTexture)results;
                if (Depth > 0)
                    return texture.SetSize(Format, Width, Height, Depth);
                return Start == null ? texture.SetSize(Format, Width, Height) : texture.SetData(Format, Width, Height, Start);
            }

            protected override void SetVariable(GpuCompute compute, string name, IDisposable results) => compute.SetTexture(name, (ShaderTexture)results);
        }

        public static bool IsOutput(ShaderParameter parameter)
        {
            return parameter.ValueType == ShaderValueType.RWStructuredBuffer || IsWrittenTexture(parameter);
        }

        static bool IsWrittenTexture(ShaderParameter parameter)
        {
            return parameter.ValueType == ShaderValueType.RWTexture2D || parameter.ValueType == ShaderValueType.RWTexture3D;
        }

        readonly Dictionary<string, Output> _outputs = new Dictionary<string, Output>();
        /// <summary>How to run one of the functions</summary>
        class FunctionRun
        {
            readonly HashSet<string> _names;

            public FunctionRun(ShaderProgram program)
            {
                Program = program;
                _names = new HashSet<string>(program.Parameters.Select(p => p.Name));
            }

            public ShaderProgram Program { get; }
            /// <summary>Empty when there is only one function</summary>
            public string Name => Program.ComputeFunction;
            public int RepeatCount = 1;
            public int[] Counts;
            public readonly int[] GroupCounts = new int[3];
            /// <summary>Input with CountId, or null</summary>
            public string CountInput;
            /// <summary>Result of another component with the count, or null when Counts has it. See ComputeOutput</summary>
            public string CountId;

            public bool Uses(string name) => _names.Contains(name);
        }

        readonly Dictionary<string, object> _textures = new Dictionary<string, object>();
        readonly List<FunctionRun> _runs = new List<FunctionRun>();
        int[] _counts = { 0, 0, 0 };
        int[] _textureSize = { 0, 0, 0 };
        string _countId; // result of another component with the count, or null when _counts has it. See ComputeOutput
        int _maximumCount; // number of elements in buffers without starting values
        GpuCompute _compute;
        ComputeProgram _program; // what _outputs were made for
        DisplayTechnology _technology = DisplayTechnology.None; // what has the results
        bool _inputsChanged = true; // Update has to be called
        bool _isValid;
        bool _restart = true;
        bool _hold; // stay at the start
        bool _dataChanged = true; // the results are for other inputs
        WrangleSource _wrangle; // null for a GL Compute component
        bool _isCanceled;
        int _step;
        int _runsSinceWaiting;
        long _startVersion; // of the results of other components that this started with
        int _lastFrame = -1;
        DateTime _lastRunTime;
        DateTime _lastDrawTime; // last time that this ran for a view
        long _version;
        long _upstreamVersion;

        public ComputeIteration(int index) : base(index)
        {
        }

        /// <summary>Results of other components that are connected to the inputs</summary>
        public IReadOnlyList<string> InputBufferIds { get; private set; } = Array.Empty<string>();

        public bool IsRunning => _isValid && !(_hold && _step > 0);

        public void Restart()
        {
            _restart = true;
            _isCanceled = false;
        }

        /// <summary>Changes every time that this runs</summary>
        public long Version => _version;

        /// <returns>null if there is no result with this name, or it can not be calculated</returns>
        public IDisposable FindResults(string name)
        {
            return _isValid && _step > 0 && _outputs.TryGetValue(name, out Output output) ? output.Results : null;
        }

        /// <summary>
        /// Copy results to the CPU. This waits for the GPU to finish.
        /// </summary>
        /// <param name="name">name of the RWStructuredBuffer</param>
        /// <param name="componentCount">numbers in each result, from 1 to 4</param>
        /// <param name="error"></param>
        /// <returns>all numbers of the first result, then the second one and so on. null on failure</returns>
        public double[] Read(string name, out int componentCount, out string error)
        {
            componentCount = 0;
            error = null;
            var results = FindResults(name);
            if (results == null)
            {
                error = $"There are no results for '{name}'";
                return null;
            }
            if (results is ShaderTexture texture)
                return Read(texture, out componentCount, out error);
            var buffer = (ShaderBuffer)results;
            var type = _program.Parameters.First(p => p.Name == name).BufferElementType;
            if (!TryGetComponents(type, out bool isFloat, out componentCount) || componentCount > 4)
            {
                error = $"The elements of '{name}' need to be float, int, uint or vectors of them to read them";
                return null;
            }
            switch (componentCount)
            {
                case 1: return Read<float>(buffer, type, isFloat, out error);
                case 2: return Read<Point2f>(buffer, type, isFloat, out error);
                case 3: return Read<Point3f>(buffer, type, isFloat, out error);
                default: return Read<Vec4>(buffer, type, isFloat, out error);
            }
        }

        // Starts with z = 0 and y = 0, and x changes first
        static double[] Read(ShaderTexture texture, out int componentCount, out string error)
        {
            componentCount = texture.Format == ShaderTextureFormat.R32Float ? 1 : 4;
            var bytes = new byte[texture.Width * texture.Height * Math.Max(texture.Depth, 1) * ShaderTexture.BytesPerPixel(texture.Format)];
            if (!texture.GetData(bytes, out error))
                return null;
            return componentCount == 1 ? ToDoubles<byte, float>(bytes, v => v) : ToDoubles<byte, Half>(bytes, v => (double)v);
        }

        // T only needs to have the right size
        static double[] Read<T>(ShaderBuffer buffer, ShaderValueType type, bool isFloat, out string error) where T : unmanaged
        {
            var elements = new T[buffer.ElementCount];
            if (!buffer.GetData(0, elements, out error))
                return null;
            if (isFloat)
                return ToDoubles<T, float>(elements, v => v);
            if (type >= ShaderValueType.UInt && type <= ShaderValueType.UInt4)
                return ToDoubles<T, uint>(elements, v => v);
            return ToDoubles<T, int>(elements, v => v);
        }

        static double[] ToDoubles<T, TValue>(T[] elements, Func<TValue, double> convert) where T : unmanaged where TValue : unmanaged
        {
            var values = MemoryMarshal.Cast<T, TValue>(elements.AsSpan());
            var rc = new double[values.Length];
            for (int i = 0; i < rc.Length; i++)
                rc[i] = convert(values[i]);
            return rc;
        }

        /// <returns>true if this writes a buffer with this name that has one integer in each element</returns>
        public bool HasIntegers(string name)
        {
            return _program != null && _program.Parameters.Any(p => p.Name == name && p.ValueType == ShaderValueType.RWStructuredBuffer &&
                (p.BufferElementType == ShaderValueType.UInt || p.BufferElementType == ShaderValueType.Int));
        }

        public int FindElementCount(string name)
        {
            return _isValid && _outputs.TryGetValue(name, out Output output) && output is BufferOutput buffer ? buffer.ElementCount : 0;
        }

        /// <returns>null if this does not write a texture with this name</returns>
        int[] FindTextureSize(string name)
        {
            return _isValid && _outputs.TryGetValue(name, out Output output) && output is TextureOutput texture ?
                new[] { texture.Width, texture.Height, texture.Depth } : null;
        }

        public void Dispose()
        {
            Clear();
            DisposeMeshesAndGrids();
        }

        void Clear()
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
            _isCanceled = false;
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

        /// <param name="program">must be compiled compute functions</param>
        /// <param name="wrangle">what the program was made from, or null</param>
        public void Update(ComputeProgram program, WrangleSource wrangle)
        {
            if (!_inputsChanged && _program == program)
                return;
            if (_program != program)
                Clear(); // the names and types of everything can be different
            _inputsChanged = false;
            _dataChanged = true;
            _program = program;
            _wrangle = wrangle;
            _compute = _compute ?? new GpuCompute();
            ClearResults();

            UpdateMeshes(program.Parameters);
            UpdateGrids(program.Parameters);
            var outputs = program.Parameters.Where(IsOutput).ToList();
            // Rhino can draw while an image is downloaded. Wait until everything is set
            _isValid = false;
            bool isValid = outputs.Count > 0;
            if (!isValid)
                AddProblem("The code needs a RWStructuredBuffer, RWTexture2D or RWTexture3D to write results to");
            var buffers = outputs.Where(p => p.ValueType == ShaderValueType.RWStructuredBuffer).ToList();
            var textures = outputs.Where(IsWrittenTexture).ToList();
            isValid = UpdateStartImages(textures) && isValid;
            isValid = UpdateTextureSize(textures) && isValid;
            isValid = UpdateCounts(buffers) && isValid;
            foreach (var buffer in buffers)
                isValid = UpdateBuffer(buffer) && isValid;
            foreach (var texture in textures)
                isValid = UpdateTexture(texture) && isValid;
            isValid = isValid && UpdateRuns();
            CheckFunctionInputs();
            foreach (var parameter in program.Parameters.Where(p => !IsOutput(p)))
                isValid = UpdateVariable(parameter) && isValid;
            SetMeshes(_compute);
            _isValid = isValid && _hasGrids;
        }

        bool UpdateCounts(List<ShaderParameter> buffers)
        {
            var outputs = buffers.Where(p => p.Name != CounterName).ToList();
            var counts = new[] { 0, 1, 1 };
            _countId = FindCountOutput(CountName);
            if (_countId != null)
            {
                if (_wrangle != null)
                {
                    AddProblem($"{CountName} needs to be a number here. Only GL Compute and GL Shader can use a count that is on the GPU");
                    return false;
                }
                _computeResults[CountName] = _countId; // so its component runs before this
                counts[0] = FindMaximumCount(CountName);
            }
            else if (_wrangle != null)
                counts[0] = FindElementCount();
            else if (HasInput(CountName))
                ReadIntegers(CountName, counts);
            else
            {
                // The longest list of starting values. Otherwise the longest list that is read
                counts[0] = outputs.Select(p => ListLength(p.Name)).DefaultIfEmpty(0).Max();
                if (counts[0] == 0 && (outputs.Count > 0 || _textureSize[0] == 0))
                    counts[0] = LongestRead();
                if (counts[0] == 0 && _program.HasSeveral)
                    counts[0] = LargestFunctionCount();
                if (counts[0] == 0 && _textureSize[0] > 0)
                {
                    // Once for each pixel
                    counts[0] = _textureSize[0];
                    counts[1] = _textureSize[1];
                    counts[2] = Math.Max(1, _textureSize[2]);
                }
                if (counts[0] == 0 && buffers.Count > 0)
                    AddProblem($"Add an input named {CountName} with the number of results, or connect a list of starting values to an input with the name of a RWStructuredBuffer");
            }

            if (!counts.SequenceEqual(_counts))
                _restart = true;
            _counts = counts;
            if (counts.Any(c => c < 1))
                return false;
            _maximumCount = 0;
            if (_wrangle == null && TryGetCount(MaximumCountName, out _maximumCount) && _maximumCount < 1)
            {
                AddProblem($"{MaximumCountName} needs to be at least 1");
                return false;
            }

            return true;
        }

        // Longest list that is read. Counts from other components are also buffers, but not lists
        int LongestRead()
        {
            return _program.Parameters.Where(p => p.ValueType == ShaderValueType.StructuredBuffer && p.Name != CountName &&
                !_program.Functions.Any(f => f.ComputeFunction.Length > 0 && p.Name == CountPrefix + f.ComputeFunction))
                .Select(p => ListLength(p.Name)).DefaultIfEmpty(0).Max();
        }

        // The most that a count from another component can be
        int FindMaximumCount(string countName)
        {
            int rc = LongestRead();
            if (rc == 0 && !TryGetCount(MaximumCountName, out rc))
                AddProblem($"Add an input named {MaximumCountName} with the largest number that {countName} can be");
            return rc;
        }

        // For buffers when only the functions have counts
        int LargestFunctionCount()
        {
            long rc = 0;
            foreach (var function in _program.Functions)
            {
                string name = CountPrefix + function.ComputeFunction;
                if (!HasInput(name) || FindCountOutput(name) != null)
                    continue;
                var counts = new[] { 0, 1, 1 };
                ReadIntegers(name, counts);
                if (counts.All(c => c > 0))
                    rc = Math.Max(rc, (long)counts[0] * counts[1] * counts[2]);
            }
            return (int)Math.Min(rc, int.MaxValue);
        }

        // Call this after everything that is written has a size
        bool UpdateRuns()
        {
            _runs.Clear();
            _runs.AddRange(_program.Functions.Select(f => new FunctionRun(f)));
            bool rc = true;
            foreach (var run in _runs)
            {
                run.Counts = _counts;
                run.CountId = _countId;
                run.CountInput = CountName;
                if (_wrangle != null)
                {
                    int rows = (_counts[0] - 1) / WrangleSource.RowSize + 1;
                    run.GroupCounts[0] = rows > 1 ? MaxGroups : (_counts[0] - 1) / WrangleSource.GroupSize + 1;
                    run.GroupCounts[1] = rows;
                    run.GroupCounts[2] = 1;
                    continue;
                }
                rc = (!_program.HasSeveral || UpdateFunctionInputs(run)) && UpdateGroups(run) && rc;
            }
            return rc;
        }

        // Only when there are several functions
        bool UpdateFunctionInputs(FunctionRun run)
        {
            var written = run.Program.Parameters.Where(IsOutput).ToList();
            if (written.Count == 0)
            {
                AddProblem($"'{run.Name}' does not write anything. A compute function needs a RWStructuredBuffer, RWTexture2D or RWTexture3D to write to");
                return false;
            }

            if (TryGetCount(RepeatPrefix + run.Name, out int repeat))
                run.RepeatCount = repeat; // can be 0 to leave it out

            string countName = CountPrefix + run.Name;
            if (HasInput(countName))
            {
                run.CountInput = countName;
                run.CountId = FindCountOutput(countName);
                run.Counts = new[] { 0, 1, 1 };
                if (run.CountId != null)
                {
                    _computeResults[countName] = run.CountId; // so its component runs before this
                    run.Counts[0] = FindMaximumCount(countName);
                    return run.Counts[0] > 0;
                }
                ReadIntegers(countName, run.Counts);
                if (run.Counts.All(c => c > 0))
                    return true;
                AddProblem($"{countName} needs to be at least 1. Use 0 for {RepeatPrefix}{run.Name} to leave the function out");
                return false;
            }

            written.RemoveAll(p => p.Name == CounterName);
            if (written.Count > 0 && written.All(IsWrittenTexture))
            {
                // Once for each pixel, because _count is usually for the buffers of the other functions
                var texture = (TextureOutput)_outputs[written[0].Name];
                run.Counts = new[] { texture.Width, texture.Height, Math.Max(1, texture.Depth) };
                run.CountId = null;
            }
            return true;
        }

        bool UpdateGroups(FunctionRun run)
        {
            run.Program.GetThreadGroupSize(out int x, out int y, out int z);
            var sizes = new[] { x, y, z };
            for (int i = 0; i < 3; i++)
            {
                long size = Math.Max(1, sizes[i]);
                long groups = (run.Counts[i] + size - 1) / size;
                if (groups > MaxGroups)
                {
                    string shader = run.Name.Length > 0 ? $"'{run.Name}'" : "this shader";
                    AddProblem($"{run.CountInput} is too large. The most for {shader} is {MaxGroups * size}. Use larger values for [numthreads] to increase that");
                    return false;
                }
                run.GroupCounts[i] = (int)groups;
            }
            return true;
        }

        // Find inputs for a function that is not in the code, for example after it was renamed
        void CheckFunctionInputs()
        {
            if (_wrangle != null)
                return;
            foreach (string input in _inputs.Keys)
            {
                string prefix = new[] { RepeatPrefix, CountPrefix }.FirstOrDefault(p => input.StartsWith(p, StringComparison.Ordinal));
                if (prefix == null || _program.Parameters.Any(p => p.Name == input))
                    continue;
                string function = input.Substring(prefix.Length);
                if (!_program.HasSeveral)
                    AddProblem($"{input} is only used when the code has several compute functions. Use {(prefix == RepeatPrefix ? IterationsName : CountName)} instead");
                else if (!_program.Functions.Any(f => f.ComputeFunction == function))
                    AddProblem($"There is no compute function named '{function}' for the input {input}. The functions are {string.Join(", ", _program.Functions.Select(f => f.ComputeFunction))}");
            }
        }

        // The longest list for a wrangle. Lists that are used as a whole only count when there is nothing else
        int FindElementCount()
        {
            if (HasInput(CountName))
            {
                var count = new int[1];
                ReadIntegers(CountName, count);
                if (count[0] < 1)
                    AddProblem($"{CountName} needs to be at least 1");
                return count[0];
            }
            int Longest(WrangleParameterKind kind) => _wrangle.Parameters.Where(p => p.IsInput && p.Kind == kind)
                .Select(p => ListLength(p.Name)).DefaultIfEmpty(0).Max();
            int rc = Longest(WrangleParameterKind.Element);
            return Math.Max(1, rc > 0 ? rc : Longest(WrangleParameterKind.Buffer));
        }

        void ReadIntegers(string name, int[] values)
        {
            var goo = _inputs[name];
            for (int i = 0; i < goo.Count && i < values.Length; i++)
            {
                var value = new float[1];
                if (!GooConverter.TryGetInt(goo[i], out values[i]) && GooConverter.ToFloats(goo[i], value, 0, 1))
                    values[i] = (int)value[0];
            }
        }

        // RhinoCommon only has the type of the elements for buffers, so find RWTexture2D<float> and RWTexture3D<float> in the code
        bool HasOneFloat(string name)
        {
            return Regex.IsMatch(ComputeProgram.RemoveComments(_program.Source), $@"\bRWTexture[23]D\s*<\s*float\s*>\s*(\w+\s*,\s*)*{Regex.Escape(name)}\b");
        }

        // Get the images for inputs with the same name as a texture that is written
        bool UpdateStartImages(List<ShaderParameter> parameters)
        {
            bool rc = true;
            foreach (var parameter in parameters)
            {
                string name = parameter.Name;
                if (!_outputs.TryGetValue(name, out Output existing))
                    _outputs[name] = existing = new TextureOutput();
                var output = (TextureOutput)existing;
                // Color images also use this because every graphics card can filter it, and results can be more than 1
                output.Format = HasOneFloat(name) ? ShaderTextureFormat.R32Float : ShaderTextureFormat.RGBA16Float;
                if (parameter.ValueType == ShaderValueType.RWTexture3D)
                {
                    if (HasInput(name))
                    {
                        AddProblem($"'{name}' can not have an input with starting values, because it is a RWTexture3D. Write them when {StepName} is 0");
                        rc = false;
                    }
                    continue;
                }
                if (!HasInput(name))
                {
                    if (output.StartKey != null)
                        _restart = true;
                    output.Start = null;
                    output.StartKey = null;
                    continue;
                }
                var goo = _inputs[name][0];
                if (ComputeOutput.IsOutput(goo, out _) || (goo != null && goo.CastTo(out string id) && FrameTextures.IsComponentOutput(id, out _)))
                {
                    AddProblem($"The starting image for '{name}' can not come from another component. Read that with a Texture2D instead");
                    rc = false;
                    continue;
                }
                var image = FindImage(name, goo, out object key, out bool dispose);
                if (key != null && Equals(key, output.StartKey))
                    continue;
                output.Start = null;
                output.StartKey = null;
                var bitmap = image?.GetBitmap();
                if (bitmap == null)
                {
                    AddProblem($"Could not get an image for '{name}'");
                    rc = false;
                    continue;
                }
                output.Start = GetPixels(bitmap, output.Format);
                output.StartKey = key;
                output.Width = bitmap.Width;
                output.Height = bitmap.Height;
                _restart = true;
                if (dispose)
                    bitmap.Dispose();
            }
            return rc;
        }

        // The bottom row is the first one, so texture coordinates are the same as for other images
        static byte[] GetPixels(System.Drawing.Bitmap bitmap, ShaderTextureFormat format)
        {
            int width = bitmap.Width;
            int height = bitmap.Height;
            int components = format == ShaderTextureFormat.R32Float ? 1 : 4;
            var rc = new byte[width * height * ShaderTexture.BytesPerPixel(format)];
            var halfs = components == 4 ? MemoryMarshal.Cast<byte, Half>(rc.AsSpan()) : default;
            var floats = components == 1 ? MemoryMarshal.Cast<byte, float>(rc.AsSpan()) : default;
            var values = Enumerable.Range(0, 256).Select(i => (Half)(i / 255.0f)).ToArray();
            var row = new byte[width * 4]; // blue, green, red, alpha
            var bits = bitmap.LockBits(new System.Drawing.Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits.Scan0, (height - 1 - y) * bits.Stride), row, 0, row.Length);
                for (int x = 0; x < width; x++)
                {
                    int pixel = y * width + x;
                    if (components == 1)
                        floats[pixel] = row[x * 4 + 2] / 255.0f;
                    else
                    {
                        halfs[pixel * 4] = values[row[x * 4 + 2]];
                        halfs[pixel * 4 + 1] = values[row[x * 4 + 1]];
                        halfs[pixel * 4 + 2] = values[row[x * 4]];
                        halfs[pixel * 4 + 3] = values[row[x * 4 + 3]];
                    }
                }
            }
            bitmap.UnlockBits(bits);
            return rc;
        }

        // Textures that do not have a starting image all have the same size
        bool UpdateTextureSize(List<ShaderParameter> parameters)
        {
            var size = new[] { 0, 0, 0 };
            bool is3D = parameters.Any(p => p.ValueType == ShaderValueType.RWTexture3D);
            if (parameters.Count > 0)
            {
                var start = parameters.Select(p => (TextureOutput)_outputs[p.Name]).FirstOrDefault(o => o.Start != null);
                if (HasInput(TextureSizeName))
                    ReadIntegers(TextureSizeName, size);
                else if (start != null)
                    size = new[] { start.Width, start.Height, 0 };
                else if (HasInput(CountName) && _inputs[CountName].Count > 1)
                    ReadIntegers(CountName, size);
                else
                    size = FindInputTextureSize(is3D) ?? size;
                if (!is3D)
                    size[2] = 0;
                int most = is3D ? MaxTextureSize3D : MaxTextureSize;
                if (size[0] < 1 || size[1] < 1 || (is3D && size[2] < 1))
                {
                    AddProblem(is3D ?
                        $"Add an input named {TextureSizeName} with three numbers, the width, height and depth of the results in pixels" :
                        $"Add an input named {TextureSizeName} with two numbers, the width and height of the results in pixels");
                    size = new[] { 0, 0, 0 };
                }
                else if (size.Max() > most || (is3D && (long)size[0] * size[1] * size[2] * 8 > int.MaxValue))
                {
                    AddProblem(size.Max() > most ?
                        $"{TextureSizeName} is too large. The most is {most}" :
                        $"{TextureSizeName} is too large. There is not enough memory for all of the pixels");
                    size = new[] { 0, 0, 0 };
                }
            }
            _textureSize = size;
            return parameters.Count == 0 || size[0] > 0;
        }

        // Size of the first texture from another GL Compute component
        int[] FindInputTextureSize(bool is3D)
        {
            foreach (var parameter in _program.Parameters.Where(p => p.ValueType == (is3D ? ShaderValueType.Texture3D : ShaderValueType.Texture2D)))
            {
                if (HasInput(parameter.Name) && ComputeOutput.IsOutput(_inputs[parameter.Name][0], out string id))
                {
                    var size = ComputeOutput.FindIteration(id)?.FindTextureSize(ComputeOutput.FindName(id));
                    if (size != null)
                        return size;
                }
            }
            return null;
        }

        bool UpdateTexture(ShaderParameter parameter)
        {
            var output = (TextureOutput)_outputs[parameter.Name];
            int depth = parameter.ValueType == ShaderValueType.RWTexture3D ? _textureSize[2] : 0;
            if (output.Start != null) // keeps the size of its image
                return Math.Max(output.Width, output.Height) <= MaxTextureSize;
            if (output.Width != _textureSize[0] || output.Height != _textureSize[1] || output.Depth != depth)
                _restart = true;
            output.Width = _textureSize[0];
            output.Height = _textureSize[1];
            output.Depth = depth;
            return output.Width > 0;
        }

        int ListLength(string name)
        {
            if (!HasInput(name))
                return 0;
            if (ComputeOutput.IsOutput(_inputs[name][0], out string id))
                return ComputeOutput.FindIteration(id)?.FindElementCount(ComputeOutput.FindName(id)) ?? 0;
            return _inputs[name].Count;
        }

        bool UpdateBuffer(ShaderParameter parameter)
        {
            string name = parameter.Name;
            if (!_outputs.TryGetValue(name, out Output existing))
                _outputs[name] = existing = new BufferOutput();
            var output = (BufferOutput)existing;

            Array start = null;
            string startId = null;
            long count = _maximumCount > 0 ? _maximumCount : (long)_counts[0] * _counts[1] * _counts[2];
            if (name == CounterName && _wrangle == null)
            {
                count = 1;
                if (HasInput(name) || !HasIntegers(name))
                {
                    AddProblem(HasInput(name) ?
                        $"{CounterName} can not have an input, because it is always 0 at the start" :
                        $"{CounterName} needs to be declared as RWStructuredBuffer<uint> {CounterName}");
                    return false;
                }
            }
            if (_wrangle != null)
            {
                if (!IsPossibleSize(parameter, count))
                    return false;
                if (_wrangle.Find(name).IsInput)
                {
                    if (!HasInput(name))
                    {
                        AddProblem($"There is no data for '{name}'");
                        return false;
                    }
                    var goo = _inputs[name];
                    if (ComputeOutput.IsOutput(goo[0], out startId))
                        _computeResults[name] = startId; // checks the type. The variable is set to another buffer before this runs
                    else
                    {
                        if (goo.Count > 1 && goo.Count < count)
                            goo = goo.Concat(Enumerable.Repeat(goo[goo.Count - 1], (int)count - goo.Count)).ToList();
                        start = CreateElements(parameter, goo, (int)count);
                        if (start == null)
                            return false;
                    }
                }
            }
            else if (HasInput(name))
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
            if (output.ElementCount != count || output.ElementSize != parameter.BufferElementSize ||
                output.StartId != startId || !SameElements(output.Start, start))
                _restart = true;
            output.ElementCount = (int)count;
            output.ElementSize = parameter.BufferElementSize;
            output.Start = start;
            output.StartId = startId;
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
            bool isTexture = IsReadTexture(parameter);
            if ((isTexture || parameter.ValueType == ShaderValueType.StructuredBuffer) && name.StartsWith(PreviousPrefix, StringComparison.Ordinal))
            {
                string outputName = name.Substring(PreviousPrefix.Length);
                _outputs.TryGetValue(outputName, out Output output);
                bool is3D = parameter.ValueType == ShaderValueType.Texture3D;
                if (isTexture ? !(output is TextureOutput written) || written.Depth > 0 != is3D : (output as BufferOutput)?.ElementSize != parameter.BufferElementSize)
                {
                    AddProblem(isTexture ?
                        $"'{name}' needs a RW{parameter.ValueType} named '{outputName}'" :
                        $"'{name}' needs a RWStructuredBuffer named '{outputName}' with the same type");
                    return false;
                }
                // One is enough when they are always used by different functions
                if (output.Previous == null && (outputName == CounterName ||
                    _program.Functions.Any(f => f.Parameters.Any(p => p.Name == name) && f.Parameters.Any(p => p.Name == outputName))))
                {
                    output.AddPrevious();
                    _restart = true;
                }
                return true;
            }

            if (_wrangle != null && name.StartsWith(WrangleSource.ListLengthPrefix, StringComparison.Ordinal))
                return true; // Run sets it
            if (parameter.ValueType == ShaderValueType.StructuredBuffer && !HasInput(name) && _wrangle?.Find(name)?.DefaultValue != null)
            {
                // The default value is used, but shaders can not run without a buffer
                return SetElements(_compute, name, CreateZero(parameter.BufferElementSize));
            }

            if (name == CountName && (_countId != null || parameter.ValueType == ShaderValueType.StructuredBuffer))
            {
                bool isBuffer = parameter.ValueType == ShaderValueType.StructuredBuffer;
                if (isBuffer && _countId != null)
                    return UpdateParameter(_compute, _textures, parameter, 0);
                AddProblem(isBuffer ?
                    $"{CountName} is a number, so it needs to be declared as uniform int {CountName}" :
                    $"{CountName} comes from another component. Declare it as StructuredBuffer<uint> {CountName} and use {CountName}[0]");
                return false;
            }

            // Run sets the values of these
            if (name == CountName || name == StepName || name == TextureSizeName || (name == MaximumCountName && _maximumCount > 0) ||
                (name == RepeatName && !HasInput(name)))
            {
                if (SlangBuiltIn.FindComputeUniform(name).IsDeclaredAs(parameter))
                    return true;
                if (name == CountName && (parameter.ValueType == ShaderValueType.Int2 || parameter.ValueType == ShaderValueType.Int3))
                    return true;
                if (name == TextureSizeName && parameter.ValueType == ShaderValueType.Int3)
                    return true;
                AddProblem($"'{name}' needs to be declared as {SlangBuiltIn.FindComputeUniform(name).UniformDeclaration}");
                return false;
            }

            bool rc = UpdateParameter(_compute, _textures, parameter, 0);
            if (_frameTextures.TryGetValue(name, out string texture) && FrameTextures.IsComponentOutput(texture, out _))
                AddProblem($"'{name}' can not use the output of a GL Shader component, because that is drawn later");
            return rc;
        }

        static Array CreateZero(int elementSize)
        {
            switch (elementSize)
            {
                case 4: return new float[1];
                case 8: return new Point2f[1];
                case 12: return new Point3f[1];
                default: return new Vec4[1];
            }
        }

        // Variables with a value that only exists while a view is drawn
        string FindViewVariable()
        {
            foreach (var parameter in _program.Parameters)
            {
                string name = parameter.Name;
                if (_computeResults.ContainsKey(name) || name.StartsWith(PreviousPrefix, StringComparison.Ordinal))
                    continue;
                if ((HasInput(name) && parameter.ValueType != ShaderValueType.Texture2D) || name == "_time" || name == TimeDeltaName || name == "_date")
                    continue;
                // Images and copies of the frame also need a view
                if (parameter.IsBuiltIn || SlangBuiltIn.FindUniform(name) != null || parameter.ValueType == ShaderValueType.Texture2D)
                    return name;
            }
            return null;
        }

        /// <param name="display">null to run during a solution, without a view</param>
        /// <param name="technology"></param>
        /// <param name="everyFrame"></param>
        /// <returns>reason that it could not run, or null</returns>
        public string Run(DisplayPipeline display, DisplayTechnology technology, bool everyFrame)
        {
            if (!_isValid || _isCanceled)
                return null;

            // Results are not copied to another display technology
            bool restart = _restart || _technology != technology;
            long upstreamVersion = _computeResults.Values.Sum(id => ComputeOutput.FindIteration(id)?._version ?? 0);
            long startVersion = _outputs.Values.OfType<BufferOutput>().Where(o => o.StartId != null)
                .Sum(o => ComputeOutput.FindIteration(o.StartId)?._version ?? 0);
            restart = restart || startVersion != _startVersion;
            if (!everyFrame)
                restart = restart || _dataChanged || upstreamVersion != _upstreamVersion;
            if (!restart && (!everyFrame || _hold))
                return null;
            var now = DateTime.UtcNow;
            if (!restart && display != null && _lastFrame == ComputeFrames.Number)
                return null;
            // Drawing moves a simulation forward. When nothing draws it, every solution of the
            // component does. _dataChanged makes that one step for everything that reads the results
            if (!restart && display == null && (!_dataChanged || (now - _lastDrawTime).TotalSeconds < 1))
                return null;
            if (display == null)
            {
                string variable = FindViewVariable();
                if (variable != null)
                    return $"The code uses {variable}, so it can only run while a view is drawn. Connect the results to a GL Shader component, then recompute to read them";
            }

            // Wait for the results that this reads. Their component reports why there are none
            if (!SetComputeResults(_compute, _program.Parameters, out string error))
                return error;
            foreach (var run in _runs)
            {
                if (run.CountId != null && FindCountBuffer(run.CountInput, run.CountId, out error) == null)
                    return error;
            }

            if (restart)
            {
                foreach (var output in _outputs)
                {
                    if (!output.Value.SetStart())
                        return $"Could not create the results for '{output.Key}'";
                    if (output.Value is BufferOutput buffer && buffer.StartId != null &&
                        !buffer.SetUpstream((ShaderBuffer)ComputeOutput.FindResults(buffer.StartId), out error))
                        return error;
                }
                _step = 0;
                _startVersion = startVersion;
                _restart = false;
                _technology = technology;
            }

            foreach (var parameter in _program.Parameters)
            {
                if (_wrangle != null && parameter.Name.StartsWith(WrangleSource.ListLengthPrefix, StringComparison.Ordinal))
                    _compute.SetUniform(parameter.Name, ListLength(parameter.Name.Substring(WrangleSource.ListLengthPrefix.Length)));
                switch (parameter.Name)
                {
                    case TextureSizeName:
                        _compute.SetUniformArray(TextureSizeName, parameter.ValueType == ShaderValueType.Int3 ? 3 : 2,
                            parameter.ValueType == ShaderValueType.Int3 ? _textureSize : new[] { _textureSize[0], _textureSize[1] });
                        break;
                    case MaximumCountName when _maximumCount > 0:
                        _compute.SetUniform(MaximumCountName, _maximumCount);
                        break;
                    case TimeDeltaName when !HasInput(TimeDeltaName):
                        _compute.SetUniform(TimeDeltaName, _step == 0 ? 0.0 :
                            display != null ? ComputeFrames.Seconds : Math.Min(ComputeFrames.MaxSeconds, (now - _lastRunTime).TotalSeconds));
                        break;
                }
            }
            if (display != null)
                SetFrameTextures(_compute);
            _lastFrame = ComputeFrames.Number;
            _lastRunTime = now;
            if (display != null)
                _lastDrawTime = now;
            var iterationCount = new[] { 1 };
            if (HasInput(IterationsName))
                ReadIntegers(IterationsName, iterationCount);
            _runsSinceWaiting = 0;
            for (int i = 1; i <= Math.Max(1, iterationCount[0]); i++)
            {
                if (!RunStep(display, technology, out error))
                {
                    _restart = true; // do not continue with results that were not calculated
                    _step = 0;
                    return error;
                }
            }
            _version++;
            _upstreamVersion = upstreamVersion;
            _dataChanged = false;
            return null;
        }

        // Every function once, or as often as its _repeat_ input says
        bool RunStep(DisplayPipeline display, DisplayTechnology technology, out string error)
        {
            error = null;
            if (_program.Parameters.Any(p => p.Name == StepName))
                _compute.SetUniform(StepName, _step);
            if (_wrangle == null && _outputs.TryGetValue(CounterName, out Output counter))
            {
                if (counter.Previous != null)
                    counter.Switch();
                ((ShaderBuffer)counter.Results).SetSize(sizeof(uint), 1); // fills it with 0
            }

            var builtGrids = new HashSet<string>();
            foreach (var run in _runs)
            {
                var count = run.Program.Parameters.FirstOrDefault(p => p.Name == CountName);
                if (count != null)
                    SetCount(count, run.Counts);
                bool usesRepeat = run.Uses(RepeatName) && !HasInput(RepeatName);
                var newGrids = run.RepeatCount > 0 ? FindGrids(run.Program).Where(builtGrids.Add).ToList() : new List<string>();
                for (int i = 0; i < run.RepeatCount; i++)
                {
                    if (WaitAndCheckCancel(out error))
                        return false;
                    if (usesRepeat)
                        _compute.SetUniform(RepeatName, i);
                    // Once in a step, because building them is a lot of work. This is done before SetVariables, which
                    // switches the results with the ones that were written before
                    if (i == 0 && newGrids.Count > 0 && !SetGrids(_compute, display, technology, FindPreviousPoints, newGrids, out error))
                        return false;
                    foreach (var output in _outputs)
                    {
                        output.Value.SetVariables(_compute, output.Key, run.Uses(output.Key), run.Uses(PreviousPrefix + output.Key),
                            output.Key != CounterName || _wrangle != null);
                        if (_step == 0 && output.Value is BufferOutput buffer && buffer.Upstream != null)
                            _compute.SetBuffer(PreviousPrefix + output.Key, buffer.Upstream);
                    }
                    if (!RunFunction(run, display, technology, out error))
                    {
                        if (error != null && run.Name.Length > 0)
                            error = $"{run.Name}: {error}";
                        return false;
                    }
                }
            }
            _step++;
            return true;
        }

        bool RunFunction(FunctionRun run, DisplayPipeline display, DisplayTechnology technology, out string error)
        {
            if (run.CountId != null)
            {
                var countBuffer = FindCountBuffer(run.CountInput, run.CountId, out error);
                return countBuffer != null && (display != null ?
                    _compute.DispatchThreads(display, run.Program, countBuffer, 0, run.Counts[0], out error) :
                    _compute.DispatchThreads(technology, run.Program, countBuffer, 0, run.Counts[0], out error));
            }
            var groups = run.GroupCounts;
            return display != null ?
                _compute.Dispatch(display, run.Program, groups[0], groups[1], groups[2], out error) :
                _compute.Dispatch(technology, run.Program, groups[0], groups[1], groups[2], out error);
        }

        /// <summary>Call before every run of a function</summary>
        /// <returns>true if Esc is down</returns>
        bool WaitAndCheckCancel(out string error)
        {
            error = null;
            if (_runsSinceWaiting >= (_program.HasSeveral ? RunsBeforeWaitingForSeveral : RunsBeforeWaiting))
            {
                _runsSinceWaiting = 0;
                WaitForGpu();
                if (Grasshopper.Kernel.GH_Document.IsEscapeKeyDown())
                {
                    _isCanceled = true; // or the next frame starts again
                    error = "Canceled. Recompute to start again";
                    return true;
                }
            }
            _runsSinceWaiting++;
            return false;
        }

        // Read a result, which is only possible after it was calculated
        void WaitForGpu()
        {
            if (!(_outputs.Values.FirstOrDefault(o => o is BufferOutput)?.Results is ShaderBuffer buffer))
                return;
            switch (buffer.ElementSize)
            {
                case 4: buffer.GetData(0, new float[1]); break;
                case 8: buffer.GetData(0, new Point2f[1]); break;
                case 12: buffer.GetData(0, new Point3f[1]); break;
                case 16: buffer.GetData(0, new Vec4[1]); break;
            }
        }

        // Without starting values every point is at the origin in the first step, and all of them
        // would be neighbors of each other. That can take long enough for the GPU to be reset.
        ShaderBuffer FindPreviousPoints(string name)
        {
            var output = (BufferOutput)_outputs[name];
            if (_step == 0 && output.Upstream != null)
                return output.Upstream;
            return !output.IsWritten && output.Start == null && output.StartId == null ? null : (ShaderBuffer)output.Results;
        }

        void SetCount(ShaderParameter parameter, int[] counts)
        {
            if (parameter.ValueType == ShaderValueType.StructuredBuffer)
                return; // SetComputeResults did
            if (parameter.ValueType == ShaderValueType.Int2)
                _compute.SetUniformArray(CountName, 2, new[] { counts[0], counts[1] });
            else if (parameter.ValueType == ShaderValueType.Int3)
                _compute.SetUniformArray(CountName, 3, counts);
            else
                _compute.SetUniform(CountName, counts[0] * counts[1] * counts[2]);
        }
    }
}
