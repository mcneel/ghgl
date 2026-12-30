using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Display;

namespace ghgl
{
    /// <summary>
    /// Uniforms and vertex inputs with names that do not need a component input. Rhino sets most
    /// of them. The ones with a GetValue function are set by ghgl every time a shader is drawn.
    /// </summary>
    class SlangBuiltIn
    {
        const int MaxLights = 4;
        static readonly List<SlangBuiltIn> _uniforms = new List<SlangBuiltIn>();

        SlangBuiltIn(string name, ShaderValueType valueType, int arrayCount, string description, Func<DisplayPipeline, Array> getValue)
        {
            Name = name;
            ValueType = valueType;
            ArrayCount = arrayCount;
            Description = description;
            GetValue = getValue;
        }

        public string Name { get; }
        public ShaderValueType ValueType { get; }
        public int ArrayCount { get; }
        public string Description { get; }

        /// <summary>float[] or int[] with the value, or null when Rhino provides it</summary>
        public Func<DisplayPipeline, Array> GetValue { get; }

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
            new SlangBuiltIn("_meshVertex", ShaderValueType.Float3, 0, "mesh vertex location", null),
            new SlangBuiltIn("_meshNormal", ShaderValueType.Float3, 0, "mesh normal", null),
            new SlangBuiltIn("_meshTextureCoordinate", ShaderValueType.Float2, 0, "mesh texture coordinate", null),
            new SlangBuiltIn("_meshVertexColor", ShaderValueType.Float4, 0, "mesh vertex color", null),
        };

        /// <summary>Only for compute functions. ComputeIteration sets these</summary>
        public static IReadOnlyList<SlangBuiltIn> ComputeUniforms { get; } = new[]
        {
            new SlangBuiltIn(ComputeIteration.CountName, ShaderValueType.Int, 0, "number of results. Can also be int2 or int3 when the _count input has more than one number", null),
            new SlangBuiltIn(ComputeIteration.StepName, ShaderValueType.Int, 0, "number of times that this ran since the start. 0 is the first time", null),
        };

        public static SlangBuiltIn FindComputeUniform(string name)
        {
            return ComputeUniforms.FirstOrDefault(b => b.Name == name);
        }

        public static SlangBuiltIn FindUniform(string name)
        {
            return _uniforms.Find(b => b.Name == name);
        }

        /// <summary>
        /// Set the value of a uniform if ghgl provides it and it is declared with the right type
        /// </summary>
        public static void Set(ShaderValues shader, ShaderParameter parameter, DisplayPipeline display)
        {
            var builtIn = FindUniform(parameter.Name);
            if (builtIn?.GetValue == null || !builtIn.IsDeclaredAs(parameter))
                return;

            Array values = builtIn.GetValue(display);
            int componentCount = values.Length / Math.Max(1, builtIn.ArrayCount);
            if (values is float[] floats)
                shader.SetUniformArray(parameter.Name, componentCount, floats);
            else
                shader.SetUniformArray(parameter.Name, componentCount, (int[])values);
        }

