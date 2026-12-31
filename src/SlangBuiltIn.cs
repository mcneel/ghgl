using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Display;

namespace ghgl
{
    /// <summary>
    /// Uniforms and vertex inputs with names that do not need a component input. Rhino sets them,
    /// except for the copies of the frame and the ones for compute functions.
    /// </summary>
    class SlangBuiltIn
    {
        // Shaders can use any size for the arrays. This is what the editor inserts
        const int LightArraySize = 4;
        static readonly List<SlangBuiltIn> _uniforms = new List<SlangBuiltIn>();

        SlangBuiltIn(string name, ShaderValueType valueType, int arrayCount, string description)
        {
            Name = name;
            ValueType = valueType;
            ArrayCount = arrayCount;
            Description = description;
        }

        public string Name { get; }
        public ShaderValueType ValueType { get; }
        public int ArrayCount { get; }
        public string Description { get; }

        /// <summary>For example "float3 _lightDirection[4]"</summary>
        public string Declaration
        {
            get
            {
                string type = ValueType == ShaderValueType.Texture2D ? "Texture2D" : ValueType.ToString().ToLowerInvariant();
                string rc = $"{type} {Name}";
                return ArrayCount > 0 ? $"{rc}[{ArrayCount}]" : rc;
            }
        }

        /// <summary>For example "uniform float _time". Textures are not declared with uniform</summary>
        public string UniformDeclaration => ValueType == ShaderValueType.Texture2D ? Declaration : $"uniform {Declaration}";

        public static IReadOnlyList<SlangBuiltIn> Uniforms => _uniforms;

        public static IReadOnlyList<SlangBuiltIn> VertexInputs { get; } = new[]
        {
            new SlangBuiltIn("_meshVertex", ShaderValueType.Float3, 0, "mesh vertex location"),
            new SlangBuiltIn("_meshNormal", ShaderValueType.Float3, 0, "mesh normal"),
            new SlangBuiltIn("_meshTextureCoordinate", ShaderValueType.Float2, 0, "mesh texture coordinate"),
            new SlangBuiltIn("_meshVertexColor", ShaderValueType.Float4, 0, "mesh vertex color"),
        };

        /// <summary>Only for compute functions. ComputeIteration sets these</summary>
        public static IReadOnlyList<SlangBuiltIn> ComputeUniforms { get; } = new[]
        {
            new SlangBuiltIn(ComputeIteration.CountName, ShaderValueType.Int, 0, "number of results. Can also be int2 or int3 when the _count input has more than one number"),
            new SlangBuiltIn(ShaderInputs.MaximumCountName, ShaderValueType.Int, 0, "number of results that fit when the _maximumCount input is used"),
            new SlangBuiltIn(ComputeIteration.TextureSizeName, ShaderValueType.Int2, 0, "width and height of the textures that are written, in pixels. Can also be int3, with the depth of 3D textures"),
            new SlangBuiltIn(ComputeIteration.StepName, ShaderValueType.Int, 0, "number of times that this ran since the start. 0 is the first time"),
            new SlangBuiltIn(ComputeIteration.RepeatName, ShaderValueType.Int, 0, "number of times that this function already ran in this step, for code with several functions and an input named _repeat_ followed by the name of the function"),
        };

        /// <summary>For the function of a GL Wrangle component. Other uniforms that Rhino sets also work there</summary>
        public static IEnumerable<SlangBuiltIn> WrangleParameters { get; } = new[]
        {
            new SlangBuiltIn(WrangleSource.IndexName, ShaderValueType.Int, 0, "index of the value that the function runs for"),
            new SlangBuiltIn(ComputeIteration.CountName, ShaderValueType.Int, 0, "number of values that the function runs for"),
            new SlangBuiltIn(ComputeIteration.StepName, ShaderValueType.Int, 0, "number of times that this ran since the start. 0 is the first time"),
            new SlangBuiltIn(ShaderInputs.NeighborRadiusName, ShaderValueType.Float, 0, "distance to find neighbors in"),
            new SlangBuiltIn("_time", ShaderValueType.Float, 0, "seconds since the shader was compiled"),
            new SlangBuiltIn("_timeDelta", ShaderValueType.Float, 0, "seconds since the last time that this ran"),
        };

