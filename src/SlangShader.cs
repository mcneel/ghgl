using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace ghgl
{
    enum ShaderLanguage
    {
        /// <summary>
        /// One GLSL source for each stage, drawn by ghgl with OpenGL. This is what every definition
        /// saved before Slang was supported uses, and it only works when Rhino draws with OpenGL.
        /// </summary>
        Glsl = 0,
        /// <summary>
        /// One Slang source with a vertex and a fragment function, drawn by Rhino with any display
        /// technology that Rhino.Display.ShaderProgram supports.
        /// </summary>
        Slang = 1
    }

    /// <summary>
    /// Slang source and everything needed to draw with it
    /// </summary>
    class SlangShader
    {
        string _code = "";
        ShaderProgram _program; // null for a GL Compute component
        readonly List<SlangIteration> _iterations = new List<SlangIteration>();
        int _iterationCount;
        string _lastDrawError;
        static DisplayTechnology _lastTechnology = DisplayTechnology.None;

        public string Code
        {
            get => _code;
            set
            {
                value = value ?? "";
                if (string.Equals(_code, value, StringComparison.Ordinal))
                    return;
                _code = value;
                Wrangle = null;
                _program?.Dispose();
                _program = null;
                ComputeProgram?.Dispose();
                ComputeProgram = null;
                _lastDrawError = null;
            }
        }

        /// <summary>
        /// Technology that viewports are drawn with, or None if that is not known yet
        /// </summary>
        public static DisplayTechnology ViewportTechnology
        {
            get
            {
                var view = Rhino.RhinoDoc.ActiveDoc?.Views.ActiveView;
                var technology = view?.DisplayPipeline?.Technology ?? DisplayTechnology.None;
                return technology == DisplayTechnology.None ? _lastTechnology : technology;
            }
        }

        public static void SetDrawnTechnology(DisplayTechnology technology)
        {
            _lastTechnology = technology;
        }

        /// <summary>
        /// Compile for the technology that viewports use, so errors are found before drawing
        /// </summary>
        public bool Compile()
        {
            if (string.IsNullOrWhiteSpace(_code))
                return false;
            var technology = ViewportTechnology;
            if (technology == DisplayTechnology.None)
                technology = Rhino.Runtime.HostUtils.RunningOnOSX ? DisplayTechnology.Metal : DisplayTechnology.Direct3d11;
            if (IsWrangle)
            {
                Wrangle = Wrangle ?? new WrangleSource(_code);
                if (Wrangle.Error != null)
                    return false;
            }
            if (IsCompute)
            {
                ComputeProgram = ComputeProgram ?? new ComputeProgram(Wrangle?.ShaderCode ?? _code);
                return ComputeProgram.Compile(technology) && ComputeProgram.IsCompute;
            }
            _program = _program ?? new ShaderProgram(_code);
            return _program.Compile(technology) && !_program.IsCompute;
        }

        /// <summary>true for a GL Compute component, which has compute functions instead of vertex and fragment functions</summary>
        public bool IsCompute { get; set; }

        /// <summary>true for a GL Wrangle component. The code is only a function that a compute function calls</summary>
        public bool IsWrangle { get; set; }

        /// <summary>What was found in the code of a GL Wrangle component. null when it has not been compiled</summary>
        public WrangleSource Wrangle { get; private set; }

        /// <summary>null when the code has not been compiled, or this is not for a GL Compute component</summary>
        public ComputeProgram ComputeProgram { get; private set; }

        public bool NeedsCompile => IsCompute ? ComputeProgram == null : _program == null;

        public IReadOnlyList<ShaderDiagnostic> Diagnostics => ComputeProgram?.Diagnostics ?? _program?.Diagnostics ?? Array.Empty<ShaderDiagnostic>();

        public CompileError[] CompileErrors()
        {
            if (string.IsNullOrWhiteSpace(_code))
                return new[] { new CompileError("The shader does not have any source code") };
            if (Wrangle?.Error != null)
                return new[] { new CompileError(Wrangle.Error) };
            if (ComputeProgram != null && ComputeProgram.IsCompiled && !ComputeProgram.IsCompute)
                return new[] { new CompileError("The code needs a function that is marked with [shader(\"compute\")]. Use a GL Shader component to draw") };
            if (_program != null && _program.IsCompiled && _program.IsCompute)
                return new[] { new CompileError("This is a compute function. Use a GL Compute component to run it") };
            if (ComputeProgram != null && Wrangle == null)
                return ComputeProgram.Errors.ToArray();
            return Diagnostics.Where(d => d.IsError).Select(d => IsGenerated(d) ?
                new CompileError($"In the parameters of {WrangleSource.FunctionName}. {d.Message.Trim()}") : new CompileError(d)).ToArray();
        }

        /// <summary>true if the line of a diagnostic is not in Code</summary>
        public bool IsGenerated(ShaderDiagnostic diagnostic) => Wrangle != null && Wrangle.IsGenerated(diagnostic);

        /// <summary>
        /// Copies of the frame that this shader reads. See FrameTextures
        /// </summary>
        public IEnumerable<string> FrameTextureIds => _iterations.Take(_iterationCount).SelectMany(i => i.FrameTextureIds);

        /// <summary>
        /// Results of GL Compute components that this shader reads. See ComputeOutput
        /// </summary>
        public IEnumerable<string> ComputeResultIds => _iterations.Take(_iterationCount).SelectMany(i => i.ComputeResultIds);

        public bool IsAnimated => _program != null && _program.Parameters.Any(p => SlangBuiltIn.IsAnimated(p.Name));

        /// <summary>Call before the first SetInputs of a solution</summary>
        public void ClearInputs()
        {
            _iterationCount = 0;
            _lastDrawError = null;
        }

        /// <summary>
        /// Set the data to draw for one iteration of a component
        /// </summary>
        /// <param name="iteration"></param>
        /// <param name="inputs">data for each input of the component by name</param>
        /// <param name="meshes">null if the component does not have an input for meshes</param>
        /// <param name="drawMode"></param>
        /// <param name="vertexCount">number of vertices to draw when there is no input for it. 0 to use the data for the vertex inputs</param>
        /// <param name="folder">where to look for image files that do not exist. Can be null</param>
        /// <returns>Problems with the data that the user should know about</returns>
        public IReadOnlyList<string> SetInputs(int iteration, Dictionary<string, List<IGH_Goo>> inputs, List<Mesh> meshes, uint drawMode, int vertexCount, string folder)
        {
            while (_iterations.Count <= iteration)
                _iterations.Add(new SlangIteration(_iterations.Count));
            _iterationCount = Math.Max(_iterationCount, iteration + 1);
            var item = _iterations[iteration];
            item.SetInputs(inputs, meshes, vertexCount, folder);
            if (_program == null || !_program.IsCompiled || _program.IsCompute)
                return Array.Empty<string>();
            item.Update(_program, drawMode);
            return item.Problems;
        }

        /// <summary>
        /// Get ready to draw. FrameTextureIds is up to date after this.
        /// </summary>
        /// <returns>false if there is nothing that can be drawn</returns>
        public bool Prepare(DisplayPipeline display, uint drawMode)
        {
            // Solutions and the editor compile new code. Doing it here would compile every key press
            if (_program == null)
                return false;
            // This does nothing when it was already compiled for this technology. Errors are only
            // new when it could be compiled for another one.
            bool wasCompiled = _program.IsCompiled;
            if (!_program.Compile(display.Technology))
            {
                if (wasCompiled)
                    ReportDrawError(_program.Diagnostics.FirstOrDefault(d => d.IsError)?.ToString());
                return false;
            }

            if (_program.IsCompute)
                return false;

            if (_iterations.Count > _iterationCount)
            {
                foreach (var unused in _iterations.Skip(_iterationCount))
                    unused.Dispose();
                _iterations.RemoveRange(_iterationCount, _iterations.Count - _iterationCount);
            }

            // The code or draw mode can change without a new solution
            foreach (var iteration in _iterations)
                iteration.Update(_program, drawMode);
            return true;
        }

        public void Draw(DisplayPipeline display, uint drawMode, float pointSize, float lineWidth, bool depthTesting, bool depthWriting)
        {
            if (!Prepare(display, drawMode))
                return;
            foreach (var iteration in _iterations)
            {
                string error = iteration.Draw(display, _program, pointSize, lineWidth, depthTesting, depthWriting);
                if (error != null)
                    ReportDrawError(error);
            }
        }

        void ReportDrawError(string error)
        {
            // Once, not every frame
            if (string.IsNullOrEmpty(error) || error == _lastDrawError)
                return;
            _lastDrawError = error;
            Rhino.RhinoApp.WriteLine($"ghgl: {error}");
        }
    }

    /// <summary>
    /// Data for one iteration of a component. This is kept between solutions so meshes and images
    /// that did not change are not copied to the GPU again.
    /// </summary>
    class SlangIteration : ShaderInputs, IDisposable
    {
        /// <summary>
        /// Input that sets how many vertices are drawn, for shaders that use SV_VertexID. This is
        /// used instead of the setting of the component
        /// </summary>
        public const string VertexCountName = "_vertexCount";
        /// <summary>Input that sets how many instances are drawn, for shaders that use SV_InstanceID</summary>
        public const string InstanceCountName = "_instanceCount";

        class Item : IDisposable
        {
            public readonly ShaderDraw Draw = new ShaderDraw();
            public readonly Dictionary<string, object> Textures = new Dictionary<string, object>();
            public ShaderGeometry Geometry;
            public Mesh Mesh;
            public bool CanDraw;

            public void Dispose()
            {
                Draw.Dispose();
                Geometry?.Dispose();
            }
        }

        readonly List<Item> _items = new List<Item>();
        List<Mesh> _meshes;
        int _vertexCount;
        ShaderProgram _program; // what _items were made for
        uint _drawMode;
        bool _changed = true;
        // Results with the number of vertices and instances, or null when those are known. See ComputeOutput
        string _vertexCountId;
        string _instanceCountId;

        public SlangIteration(int index) : base(index)
        {
        }

        public void Dispose()
        {
            ClearItems();
            DisposeMeshesAndGrids();
        }

        void ClearItems()
        {
            foreach (var item in _items)
                item.Dispose();
            _items.Clear();
        }

        public void SetInputs(Dictionary<string, List<IGH_Goo>> inputs, List<Mesh> meshes, int vertexCount, string folder)
        {
            _folder = folder;
            _vertexCount = vertexCount;
            _inputs = inputs;
            _meshes = meshes;
            _changed = true;
        }

        /// <param name="program">must be compiled</param>
        /// <param name="drawMode"></param>
        public void Update(ShaderProgram program, uint drawMode)
        {
            if (!_changed && _program == program && _drawMode == drawMode)
                return;
            if (_program != program)
                ClearItems(); // the names and types of everything can be different
            _changed = false;
            _program = program;
            _drawMode = drawMode;
            ClearResults();
            UpdateMeshes(program.Parameters);
            UpdateGrids(program.Parameters);
            _vertexCountId = _meshes == null ? FindCountOutput(VertexCountName) : null;
            _instanceCountId = FindCountOutput(InstanceCountName);
            // So the components that count run before this
            if (_vertexCountId != null)
                _computeResults[VertexCountName] = _vertexCountId;
            if (_instanceCountId != null)
                _computeResults[InstanceCountName] = _instanceCountId;

            int count = _meshes?.Count ?? 1;
            while (_items.Count > count)
            {
                _items[_items.Count - 1].Dispose();
                _items.RemoveAt(_items.Count - 1);
            }
            for (int i = 0; i < count; i++)
            {
                if (i == _items.Count)
                    _items.Add(new Item());
                UpdateItem(_items[i], i, _meshes?[i]);
            }
        }

        public string Draw(DisplayPipeline display, ShaderProgram program, float pointSize, float lineWidth, bool depthTesting, bool depthWriting)
        {
            string rc = null;
            foreach (var item in _items)
            {
                if (!item.CanDraw)
                    continue;
                item.Draw.PointSize = pointSize;
                item.Draw.LineWidth = lineWidth;
                item.Draw.DepthTesting = depthTesting;
                item.Draw.DepthWriting = depthWriting;
                SetFrameTextures(item.Draw);
                if (!SetComputeResults(item.Draw, program.Parameters, out string resultError) || !SetCounts(item.Draw, out resultError) ||
                    !SetGrids(item.Draw, display, display.Technology, null, null, out resultError))
                {
                    rc = resultError ?? rc;
                    continue;
                }
                if (!item.Draw.Draw(display, program, out string error))
                    rc = error;
            }
            return rc;
        }

        // This has to be done every time, because the results can move to another buffer
        bool SetCounts(ShaderDraw draw, out string error)
        {
            error = null;
            if (_vertexCountId != null)
            {
                var buffer = FindCountBuffer(VertexCountName, _vertexCountId, out error);
                if (buffer == null)
                    return false;
                draw.SetVertexCount(buffer, 0, draw.VertexCount);
            }
            if (_instanceCountId != null)
            {
                var buffer = FindCountBuffer(InstanceCountName, _instanceCountId, out error);
                if (buffer == null)
                    return false;
                draw.SetInstanceCount(buffer, 0, draw.InstanceCount);
            }
            return true;
        }

        void UpdateItem(Item item, int itemIndex, Mesh mesh)
        {
            // Rhino can draw while an image is downloaded. Wait until everything is set
            item.CanDraw = false;
            bool canDraw = UpdateGeometry(item, mesh) && _hasGrids;
            // Look for problems with these even if there is nothing to draw
            foreach (var parameter in _program.Parameters)
            {
                if (!UpdateParameter(item.Draw, item.Textures, parameter, itemIndex))
                    canDraw = false;
            }
            SetMeshes(item.Draw);

            if (_instanceCountId != null)
                item.Draw.InstanceCount = GetMaximumCount(InstanceCountName); // SetCounts sets the buffer
            else
                item.Draw.InstanceCount = TryGetCount(InstanceCountName, out int instances) ? instances : 1;
            item.CanDraw = canDraw;
        }

        int GetMaximumCount(string name)
        {
            int rc = FindMaximumCount(_program.Parameters);
            if (rc == 0)
                AddProblem($"Add an input named {MaximumCountName} with the largest number that {name} can be");
            return rc;
        }

        // Returns: false if there is nothing that can be drawn
        bool UpdateGeometry(Item item, Mesh mesh)
        {
            int vertexCount = 0;
            if (mesh != null)
            {
                vertexCount = mesh.Vertices.Count;
                if (!ReferenceEquals(item.Mesh, mesh))
                {
                    item.Geometry?.Dispose();
                    item.Geometry = new ShaderGeometry();
                    item.Mesh = null;
                    if (!item.Geometry.SetMesh(mesh))
                    {
                        AddProblem("A mesh does not have any faces that can be drawn");
                        return false;
                    }
                    item.Mesh = mesh;
                }
            }
            else if (item.Geometry == null)
                item.Geometry = new ShaderGeometry();

            // A mesh provides its own inputs. The rest come from the component
            var vertexInputs = _program.VertexInputs.Where(v => mesh == null || !v.IsBuiltIn).ToList();
            bool rc = true;
            foreach (var input in vertexInputs)
            {
                if (!HasInput(input.Name))
                {
                    AddProblem($"There is no data for vertex input '{input.Name}'");
                    rc = false;
                }
            }
            if (!rc)
                return false;

            if (mesh == null && vertexInputs.Count > 0)
            {
                // A single value is used for every vertex. Otherwise the shortest list decides
                var lengths = vertexInputs.Select(v => _inputs[v.Name].Count).Where(c => c > 1).ToList();
                vertexCount = lengths.Count > 0 ? lengths.Min() : 1;
            }
            foreach (var input in vertexInputs)
                rc = SetVertexData(item.Geometry, input, vertexCount) && rc;
            item.Draw.Geometry = item.Geometry;
            if (!rc)
                return false;

            int requested;
            if (_vertexCountId != null)
            {
                requested = _vertexCount > 0 && !HasInput(MaximumCountName) ? _vertexCount : GetMaximumCount(VertexCountName);
                if (requested == 0)
                    return false;
                if (_drawMode == OpenGL.GL_LINE_LOOP || _drawMode == OpenGL.GL_TRIANGLE_FAN)
                {
                    AddProblem($"This draw mode can not get {VertexCountName} from a GL Compute component. Use another one");
                    return false;
                }
            }
            else if (!TryGetCount(VertexCountName, out requested))
                requested = _vertexCount > 0 ? _vertexCount : -1;
            if (requested >= 0 && mesh == null)
                vertexCount = _program.VertexInputs.Count > 0 ? Math.Min(requested, vertexCount) : requested;
            else if (vertexCount == 0)
                AddProblem($"The shader does not have vertex inputs. Right click on the component to set the Vertex Count, or add an input named {VertexCountName}");
            return vertexCount > 0 && SetTopology(item.Draw, mesh, vertexCount);
        }

        bool SetVertexData(ShaderGeometry geometry, ShaderVertexInput input, int vertexCount)
        {
            if (!TryGetComponents(input.ValueType, out bool isFloat, out int components))
            {
                AddProblem($"The type of vertex input '{input.Name}' is not supported");
                return false;
            }
            var goo = _inputs[input.Name];
            if (isFloat)
            {
                var values = ToFloats(input.Name, input.ValueType, goo, vertexCount, components);
                return geometry.SetVertexData(input.Name, components, values);
            }
            var ints = ToInts(input.Name, input.ValueType, goo, vertexCount, components);
            return geometry.SetVertexData(input.Name, components, ints);
        }

        bool SetTopology(ShaderDraw draw, Mesh mesh, int vertexCount)
        {
            int[] indices = null;
            int drawCount = mesh == null ? vertexCount : 0;
            switch (_drawMode)
            {
                case OpenGL.GL_POINTS:
                    draw.Topology = ShaderTopology.Points;
                    drawCount = vertexCount; // each vertex of a mesh once
                    break;
                case OpenGL.GL_LINES:
                    draw.Topology = ShaderTopology.Lines;
                    if (mesh != null)
                        indices = EdgeIndices(mesh);
                    break;
                case OpenGL.GL_LINE_STRIP:
                    draw.Topology = ShaderTopology.LineStrip;
                    break;
                case OpenGL.GL_LINE_LOOP:
                    draw.Topology = ShaderTopology.LineStrip;
                    indices = new int[vertexCount + 1]; // the last one is 0
                    for (int i = 0; i < vertexCount; i++)
                        indices[i] = i;
                    break;
                case OpenGL.GL_TRIANGLES:
                    draw.Topology = ShaderTopology.Triangles;
                    break;
                case OpenGL.GL_TRIANGLE_STRIP:
                    draw.Topology = ShaderTopology.TriangleStrip;
                    break;
                case OpenGL.GL_TRIANGLE_FAN:
                    if (vertexCount < 3)
                        return false;
                    draw.Topology = ShaderTopology.Triangles;
                    indices = new int[(vertexCount - 2) * 3];
                    for (int i = 0; i < vertexCount - 2; i++)
                    {
                        indices[i * 3 + 1] = i + 1;
                        indices[i * 3 + 2] = i + 2;
                    }
                    break;
                default:
                    AddProblem("This draw mode needs a geometry shader and can not be used with Slang");
                    return false;
            }
            draw.VertexCount = drawCount;
            return draw.SetIndices(indices);
        }

        static int[] EdgeIndices(Mesh mesh)
        {
            var indices = new List<int>(6 * mesh.Faces.TriangleCount + 8 * mesh.Faces.QuadCount);
            foreach (var face in mesh.Faces)
            {
                int corners = face.IsQuad ? 4 : 3;
                for (int i = 0; i < corners; i++)
                {
                    indices.Add(face[i]);
                    indices.Add(face[(i + 1) % corners]);
                }
            }
            return indices.ToArray();
        }
    }

    /// <summary>Converts Grasshopper data to the values that shaders use</summary>
    static class GooConverter
    {
        public static bool TryGetInt(IGH_Goo goo, out int value)
        {
            value = 0;
            if (!(goo is GH_Integer integer))
                return false;
            value = integer.Value;
            return true;
        }

        /// <param name="goo"></param>
        /// <param name="values">array to write to</param>
        /// <param name="start">index of the first value to write</param>
        /// <param name="components">number of values to write. 9 and 16 are matrices in row major order</param>
        /// <returns>false if goo can not be converted</returns>
        public static bool ToFloats(IGH_Goo goo, float[] values, int start, int components)
        {
            if (goo == null)
                return false;
            switch (components)
            {
                case 1:
                    if (goo.CastTo(out double number))
                        return Write(values, start, number);
                    if (goo.CastTo(out int integer))
                        return Write(values, start, integer);
                    if (goo.CastTo(out bool boolean))
                        return Write(values, start, boolean ? 1 : 0);
                    return goo.CastTo(out string text) && double.TryParse(text, out number) && Write(values, start, number);
                case 2:
                    if (goo.CastTo(out Point3d point) || TryGetVector(goo, out point))
                        return Write(values, start, point.X, point.Y);
                    if (goo.CastTo(out Point2d point2d))
                        return Write(values, start, point2d.X, point2d.Y);
                    return goo.CastTo(out Vector2d vector2d) && Write(values, start, vector2d.X, vector2d.Y);
                case 3:
                    if (goo is GH_Colour && goo.CastTo(out System.Drawing.Color rgb))
                        return Write(values, start, rgb.R / 255.0, rgb.G / 255.0, rgb.B / 255.0);
                    return (goo.CastTo(out point) || TryGetVector(goo, out point)) && Write(values, start, point.X, point.Y, point.Z);
                case 4:
                    if (goo is GH_Vector && TryGetVector(goo, out point))
                        return Write(values, start, point.X, point.Y, point.Z, 0);
                    if (goo is GH_Point && goo.CastTo(out point))
                        return Write(values, start, point.X, point.Y, point.Z, 1);
                    return goo.CastTo(out System.Drawing.Color color) &&
                        Write(values, start, color.R / 255.0, color.G / 255.0, color.B / 255.0, color.A / 255.0);
                case 9:
                case 16:
                    if (!goo.CastTo(out Transform xform))
                        return false;
                    int size = components == 9 ? 3 : 4;
                    for (int row = 0; row < size; row++)
                    {
                        for (int column = 0; column < size; column++)
                            values[start + row * size + column] = (float)xform[row, column];
                    }
                    return true;
            }
            return false;
        }

        static bool TryGetVector(IGH_Goo goo, out Point3d point)
        {
            bool rc = goo.CastTo(out Vector3d vector);
            point = new Point3d(vector);
            return rc;
        }

        static bool Write(float[] values, int start, params double[] numbers)
        {
            for (int i = 0; i < numbers.Length; i++)
                values[start + i] = (float)numbers[i];
            return true;
        }
    }
}
