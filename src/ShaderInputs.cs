using System;
using System.Collections.Generic;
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
        /// <summary>Names of StructuredBuffer variables, and the result of a GL Compute component that each one reads</summary>
        protected readonly Dictionary<string, string> _computeBuffers = new Dictionary<string, string>();
        protected Dictionary<string, List<IGH_Goo>> _inputs = new Dictionary<string, List<IGH_Goo>>();
        protected string _folder;

        /// <param name="index">iteration of the component</param>
        protected ShaderInputs(int index)
        {
            _index = index;
        }

        /// <summary>Problems with the data that the user should know about</summary>
        public IReadOnlyList<string> Problems => _problems;

        public IEnumerable<string> FrameTextureIds => _frameTextures.Values;

        public IEnumerable<string> ComputeBufferIds => _computeBuffers.Values;

        /// <summary>Call before UpdateParameter is called for every variable again</summary>
        protected void ClearResults()
        {
            _problems.Clear();
            _frameTextures.Clear();
            _computeBuffers.Clear();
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

        /// <summary>
        /// Set the variables that read the results of GL Compute components. This has to be done
        /// every time, because the results can move to another buffer.
        /// </summary>
        /// <param name="values"></param>
        /// <param name="program"></param>
        /// <param name="error">null when there are no results, because their component reports why</param>
        /// <returns>false if the shader can not be used</returns>
        protected bool SetComputeBuffers(ShaderValues values, ShaderProgram program, out string error)
        {
            error = null;
            foreach (var parameter in program.Parameters)
            {
                if (!_computeBuffers.TryGetValue(parameter.Name, out string id))
                    continue;
                var buffer = ComputeOutput.FindBuffer(id);
                if (buffer == null)
                    return false;
                if (buffer.ElementSize != parameter.BufferElementSize)
                {
                    error = $"The elements of buffer '{parameter.Name}' have {parameter.BufferElementSize} bytes, but the GL Compute component writes elements with {buffer.ElementSize} bytes. Declare both with the same type";
                    return false;
                }
                values.SetBuffer(parameter.Name, buffer);
            }
            return true;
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
                    SetTexture(values, textures, name, goo[0]);
                    return true;
                case ShaderValueType.StructuredBuffer:
                    if (ComputeOutput.IsOutput(goo[0], out string id))
                    {
                        _computeBuffers[name] = id;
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

        void SetTexture(ShaderValues values, Dictionary<string, object> textures, string name, IGH_Goo goo)
        {
            // Something that is different when the image is different
            object key = null;
            GLSLViewModel.SamplerUniformData image = null;
            bool dispose = false;
            if (goo != null && goo.CastTo(out string path) && !string.IsNullOrWhiteSpace(path))
            {
                if (FrameTextures.IsComponentOutput(path, out _))
                {
                    textures.Remove(name);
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