        public static SlangBuiltIn FindComputeUniform(string name)
        {
            return ComputeUniforms.FirstOrDefault(b => b.Name == name);
        }

        public static SlangBuiltIn FindUniform(string name)
        {
            return _uniforms.Find(b => b.Name == name);
        }

        public bool IsDeclaredAs(ShaderParameter parameter)
        {
            return parameter.ValueType == ValueType && (parameter.ArrayCount > 0) == (ArrayCount > 0);
        }

        /// <summary>true if the viewport has to be redrawn all the time to show changes to this uniform</summary>
        public static bool IsAnimated(string name)
        {
            switch (name)
            {
                case "_time":
                case "_timeDelta":
                case "_date":
                case "_mousePosition":
                case "_mouseDownPosition":
                case "_mouseState":
                    return true;
            }
            return false;
        }

        static SlangBuiltIn()
        {
            // Provided by Rhino. See Rhino.Display.ShaderProgram
            Register("_worldToClip", ShaderValueType.Float4x4, "transformation from world to clipping coordinates");
            Register("_worldToCamera", ShaderValueType.Float4x4, "transformation from world to camera coordinates");
            Register("_worldToCameraNormal", ShaderValueType.Float3x3, "transformation to apply to normals for world to camera");
            Register("_worldToScreen", ShaderValueType.Float4x4, "transformation from world to screen coordinates. Screen origin is upper left");
            Register("_cameraToClip", ShaderValueType.Float4x4, "transformation from camera to clipping coordinates");
            Register("_viewportSize", ShaderValueType.Float2, "width and height of viewport in pixels");
            Register("_cameraLocation", ShaderValueType.Float3, "world location of camera");
            Register("_cameraDirection", ShaderValueType.Float3, "world direction of camera");
            Register("_cameraNear", ShaderValueType.Float, "near clip plane distance in camera coordinates");
            Register("_cameraFar", ShaderValueType.Float, "far clip plane distance in camera coordinates");
            Register("_parallelViewport", ShaderValueType.Int, "1 if viewport has a parallel projection. 0 if perspective");
            Register("_time", ShaderValueType.Float, "seconds since the shader was compiled");

            Register("_frameSize", ShaderValueType.Float2, "width and height of overall rendered frame in pixels");
            Register("_mousePosition", ShaderValueType.Float2, "current mouse position in pixels. Origin is upper left, the same as SV_Position");
            Register("_mouseDownPosition", ShaderValueType.Float2, "mouse position when a button was pressed, in pixels. Origin is upper left, the same as SV_Position");
            Register("_mouseState", ShaderValueType.Int3, "1 for each of the left, middle and right mouse buttons that is down");
            Register("_date", ShaderValueType.Float4, "year, month, day, time in seconds");
            Register("_timeDelta", ShaderValueType.Float, "seconds since the last time this view was drawn");
            Register("_lightCount", ShaderValueType.Int, "number of lights in the following arrays. Import Rhino.Lighting to use them without declaring these");
            Register("_lightType", ShaderValueType.Int, "0 for a directional light, 1 point, 2 spot, 3 linear, 4 rectangular", LightArraySize);
            Register("_lightPosition", ShaderValueType.Float3, "light positions", LightArraySize);
            Register("_lightDirection", ShaderValueType.Float3, "directions that the lights shine in", LightArraySize);
            Register("_lightColor", ShaderValueType.Float3, "light colors multiplied by their intensity", LightArraySize);
            Register("_lightInCameraSpace", ShaderValueType.Int, "1 for lights in camera space", LightArraySize);

            // Provided by ghgl. See FrameTextures
            Register(FrameTextures.InitialColor, ShaderValueType.Texture2D, "the colors in the viewport before any shader components are drawn. (0,0) is the upper left, the same as SV_Position");
            Register(FrameTextures.InitialDepth, ShaderValueType.Texture2D, "the depth in the viewport before any shader components are drawn, in the red channel. 0 is near and 1 is far. (0,0) is the upper left, the same as SV_Position");

            _uniforms.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }

        static void Register(string name, ShaderValueType valueType, string description, int arrayCount = 0)
        {
            _uniforms.Add(new SlangBuiltIn(name, valueType, arrayCount, description));
        }
    }
}
