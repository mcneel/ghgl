using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace ghgl
{
    /// <summary>
    /// Sets the variables of a Slang shader to the data for the inputs of a component. Drawing and
    /// compute functions have this in common.
    /// </summary>
    abstract class ShaderInputs
    {
        readonly int _index;
        readonly List<string> _problems = new List<string>();
        /// <summary>Names of Texture2D variables, and the copy of the frame that each one reads</summary>
        protected readonly Dictionary<string, string> _frameTextures = new Dictionary<string, string>();
        /// <summary>Names of StructuredBuffer, Texture2D and Texture3D variables, and the result of a GL Compute component that each one reads</summary>
        protected readonly Dictionary<string, string> _computeResults = new Dictionary<string, string>();
        protected Dictionary<string, List<IGH_Goo>> _inputs = new Dictionary<string, List<IGH_Goo>>();
        protected string _folder;
        /// <summary>Names of Rhino::Mesh variables and what they are set to. These are kept because it takes time to make them</summary>
        readonly Dictionary<string, MeshInput> _gpuMeshes = new Dictionary<string, MeshInput>();

        /// <summary>Names of Rhino::NeighborGrid variables and where their points come from</summary>
        readonly Dictionary<string, GridInput> _grids = new Dictionary<string, GridInput>();
        double _neighborRadius;
        /// <summary>false when a Rhino::NeighborGrid can not be made, and the shader can not be used</summary>
        protected bool _hasGrids = true;

        /// <summary>Input with the radius to find neighbors in, for every Rhino::NeighborGrid</summary>
        public const string NeighborRadiusName = "_neighborRadius";
        /// <summary>
        /// Start of the name of a Rhino::NeighborGrid with what a compute function wrote in the
        /// previous step. For example _neighbors_position for a RWStructuredBuffer named position. For a
        /// StructuredBuffer it has the points in that.
        /// </summary>
        public const string NeighborsPrefix = "_neighbors_";

        class GridInput : IDisposable
        {
            public readonly GpuNeighborGrid Grid = new GpuNeighborGrid();
            public readonly ShaderBuffer Points = new ShaderBuffer(); // for a list of points
            public int PointCount; // in Points
            public bool IsOutput; // made from the results of the previous step
            public string ResultId; // for the results of a GL Compute component. See ComputeOutput
            public DisplayTechnology Technology = DisplayTechnology.None; // that it was built for, or None when it has to be built
            public long Version; // of the results that it was built from

            public void Dispose()
            {
                Grid.Dispose();
                Points.Dispose();
            }
        }

        class MeshInput
        {
            public readonly GpuMesh Mesh = new GpuMesh();
            public List<object> Source = new List<object>(); // what the mesh was made from
        }

        /// <param name="index">iteration of the component</param>
        protected ShaderInputs(int index)
        {
            _index = index;
        }

        /// <summary>Problems with the data that the user should know about</summary>
        public IReadOnlyList<string> Problems => _problems;

        public IEnumerable<string> FrameTextureIds => _frameTextures.Values;

        public IEnumerable<string> ComputeResultIds => _computeResults.Values;

        /// <summary>Call before UpdateParameter is called for every variable again</summary>
        protected void ClearResults()
        {
            _problems.Clear();
            _frameTextures.Clear();
            _computeResults.Clear();
        }

        /// <summary>Set the variables that read a copy of the frame. These are different in every frame</summary>
        protected void SetFrameTextures(ShaderValues values)
        {
            foreach (var frameTexture in _frameTextures)
            {
                var texture = FrameTextures.Find(frameTexture.Value);
                if (texture != null)
                    values.SetTexture(frameTexture.Key, texture);
                else
                    values.RemoveValue(frameTexture.Key); // reads as 0
            }
        }

        /// <summary>Input with the most results, vertices or instances, when a count comes from a GL Compute component</summary>
        public const string MaximumCountName = "_maximumCount";

        public static bool IsReadTexture(ShaderParameter parameter)
        {
            return parameter.ValueType == ShaderValueType.Texture2D || parameter.ValueType == ShaderValueType.Texture3D;
        }

        static string DescribeResults(IDisposable results)
        {
            return results is ShaderTexture texture ? (texture.Depth > 0 ? "RWTexture3D" : "RWTexture2D") : "RWStructuredBuffer";
        }

        /// <returns>id of the output that is connected to an input for a count, or null when that is a number. See ComputeOutput</returns>
        protected string FindCountOutput(string name)
        {
            return HasInput(name) && ComputeOutput.IsOutput(_inputs[name][0], out string id) ? id : null;
        }

        /// <summary>Get the buffer with a count. The count is the first element, and is only known by the GPU</summary>
        /// <param name="name">name of the input</param>
        /// <param name="id">what FindCountOutput returned</param>
        /// <param name="error">null when there are no results, because their component reports why</param>
        /// <returns>null if there is no count</returns>
        protected static ShaderBuffer FindCountBuffer(string name, string id, out string error)
        {
            error = null;
            var results = ComputeOutput.FindResults(id);
            if (results == null)
                return null;
            if (results is ShaderBuffer buffer && ComputeOutput.FindIteration(id).HasIntegers(ComputeOutput.FindName(id)))
                return buffer;
            error = $"{name} needs a number or a RWStructuredBuffer<uint> of a GL Compute component";
            return null;
        }

        /// <summary>
        /// The most that a count from the GPU can be. This is _maximumCount, or the longest result of
        /// another component that the shader reads
        /// </summary>
        /// <returns>0 if that is not known</returns>
        protected int FindMaximumCount(IReadOnlyList<ShaderParameter> parameters)
        {
            if (TryGetCount(MaximumCountName, out int count))
                return count;
            foreach (var parameter in parameters)
            {
                if (parameter.ValueType == ShaderValueType.StructuredBuffer && FindCountOutput(parameter.Name) != null)
                    count = Math.Max(count, FindOutputLength(parameter.Name));
            }
            return count;
        }

        /// <returns>number of results that fit in the output that is connected to an input</returns>
        int FindOutputLength(string name)
        {
            string id = FindCountOutput(name);
            return ComputeOutput.FindIteration(id)?.FindElementCount(ComputeOutput.FindName(id)) ?? 0;
        }

        /// <summary>
        /// Set the variables that read the results of GL Compute components. This has to be done
        /// every time, because the results can move to another buffer or texture.
        /// </summary>
        /// <param name="values"></param>
        /// <param name="parameters">variables of the shader</param>
        /// <param name="error">null when there are no results, because their component reports why</param>
        /// <returns>false if the shader can not be used</returns>
        protected bool SetComputeResults(ShaderValues values, IReadOnlyList<ShaderParameter> parameters, out string error)
        {
            error = null;
            foreach (var parameter in parameters)
            {
                if (!_computeResults.TryGetValue(parameter.Name, out string id))
                    continue;
                var results = ComputeOutput.FindResults(id);
                if (results == null)
                    return false;
                // A GL Wrangle component can also start with these results and then write to its own copy
                string type = parameter.ValueType == ShaderValueType.RWStructuredBuffer ? "StructuredBuffer" : parameter.ValueType.ToString();
                string written = DescribeResults(results);
                if (written != "RW" + type)
                {
                    error = $"'{parameter.Name}' is a {type}, but the GL Compute component writes a {written}. Declare it as a {written.Substring(2)}";
                    return false;
                }
                if (results is ShaderTexture texture)
                {
                    values.SetTexture(parameter.Name, texture);
                    continue;
                }
                var buffer = (ShaderBuffer)results;
                if (buffer.ElementSize != parameter.BufferElementSize)
                {
                    error = $"The elements of buffer '{parameter.Name}' have {parameter.BufferElementSize} bytes, but the GL Compute component writes elements with {buffer.ElementSize} bytes. Declare both with the same type";
                    return false;
                }
                values.SetBuffer(parameter.Name, buffer);
            }
            return true;
        }

        // A struct is not in the list of parameters, only its members are. RhinoCommon does not have
        // the name of the type, so these find the structs in the modules from Rhino. Buffers are not
        // in these, because compute functions only have the ones that they use
        static readonly string[] _meshMembers = { "m_vertexCount", "m_triangleCount" };
        static readonly string[] _gridMembers = { "m_cellSize", "m_cellMask" };

        static List<string> FindStructs(IReadOnlyList<ShaderParameter> parameters, string[] members)
        {
            var names = new HashSet<string>(parameters.Select(p => p.Name));
            string end = "." + members[0];
            return names.Where(n => n.EndsWith(end, StringComparison.Ordinal))
                .Select(n => n.Substring(0, n.Length - end.Length))
                .Where(n => members.All(m => names.Contains($"{n}.{m}"))).ToList();
        }

        /// <returns>name of the struct that a parameter is a member of, or null</returns>
        static string FindStruct(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot > 0 ? name.Substring(0, dot) : null;
        }

        /// <summary>
        /// Get the meshes for the Rhino::Mesh variables of a shader. Call this before UpdateParameter,
        /// and SetMeshes after it.
        /// </summary>
        protected void UpdateMeshes(IReadOnlyList<ShaderParameter> parameters)
        {
            var names = FindStructs(parameters, _meshMembers);
            foreach (string unused in _gpuMeshes.Keys.Except(names).ToList())
            {
                _gpuMeshes[unused].Mesh.Dispose();
                _gpuMeshes.Remove(unused);
            }
            foreach (string name in names)
            {
                if (!_gpuMeshes.TryGetValue(name, out MeshInput input))
                    _gpuMeshes[name] = input = new MeshInput();
                var goo = HasInput(name) ? _inputs[name].FindAll(g => g != null) : new List<IGH_Goo>();
                if (goo.Count == 0)
                    AddProblem($"There is no mesh for '{name}'");

                var source = goo.ConvertAll(GetSource);
                bool isSame = input.Mesh.TriangleCount > 0 && source.Count == input.Source.Count;
                for (int i = 0; i < source.Count && isSame; i++)
                    isSame = ReferenceEquals(source[i], input.Source[i]);
                if (isSame)
                    continue;

                // Shaders do not find anything on an empty mesh
                var mesh = JoinMeshes(name, goo);
                input.Source = source;
                if (!input.Mesh.SetMesh(mesh) && goo.Count > 0)
                    AddProblem($"The mesh for '{name}' does not have any faces");
            }

        }

        /// <summary>
        /// Get the points for the Rhino::NeighborGrid variables of a shader. Call this before
        /// UpdateParameter. SetGrids makes the grids. _hasGrids is false if that is not possible.
        /// </summary>
        protected void UpdateGrids(IReadOnlyList<ShaderParameter> parameters)
        {
            _hasGrids = true;
            var names = FindStructs(parameters, _gridMembers);
            foreach (string unused in _grids.Keys.Except(names).ToList())
            {
                _grids[unused].Dispose();
                _grids.Remove(unused);
            }
            if (names.Count == 0)
                return;

            var radius = new float[1];
            bool hasRadius = HasInput(NeighborRadiusName) && GooConverter.ToFloats(_inputs[NeighborRadiusName][0], radius, 0, 1);
            _neighborRadius = radius[0];
            if (!hasRadius || !(_neighborRadius > 0))
            {
                AddProblem($"Add an input named {NeighborRadiusName} with a number that is more than 0. Neighbors are found up to that distance");
                _hasGrids = false;
            }

            foreach (string name in names)
            {
                if (!_grids.TryGetValue(name, out GridInput grid))
                    _grids[name] = grid = new GridInput();
                grid.Technology = DisplayTechnology.None;
                grid.ResultId = null;
                grid.PointCount = 0;
                grid.IsOutput = false;

                string inputName = name;
                string output = name.StartsWith(NeighborsPrefix, StringComparison.Ordinal) ? name.Substring(NeighborsPrefix.Length) : null;
                if (output != null && parameters.Any(p => p.Name == output && p.ValueType == ShaderValueType.StructuredBuffer))
                    inputName = output; // the points are only read
                else if (output != null)
                {
                    grid.IsOutput = true;
                    if (!parameters.Any(p => p.Name == output && p.ValueType == ShaderValueType.RWStructuredBuffer &&
                        (p.BufferElementType == ShaderValueType.Float3 || p.BufferElementType == ShaderValueType.Float4)))
                    {
                        AddProblem($"'{name}' needs a RWStructuredBuffer named '{output}' with float3 or float4 elements");
                        _hasGrids = false;
                    }
                    continue;
                }

                if (!HasInput(inputName))
                {
                    AddProblem($"There are no points for '{inputName}'"); // nothing is found then
                    continue;
                }
                var goo = _inputs[inputName];
                if (ComputeOutput.IsOutput(goo[0], out string id))
                {
                    grid.ResultId = id;
                    _computeResults[name] = id; // so the component runs before this
                    continue;
                }
                var values = ToFloats(name, ShaderValueType.Float3, goo, goo.Count, 3);
                var points = new Point3f[goo.Count];
                for (int i = 0; i < points.Length; i++)
                    points[i] = new Point3f(values[i * 3], values[i * 3 + 1], values[i * 3 + 2]);
                if (grid.Points.SetData(points))
                    grid.PointCount = points.Length;
            }
        }

        /// <summary>
        /// Make the grids for Rhino::NeighborGrid variables that are out of date, and set the variables.
        /// </summary>
        /// <param name="values">what to set them for</param>
        /// <param name="display">null to run during a solution, without a view</param>
        /// <param name="technology"></param>
        /// <param name="findOutput">
        /// Get the newest results by name, or null when there are none. This can be null
        /// for shaders that do not write results.
        /// </param>
        /// <param name="names">the variables to do this for, or null for all of them</param>
        /// <param name="error">null when there are no results, because their component reports why</param>
        /// <returns>false if the shader can not be used</returns>
        protected bool SetGrids(ShaderValues values, DisplayPipeline display, DisplayTechnology technology, Func<string, ShaderBuffer> findOutput, ICollection<string> names, out string error)
        {
            error = null;
            foreach (var item in _grids)
            {
                if (names != null && !names.Contains(item.Key))
                    continue;
                var grid = item.Value;
                var points = grid.Points;
                int count = grid.PointCount;
                long version = 0;
                bool isOutput = grid.IsOutput;
                if (isOutput)
                {
                    points = findOutput?.Invoke(item.Key.Substring(NeighborsPrefix.Length));
                    count = points?.ElementCount ?? 0;
                    points = points ?? grid.Points;
                }
                else if (grid.ResultId != null)
                {
                    var results = ComputeOutput.FindResults(grid.ResultId);
                    if (results == null)
                        return false;
                    points = results as ShaderBuffer;
                    if (points == null)
                    {
                        error = $"'{item.Key}' needs points, but the GL Compute component writes a {DescribeResults(results)}";
                        return false;
                    }
                    count = points.ElementCount;
                    version = ComputeOutput.FindIteration(grid.ResultId).Version;
                }

                // Building is a lot of work, so do not do it for every viewport
                if (isOutput || grid.Technology != technology || grid.Version != version)
                {
                    grid.Technology = DisplayTechnology.None;
                    bool success = display != null ?
                        grid.Grid.Build(display, points, _neighborRadius, count, out error) :
                        grid.Grid.Build(technology, points, _neighborRadius, count, out error);
                    if (!success)
                    {
                        error = $"Could not find neighbors for '{item.Key}'. {error}";
                        return false;
                    }
                    grid.Technology = technology;
                    grid.Version = version;
                }
                values.SetNeighborGrid(item.Key, grid.Grid);
            }
            return true;
        }

        /// <returns>names of the Rhino::NeighborGrid variables that a function uses</returns>
        protected IEnumerable<string> FindGrids(ShaderProgram function)
        {
            return function.Parameters.Where(p => p.ValueType == ShaderValueType.StructuredBuffer).Select(p => FindStruct(p.Name))
                .Where(n => n != null && _grids.ContainsKey(n)).Distinct();
        }

        /// <summary>Set the Rhino::Mesh variables of a shader</summary>
        protected void SetMeshes(ShaderValues values)
        {
            foreach (var input in _gpuMeshes)
                values.SetGpuMesh(input.Key, input.Value.Mesh);
        }

        protected void DisposeMeshesAndGrids()
        {
            foreach (var grid in _grids.Values)
                grid.Dispose();
            _grids.Clear();
            foreach (var input in _gpuMeshes.Values)
                input.Mesh.Dispose();
            _gpuMeshes.Clear();
        }

        // Something that is the same object as long as the geometry does not change
        static object GetSource(IGH_Goo goo)
        {
            switch (goo)
            {
                case GH_Mesh mesh: return mesh.Value;
                case GH_Brep brep: return brep.Value;
                case GH_Surface surface: return surface.Value;
                case GH_SubD subd: return subd.Value;
            }
            return goo;
        }

        Mesh JoinMeshes(string name, List<IGH_Goo> goo)
        {
            var meshes = new List<Mesh>();
            foreach (var item in goo)
            {
                var converted = item as GH_Mesh;
                if (converted == null)
                {
                    // The same way that a mesh parameter does it
                    converted = new GH_Mesh();
                    if (!converted.CastFrom(item))
                        converted = null;
                }
                if (converted?.Value != null)
                    meshes.Add(converted.Value);
                else
                    AddProblem($"Could not convert {item.TypeName} to a mesh for '{name}'");
            }
            if (meshes.Count == 1)
                return meshes[0];
            var rc = new Mesh();
            rc.Append(meshes);
            return rc;
        }

        protected bool HasInput(string name) => _inputs.TryGetValue(name, out var goo) && goo.Count > 0;

        protected void AddProblem(string problem)
        {
            if (!_problems.Contains(problem)) // every mesh has the same ones
                _problems.Add(problem);
        }

        protected bool TryGetCount(string name, out int count)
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

        /// <summary>Set the value of a variable that is not an input of the vertex function</summary>
        /// <param name="values">what to set it for</param>
        /// <param name="textures">images that were already set for values</param>
        /// <param name="parameter"></param>
        /// <param name="itemIndex">index of the mesh</param>
        /// <returns>false if the shader can not be used</returns>
        protected bool UpdateParameter(ShaderValues values, Dictionary<string, object> textures, ShaderParameter parameter, int itemIndex)
        {
            string name = parameter.Name;
            if (parameter.ValueType == ShaderValueType.Sampler)
                return true; // Rhino sets these
            string structName = FindStruct(name);
            if (structName != null && _gpuMeshes.ContainsKey(structName))
                return true; // SetMeshes does
            if (structName != null && _grids.ContainsKey(structName))
                return true; // SetGrids does

            if (!HasInput(name))
            {
                values.RemoveValue(name);
                textures.Remove(name);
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
                    if (ComputeOutput.IsOutput(goo[0], out string textureId))
                    {
                        textures.Remove(name);
                        _computeResults[name] = textureId;
                        return true;
                    }
                    SetTexture(values, textures, name, goo[0]);
                    return true;
                case ShaderValueType.Texture3D:
                    if (ComputeOutput.IsOutput(goo[0], out string volumeId))
                        _computeResults[name] = volumeId;
                    else
                    {
                        values.RemoveValue(name); // reads as 0
                        AddProblem($"'{name}' is a Texture3D, which has to come from the RWTexture3D of a GL Compute component");
                    }
                    return true;
                case ShaderValueType.StructuredBuffer:
                    if (ComputeOutput.IsOutput(goo[0], out string id))
                    {
                        _computeResults[name] = id;
                        return true;
                    }
                    return SetElements(values, name, CreateElements(parameter, goo, goo.Count));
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
                values.SetUniformArray(name, components, ToFloats(name, parameter.ValueType, goo, count, components));
            else
                values.SetUniformArray(name, components, ToInts(name, parameter.ValueType, goo, count, components));
            return true;
        }

        /// <summary>
        /// Get an array that has the same layout as the elements of a buffer
        /// </summary>
        /// <param name="parameter"></param>
        /// <param name="goo"></param>
        /// <param name="count">number of elements. The last value is repeated when there are not enough</param>
        /// <returns>null if the elements have a type that can not be set</returns>
        protected Array CreateElements(ShaderParameter parameter, List<IGH_Goo> goo, int count)
        {
            string name = parameter.Name;
            var type = parameter.BufferElementType;
            if (!TryGetComponents(type, out bool isFloat, out int components) || components > 4)
            {
                AddProblem($"The elements of buffer '{name}' need to be float, int, uint or vectors of them");
                return null;
            }
            if (isFloat)
            {
                var f = ToFloats(name, type, goo, count, components);
                switch (components)
                {
                    case 1: return f;
                    case 2: return Group(f, 2, i => new Point2f(f[i], f[i + 1]));
                    case 3: return Group(f, 3, i => new Point3f(f[i], f[i + 1], f[i + 2]));
                    default: return Group(f, 4, i => new Vec4(f[i], f[i + 1], f[i + 2], f[i + 3]));
                }
            }
            var n = ToInts(name, type, goo, count, components);
            switch (components)
            {
                case 1: return n;
                case 2: return Group(n, 2, i => new Int2 { X = n[i], Y = n[i + 1] });
                case 3: return Group(n, 3, i => new Int3 { X = n[i], Y = n[i + 1], Z = n[i + 2] });
                default: return Group(n, 4, i => new Int4 { X = n[i], Y = n[i + 1], Z = n[i + 2], W = n[i + 3] });
            }
        }

        /// <summary>Copy an array from CreateElements to a variable of a shader</summary>
        protected static bool SetElements(ShaderValues values, string name, Array elements)
        {
            switch (elements)
            {
                case float[] e: return values.SetBuffer(name, e);
                case Point2f[] e: return values.SetBuffer(name, e);
                case Point3f[] e: return values.SetBuffer(name, e);
                case Vec4[] e: return values.SetBuffer(name, e);
                case int[] e: return values.SetBuffer(name, e);
                case Int2[] e: return values.SetBuffer(name, e);
                case Int3[] e: return values.SetBuffer(name, e);
                case Int4[] e: return values.SetBuffer(name, e);
            }
            return false;
        }

        /// <summary>Copy an array from CreateElements to a buffer</summary>
        protected static bool SetElements(ShaderBuffer buffer, Array elements)
        {
            switch (elements)
            {
                case float[] e: return buffer.SetData(e);
                case Point2f[] e: return buffer.SetData(e);
                case Point3f[] e: return buffer.SetData(e);
                case Vec4[] e: return buffer.SetData(e);
                case int[] e: return buffer.SetData(e);
                case Int2[] e: return buffer.SetData(e);
                case Int3[] e: return buffer.SetData(e);
                case Int4[] e: return buffer.SetData(e);
            }
            return false;
        }

        /// <summary>true if two arrays from CreateElements have the same values</summary>
        protected static bool SameElements(Array a, Array b)
        {
            if (a == null || b == null)
                return a == b;
            if (a.Length != b.Length || a.GetType() != b.GetType())
                return false;
            switch (a)
            {
                case float[] e: return SameBytes(e, b);
                case Point2f[] e: return SameBytes(e, b);
                case Point3f[] e: return SameBytes(e, b);
                case Vec4[] e: return SameBytes(e, b);
                case int[] e: return SameBytes(e, b);
                case Int2[] e: return SameBytes(e, b);
                case Int3[] e: return SameBytes(e, b);
                case Int4[] e: return SameBytes(e, b);
            }
            return false;
        }

        // This is a lot faster than comparing every element
        static bool SameBytes<T>(T[] a, Array b) where T : unmanaged
        {
            return MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(((T[])b).AsSpan()));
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

        /// <param name="name"></param>
        /// <param name="goo">path, URL or Bitmap</param>
        /// <param name="key">something that is different when the image is different</param>
        /// <param name="dispose">true if the bitmap has to be disposed</param>
        /// <returns>null if goo is not an image</returns>
        protected GLSLViewModel.SamplerUniformData FindImage(string name, IGH_Goo goo, out object key, out bool dispose)
        {
            key = null;
            dispose = false;
            if (goo != null && goo.CastTo(out string path) && !string.IsNullOrWhiteSpace(path))
            {
                bool isUrl = path.StartsWith("http:/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("https:/", StringComparison.OrdinalIgnoreCase);
                if (!isUrl && !System.IO.File.Exists(path) && _folder != null)
                    path = System.IO.Path.Combine(_folder, System.IO.Path.GetFileName(path));
                key = System.IO.File.Exists(path) ? $"{path}|{System.IO.File.GetLastWriteTimeUtc(path).Ticks}" : path;
                dispose = true;
                return new GLSLViewModel.SamplerUniformData(name, path);
            }
            if (goo != null && goo.CastTo(out System.Drawing.Bitmap bitmap) && bitmap != null)
            {
                key = bitmap;
                return new GLSLViewModel.SamplerUniformData(name, bitmap);
            }
            return null;
        }

        void SetTexture(ShaderValues values, Dictionary<string, object> textures, string name, IGH_Goo goo)
        {
            if (goo != null && goo.CastTo(out string id) && FrameTextures.IsComponentOutput(id, out _))
            {
                textures.Remove(name);
                _frameTextures[name] = id;
                return;
            }

            var image = FindImage(name, goo, out object key, out bool dispose);
            if (key != null && textures.TryGetValue(name, out object existing) && Equals(existing, key))
                return;
            textures.Remove(name);
            var pixels = image?.GetBitmap();
            if (pixels == null)
            {
                values.RemoveValue(name);
                AddProblem($"Could not get an image for '{name}'");
                return;
            }
            if (values.SetTexture(name, pixels))
                textures[name] = key;
            if (dispose)
                pixels.Dispose();
        }

        // The last value is repeated when the list is too short
        protected float[] ToFloats(string name, ShaderValueType type, List<IGH_Goo> goo, int count, int components)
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

        protected int[] ToInts(string name, ShaderValueType type, List<IGH_Goo> goo, int count, int components)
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

        protected static bool TryGetComponents(ShaderValueType type, out bool isFloat, out int components)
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
}