        public bool IsDeclaredAs(ShaderParameter parameter)
        {
            return parameter.ValueType == ValueType && parameter.ArrayCount == ArrayCount;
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

        static readonly MacMouse _macMouse;

        static SlangBuiltIn()
        {
            if (Rhino.Runtime.HostUtils.RunningOnOSX)
                _macMouse = new MacMouse { Enabled = true };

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

            // Provided by ghgl. See FrameTextures for the first two
            Register(FrameTextures.InitialColor, ShaderValueType.Texture2D, "the colors in the viewport before any shader components are drawn. (0,0) is the upper left, the same as SV_Position");
            Register(FrameTextures.InitialDepth, ShaderValueType.Texture2D, "the depth in the viewport before any shader components are drawn, in the red channel. 0 is near and 1 is far. (0,0) is the upper left, the same as SV_Position");
            Register("_frameSize", ShaderValueType.Float2, "width and height of overall rendered frame in pixels", display =>
            {
                var size = display.FrameSize;
                return new float[] { size.Width, size.Height };
            });
            Register("_mousePosition", ShaderValueType.Float2, "current mouse position in pixels. Origin is upper left, the same as SV_Position",
                display => _macMouse != null ? _macMouse.Position(display) : ToClient(display, System.Windows.Forms.Control.MousePosition));
            Register("_mouseDownPosition", ShaderValueType.Float2, "mouse position when a button was pressed, in pixels. Origin is upper left, the same as SV_Position", display =>
            {
                if (_macMouse != null)
                    return _macMouse.DownPosition(display);
                // stored in screen coordinates so a mouse down in one viewport makes sense in others
                var unset = new System.Drawing.Point(-1, -1);
                if (System.Windows.Forms.Control.MouseButtons == System.Windows.Forms.MouseButtons.None)
                    BuiltIn.MouseDownPosition = unset;
                if (BuiltIn.MouseDownPosition == unset)
                    BuiltIn.MouseDownPosition = System.Windows.Forms.Control.MousePosition;
                return ToClient(display, BuiltIn.MouseDownPosition);
            });
            Register("_mouseState", ShaderValueType.Int3, "1 for each of the left, middle and right mouse buttons that is down", display =>
            {
                var buttons = System.Windows.Forms.Control.MouseButtons;
                return new[]
                {
                    buttons == System.Windows.Forms.MouseButtons.Left ? 1 : 0,
                    buttons == System.Windows.Forms.MouseButtons.Middle ? 1 : 0,
                    buttons == System.Windows.Forms.MouseButtons.Right ? 1 : 0
                };
            });
            Register("_date", ShaderValueType.Float4, "year, month, day, time in seconds", display =>
            {
                var date = DateTime.Now;
                return new float[] { date.Year, date.Month, date.Day, (float)date.TimeOfDay.TotalSeconds };
            });
            Register("_timeDelta", ShaderValueType.Float, "seconds since the last time this view was drawn",
                display => new[] { FrameTimes.SecondsSinceLastFrame(display) });
            Register("_lightCount", ShaderValueType.Int, "number of lights in the scene",
                display => new[] { Math.Min(display.GetLights().Length, MaxLights) });
            Register("_lightPosition", ShaderValueType.Float3, "array of four light positions",
                display => LightVectors(display, light => new Rhino.Geometry.Vector3d(light.Location)), MaxLights);
            Register("_lightDirection", ShaderValueType.Float3, "array of four light direction vectors",
                display => LightVectors(display, light => light.Direction), MaxLights);
            Register("_lightInCameraSpace", ShaderValueType.Int, "array of four values that are 1 for lights in camera space", display =>
            {
                var lights = display.GetLights();
                var values = new int[MaxLights];
                for (int i = 0; i < lights.Length && i < MaxLights; i++)
                    values[i] = lights[i].CoordinateSystem == Rhino.DocObjects.CoordinateSystem.Camera ? 1 : 0;
                return values;
            }, MaxLights);

            _uniforms.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }

        static void Register(string name, ShaderValueType valueType, string description, Func<DisplayPipeline, Array> getValue = null, int arrayCount = 0)
        {
            _uniforms.Add(new SlangBuiltIn(name, valueType, arrayCount, description, getValue));
        }

        static float[] LightVectors(DisplayPipeline display, Func<Rhino.Geometry.Light, Rhino.Geometry.Vector3d> getVector)
        {
            var lights = display.GetLights();
            var values = new float[3 * MaxLights];
            for (int i = 0; i < lights.Length && i < MaxLights; i++)
            {
                var vector = getVector(lights[i]);
                values[i * 3] = (float)vector.X;
                values[i * 3 + 1] = (float)vector.Y;
                values[i * 3 + 2] = (float)vector.Z;
            }
            return values;
        }

        static float[] ToClient(DisplayPipeline display, System.Drawing.Point screenPoint)
        {
            // there is no view when drawing to an image
            var view = display.Viewport.ParentView;
            if (view == null)
                return new float[] { -1, -1 };
            var point = view.ScreenToClient(screenPoint);
            return new float[] { point.X, point.Y };
        }

        /// <summary>
        /// Mouse positions on Mac. Screen coordinates are in points there and can not be reliably
        /// converted to the pixels of a view. The points that Rhino gives to mouse callbacks are
        /// already pixels with the origin at the upper left of the view.
        /// </summary>
        class MacMouse : Rhino.UI.MouseCallback
        {
            uint _view;
            System.Drawing.Point _point;
            uint _downView;
            System.Drawing.Point _downPoint;

            protected override void OnMouseMove(Rhino.UI.MouseCallbackEventArgs e) => SetPosition(e);

            protected override void OnMouseDown(Rhino.UI.MouseCallbackEventArgs e)
            {
                SetPosition(e);
                _downView = _view;
                _downPoint = _point;
            }

            void SetPosition(Rhino.UI.MouseCallbackEventArgs e)
            {
                _view = e.View?.RuntimeSerialNumber ?? 0;
                _point = e.ViewportPoint;
            }

            public float[] Position(DisplayPipeline display) => InView(display, _view, _point);

            // The same as on Windows, this is the current position when no button is down
            public float[] DownPosition(DisplayPipeline display)
            {
                bool isDown = System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None;
                return isDown ? InView(display, _downView, _downPoint) : Position(display);
            }

            static float[] InView(DisplayPipeline display, uint viewSerialNumber, System.Drawing.Point point)
            {
                var view = display.Viewport.ParentView;
                if (view == null || view.RuntimeSerialNumber != viewSerialNumber)
                    return new float[] { -1, -1 };
                return new float[] { point.X, point.Y };
            }
        }

        /// <summary>
        /// Times that views were drawn. The value has to be the same for everything in a frame, so
        /// it only changes when BeginFrame is called.
        /// </summary>
        public static class FrameTimes
        {
            static readonly Dictionary<uint, DateTime> _drawTimes = new Dictionary<uint, DateTime>();
            static float _seconds;

            public static void BeginFrame(DisplayPipeline display)
            {
                _seconds = 0;
                var view = display.Viewport.ParentView;
                if (view == null)
                    return;
                var now = DateTime.Now;
                if (_drawTimes.TryGetValue(view.RuntimeSerialNumber, out DateTime previous))
                    _seconds = (float)(now - previous).TotalSeconds;
                _drawTimes[view.RuntimeSerialNumber] = now;
            }

            public static float SecondsSinceLastFrame(DisplayPipeline display) => _seconds;
        }
    }
}
