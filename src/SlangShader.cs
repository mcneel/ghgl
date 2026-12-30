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
        ShaderProgram _program;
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
                _program?.Dispose();
                _program = null;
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
            if (_program == null)
                _program = new ShaderProgram(_code);
            return _program.Compile(technology);
        }

        public bool NeedsCompile => _program == null;

        public IReadOnlyList<ShaderDiagnostic> Diagnostics => _program?.Diagnostics ?? Array.Empty<ShaderDiagnostic>();

        public CompileError[] CompileErrors()
        {
            if (string.IsNullOrWhiteSpace(_code))
                return new[] { new CompileError("The shader does not have any source code") };
            return Diagnostics.Where(d => d.IsError).Select(d => new CompileError(d.Message, d.Line)).ToArray();
        }

        /// <summary>
        /// Copies of the frame that this shader reads. See FrameTextures
        /// </summary>
        public IEnumerable<string> FrameTextureIds => _iterations.Take(_iterationCount).SelectMany(i => i.FrameTextureIds);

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
            if (_program == null || !_program.IsCompiled)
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
    class SlangIteration : IDisposable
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

        readonly int _index;
        readonly List<Item> _items = new List<Item>();
        readonly List<string> _problems = new List<string>();
        // Names of Texture2D variables, and the copy of the frame that each one reads
        readonly Dictionary<string, string> _frameTextures = new Dictionary<string, string>();
        Dictionary<string, List<IGH_Goo>> _inputs = new Dictionary<string, List<IGH_Goo>>();
        List<Mesh> _meshes;
        int _vertexCount;
        string _folder;
        ShaderProgram _program; // what _items were made for
        uint _drawMode;
        bool _changed = true;

        public SlangIteration(int index)
        {
            _index = index;
        }

        public IReadOnlyList<string> Problems => _problems;

        public IEnumerable<string> FrameTextureIds => _frameTextures.Values;

        public void Dispose()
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
                Dispose(); // the names and types of everything can be different
            _changed = false;
            _program = program;
            _drawMode = drawMode;
            _problems.Clear();
            _frameTextures.Clear();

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
                foreach (var parameter in program.Parameters)
                {
                    if (!HasInput(parameter.Name))
                        SlangBuiltIn.Set(item.Draw, parameter, display);
                }
                foreach (var frameTexture in _frameTextures)
                {
                    var texture = FrameTextures.Find(frameTexture.Value);
                    if (texture != null)
                        item.Draw.SetTexture(frameTexture.Key, texture);
                    else
                        item.Draw.RemoveValue(frameTexture.Key); // reads as 0
                }
                if (!item.Draw.Draw(display, program, out string error))
                    rc = error;
            }
            return rc;
        }

        bool HasInput(string name) => _inputs.TryGetValue(name, out var goo) && goo.Count > 0;

        void AddProblem(string problem)
        {
            if (!_problems.Contains(problem)) // every mesh has the same ones
                _problems.Add(problem);
        }

        void UpdateItem(Item item, int itemIndex, Mesh mesh)
        {
            item.CanDraw = UpdateGeometry(item, mesh);
            // Look for problems with these even if there is nothing to draw
            foreach (var parameter in _program.Parameters)
            {
                if (!UpdateParameter(item, parameter, itemIndex))
                    item.CanDraw = false;
            }

            item.Draw.InstanceCount = TryGetCount(InstanceCountName, out int instances) ? instances : 1;
        }

        bool TryGetCount(string name, out int count)
        {
            count = 0;
            if (!HasInput(name))
                return false;
            var value = new float[1];
            if (GooConverter.ToFloats(_inputs[name][0], value, 0, 1))
                count = Math.Max(0, (int)value[0]);
            else
                AddProblem($"{name} is not a number");
            return true;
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

            if (!TryGetCount(VertexCountName, out int requested))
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

        // Returns: false if the shader can not be drawn
        bool UpdateParameter(Item item, ShaderParameter parameter, int itemIndex)
        {
            string name = parameter.Name;
            if (parameter.ValueType == ShaderValueType.Sampler)
                return true; // Rhino sets these

            if (!HasInput(name))
            {
                item.Draw.RemoveValue(name);
                item.Textures.Remove(name);
                if (parameter.ValueType == ShaderValueType.StructuredBuffer)
                {
                    AddProblem($"There is no data for buffer '{name}'");
                    return false;
                }
                if (parameter.IsBuiltIn)
                    return true;

                var builtIn = SlangBuiltIn.FindUniform(name);
                if (builtIn != null)
                {
                    if (!builtIn.IsDeclaredAs(parameter))
                        AddProblem($"'{name}' needs to be declared as {builtIn.UniformDeclaration}");
                    else if (parameter.ValueType == ShaderValueType.Texture2D)
                        _frameTextures[name] = name;
                }
                else
                    AddProblem($"There is no data for '{name}'");
                return true;
            }

            var goo = _inputs[name];
            switch (parameter.ValueType)
            {
                case ShaderValueType.Texture2D:
                    SetTexture(item, name, goo[0]);
                    return true;
                case ShaderValueType.StructuredBuffer:
                    return SetBuffer(item.Draw, parameter, goo);
            }

            if (!TryGetComponents(parameter.ValueType, out bool isFloat, out int components))
            {
                AddProblem($"The type of '{name}' is not supported");
                return true;
            }

            int count;
            if (parameter.ArrayCount > 0)
                count = Math.Min(parameter.ArrayCount, goo.Count);
            else
            {
                // Lists are matched to iterations of the component or to its meshes
                int index = Math.Min(itemIndex, goo.Count - 1);
                if (itemIndex == 0 && _index < goo.Count)
                    index = _index;
                goo = new List<IGH_Goo> { goo[index] };
                count = 1;
            }
            if (isFloat)
                item.Draw.SetUniformArray(name, components, ToFloats(name, parameter.ValueType, goo, count, components));
            else
                item.Draw.SetUniformArray(name, components, ToInts(name, parameter.ValueType, goo, count, components));
            return true;
        }

        bool SetBuffer(ShaderDraw draw, ShaderParameter parameter, List<IGH_Goo> goo)
        {
            string name = parameter.Name;
            var type = parameter.BufferElementType;
            if (!TryGetComponents(type, out bool isFloat, out int components) || components > 4)
            {
                AddProblem($"The elements of buffer '{name}' need to be float, int, uint or vectors of them");
                return false;
            }
            if (isFloat)
            {
                var f = ToFloats(name, type, goo, goo.Count, components);
                switch (components)
                {
                    case 1: return draw.SetBuffer(name, f);
                    case 2: return draw.SetBuffer(name, Group(f, 2, i => new Point2f(f[i], f[i + 1])));
                    case 3: return draw.SetBuffer(name, Group(f, 3, i => new Point3f(f[i], f[i + 1], f[i + 2])));
                    default: return draw.SetBuffer(name, Group(f, 4, i => new Vec4(f[i], f[i + 1], f[i + 2], f[i + 3])));
                }
            }
            var n = ToInts(name, type, goo, goo.Count, components);
            switch (components)
            {
                case 1: return draw.SetBuffer(name, n);
                case 2: return draw.SetBuffer(name, Group(n, 2, i => new Int2 { X = n[i], Y = n[i + 1] }));
                case 3: return draw.SetBuffer(name, Group(n, 3, i => new Int3 { X = n[i], Y = n[i + 1], Z = n[i + 2] }));
                default: return draw.SetBuffer(name, Group(n, 4, i => new Int4 { X = n[i], Y = n[i + 1], Z = n[i + 2], W = n[i + 3] }));
            }
        }

        struct Int2 { public int X, Y; }
        struct Int3 { public int X, Y, Z; }
        struct Int4 { public int X, Y, Z, W; }

        static T[] Group<T>(Array values, int size, Func<int, T> create)
        {
            var rc = new T[values.Length / size];
            for (int i = 0; i < rc.Length; i++)
                rc[i] = create(i * size);
            return rc;
        }

        void SetTexture(Item item, string name, IGH_Goo goo)
        {
            // Something that is different when the image is different
            object key = null;
            GLSLViewModel.SamplerUniformData image = null;
            bool dispose = false;
            if (goo != null && goo.CastTo(out string path) && !string.IsNullOrWhiteSpace(path))
            {
                if (FrameTextures.IsComponentOutput(path, out _))
                {
                    item.Textures.Remove(name);
                    _frameTextures[name] = path;
                    return;
                }
                bool isUrl = path.StartsWith("http:/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("https:/", StringComparison.OrdinalIgnoreCase);
                if (!isUrl && !System.IO.File.Exists(path) && _folder != null)
                    path = System.IO.Path.Combine(_folder, System.IO.Path.GetFileName(path));
                key = System.IO.File.Exists(path) ? $"{path}|{System.IO.File.GetLastWriteTimeUtc(path).Ticks}" : path;
                image = new GLSLViewModel.SamplerUniformData(name, path);
                dispose = true;
            }
            else if (goo != null && goo.CastTo(out System.Drawing.Bitmap bitmap) && bitmap != null)
            {
                key = bitmap;
                image = new GLSLViewModel.SamplerUniformData(name, bitmap);
            }

            if (key != null && item.Textures.TryGetValue(name, out object existing) && Equals(existing, key))
                return;
            item.Textures.Remove(name);
            var pixels = image?.GetBitmap();
            if (pixels == null)
            {
                item.Draw.RemoveValue(name);
                AddProblem($"Could not get an image for '{name}'");
                return;
            }
            if (item.Draw.SetTexture(name, pixels))
                item.Textures[name] = key;
            if (dispose)
                pixels.Dispose();
        }

        // The last value is repeated when the list is too short
        float[] ToFloats(string name, ShaderValueType type, List<IGH_Goo> goo, int count, int components)
        {
            if (goo.Count > 1 && goo.Count < count)
                AddProblem($"'{name}' has {goo.Count} values, but {count} are needed. The last one is repeated");
            var rc = new float[count * components];
            for (int i = 0; i < count; i++)
            {
                var value = goo[Math.Min(i, goo.Count - 1)];
                if (!GooConverter.ToFloats(value, rc, i * components, components))
                    AddProblem($"Could not convert {value?.TypeName ?? "null"} to {type.ToString().ToLowerInvariant()} for '{name}'");
            }
            return rc;
        }

        int[] ToInts(string name, ShaderValueType type, List<IGH_Goo> goo, int count, int components)
        {
            if (components == 1)
            {
                // Floats can not hold every int
                var ints = new int[count];
                bool allInts = goo.Count >= count || goo.Count == 1;
                for (int i = 0; i < count && allInts; i++)
                    allInts = GooConverter.TryGetInt(goo[Math.Min(i, goo.Count - 1)], out ints[i]);
                if (allInts)
                    return ints;
            }
            return Array.ConvertAll(ToFloats(name, type, goo, count, components), f => (int)f);
        }

        static bool TryGetComponents(ShaderValueType type, out bool isFloat, out int components)
        {
            isFloat = false;
            components = 0;
            if (type >= ShaderValueType.Float && type <= ShaderValueType.Float4)
            {
                isFloat = true;
                components = type - ShaderValueType.Float + 1;
            }
            else if (type >= ShaderValueType.Int && type <= ShaderValueType.Int4)
                components = type - ShaderValueType.Int + 1;
            else if (type >= ShaderValueType.UInt && type <= ShaderValueType.UInt4)
                components = type - ShaderValueType.UInt + 1;
            else if (type == ShaderValueType.Bool)
                components = 1;
            else if (type == ShaderValueType.Float3x3 || type == ShaderValueType.Float4x4)
            {
                isFloat = true;
                components = type == ShaderValueType.Float3x3 ? 9 : 16;
            }
            return components > 0;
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
