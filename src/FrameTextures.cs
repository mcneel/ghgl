using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Display;

namespace ghgl
{
    /// <summary>
    /// Copies of the frame that Slang shaders read. These are _colorBuffer, _depthBuffer and the
    /// outputs of other components. Only the ones that a shader in the frame uses are captured.
    /// PerFrameCache does the same for GLSL shaders.
    /// </summary>
    static class FrameTextures
    {
        public const string InitialColor = "_colorBuffer";
        public const string InitialDepth = "_depthBuffer";

        // The textures are kept between frames so the memory is reused
        static readonly Dictionary<string, ShaderFrameTexture> _textures = new Dictionary<string, ShaderFrameTexture>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> _needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> _captured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string _lastError;

        /// <summary>Value of the Color or Depth output of a component</summary>
        public static string OutputId(Guid component, bool color) => $"{component}:{(color ? "color" : "depth")}";

        /// <summary>
        /// Get the component if a value is the Color or Depth output of one, and not the path of an image
        /// </summary>
        public static bool IsComponentOutput(string value, out Guid component)
        {
            component = Guid.Empty;
            return value != null && (value.EndsWith(":color") || value.EndsWith(":depth")) &&
                Guid.TryParse(value.Substring(0, value.Length - 6), out component);
        }

        /// <summary>Call before anything is drawn</summary>
        /// <param name="display"></param>
        /// <param name="needed">InitialColor, InitialDepth and component outputs that shaders in this frame use</param>
        public static void BeginFrame(DisplayPipeline display, IEnumerable<string> needed)
        {
            _captured.Clear();
            _needed.Clear();
            _needed.UnionWith(needed);
            foreach (string unused in _textures.Keys.Where(id => !_needed.Contains(id)).ToList())
            {
                _textures[unused].Dispose();
                _textures.Remove(unused);
            }

            Capture(display, InitialColor, ShaderFrameContent.Color);
            Capture(display, InitialDepth, ShaderFrameContent.Depth);
        }

        /// <summary>Call after a component is drawn</summary>
        public static void CaptureOutputs(DisplayPipeline display, Guid component)
        {
            if (_needed.Count == 0)
                return;
            Capture(display, OutputId(component, true), ShaderFrameContent.Color);
            Capture(display, OutputId(component, false), ShaderFrameContent.Depth);
        }

        /// <returns>null if it was not captured in this frame, for example because the component is hidden</returns>
        public static ShaderFrameTexture Find(string id)
        {
            return _captured.Contains(id) ? _textures[id] : null;
        }

        static void Capture(DisplayPipeline display, string id, ShaderFrameContent content)
        {
            if (!_needed.Contains(id))
                return;
            if (!_textures.TryGetValue(id, out ShaderFrameTexture texture))
                _textures[id] = texture = new ShaderFrameTexture();
            if (texture.Capture(display, content, out string error))
                _captured.Add(id);
            else if (error != _lastError)
            {
                _lastError = error; // once, not every frame
                Rhino.RhinoApp.WriteLine($"ghgl: {error}");
            }
        }
    }
}
