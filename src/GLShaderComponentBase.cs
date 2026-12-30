using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GH_IO.Serialization;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace ghgl
{
    /// <summary>
    /// Base class for GL Shader components. Most of the heavy lifting is done in this class
    /// and the subclasses just specialize a little bit
    /// </summary>
    public abstract class GLShaderComponentBase : GH_Component, IGH_VariableParameterComponent
    {
        internal GLSLViewModel _model = new GLSLViewModel();

        static uint _viewSerialNumber;
        static IntPtr _hglrc;
        static bool _initializeCallbackSet;
        static IdleRedraw _idleRedraw;
        int _majorVersion = 0;
        int _minorVersion = 2;

        protected GLShaderComponentBase(string name, string nickname, string description)
          : base(name, nickname, description, "Display", "Preview")
        {
            if (!_initializeCallbackSet)
            {
                // set up callback to perform one time OpenGL initialization during the
                // next draw function
                _initializeCallbackSet = true;
                GlslifyPackage.Initialize();
                DisplayPipeline.DrawForeground += DisplayPipeline_DrawForeground;
                var doc = Rhino.RhinoDoc.ActiveDoc;
                doc?.Views.Redraw();
            }
            _model.PropertyChanged += ModelPropertyChanged;
        }

        public static void RedrawViewportControl()
        {
            if (Grasshopper.Instances.ActiveCanvas != null)
            {
                var ctrls = Grasshopper.Instances.ActiveCanvas.Controls;
                if (ctrls != null)
                {
                    for (int i = 0; i < ctrls.Count; i++)
                        ctrls[i].Refresh();
                }

            }
        }

        public static bool AnimationTimerEnabled
        {
            get
            {
                return _idleRedraw != null;
            }
            set
            {
                if( value )
                {
                    if (_idleRedraw == null)
                    {
                        _idleRedraw = new IdleRedraw();
                        Rhino.RhinoApp.Idle += _idleRedraw.PerformRedraw;
                    }
                }
                else
                {
                    if(_idleRedraw!=null)
                    {
                        Rhino.RhinoApp.Idle -= _idleRedraw.PerformRedraw;
                        _idleRedraw = null;
                    }
                }
            }
        }

        private static void RhinoApp_Idle(object sender, EventArgs e)
        {
            throw new NotImplementedException();
        }

        private void ModelPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case "DrawMode":
                case "glLineWidth":
                case "glPointSize":
                case "DepthTestingEnabled":
                case "DepthWritingEnabled":
                    ExpirePreview(true);
                    break;
            }
        }

        // One time setup function to get the OpenGL functions initialized for use
        private void DisplayPipeline_DrawForeground(object sender, DrawEventArgs e)
        {
            // Slang shaders do not need this, and it can only be done when Rhino uses OpenGL
            if (e.Display.Technology != DisplayTechnology.OpenGL)
                return;
            DisplayPipeline.DrawForeground -= DisplayPipeline_DrawForeground;
            if (!OpenGL.Initialized)
                OpenGL.Initialize();

            _hglrc = OpenGL.wglGetCurrentContext();
            var view = e.Display.Viewport.ParentView;
            if (view == null)
                view = e.RhinoDoc.Views.ActiveView;
            _viewSerialNumber = view.RuntimeSerialNumber;
        }

        public override Guid ComponentGuid => GetType().GUID;
        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Color", "C", "Color Buffer", GH_ParamAccess.item);
            pManager.AddTextParameter("Depth", "D", "Depth Buffer", GH_ParamAccess.item);
        }

        public override bool Write(GH_IWriter writer)
        {
            bool rc = base.Write(writer);
            if (rc)
            {
                writer.SetVersion("GLShader", _majorVersion, _minorVersion, 0);
                rc = _model.Write(writer);
                writer.SetInt32("PreviewSortOrder", PreviewSortOrder);
            }
            return rc;
        }

        public override bool Read(GH_IReader reader)
        {
            bool rc = base.Read(reader) &&
              _model.Read(reader);
            if( rc )
            {
                int order = PreviewSortOrder;
                if (reader.TryGetInt32("PreviewSortOrder", ref order))
                    PreviewSortOrder = order;
            }
            var version = reader.GetVersion("GLShader");
            _majorVersion = version.major;
            _minorVersion = version.minor;
            return rc;
        }

        public static bool ActivateGlContext()
        {
            if (!OpenGL.IsAvailable)
                return false;

            // just assume GL context is active for now
            if (Rhino.Runtime.HostUtils.RunningOnOSX)
                return true;

            if (OpenGL.wglGetCurrentContext() != IntPtr.Zero)
                return true;

            if (IntPtr.Zero == _hglrc)
                return false;

            RhinoView view = RhinoView.FromRuntimeSerialNumber(_viewSerialNumber);
            if (null == view)
            {
                _hglrc = IntPtr.Zero;
                _viewSerialNumber = 0;
                return false;
            }
            var hwnd = view.Handle;
            var hdc = OpenGL.GetDC(hwnd);
            OpenGL.wglMakeCurrent(hdc, _hglrc);
            return true;
        }

        internal string VersionErrorMessage
        {
            get
            {
                return "This version of GhGL is for Rhino 7 or above and will not work in Rhino 6.\nEither run TestPackageManager and choose to use GhGL version 0.6.4 or use Rhino 7";
            }
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            SolveInstanceHelper(DA, 0);
        }

        // Suggests using Slang. This is only a warning when the component is not drawn
        void AddGlslMessage(bool isDrawn, DisplayTechnology technology)
        {
            string message = isDrawn ?
                "This component uses GLSL, which is only drawn when Rhino uses OpenGL. " :
                $"This component is not drawn, because it uses GLSL and Rhino is using {technology} instead of OpenGL. ";
            message += UnsupportedStages().Count == 0 ?
                "Right click on it and use Convert to Slang to draw it with every display technology" :
                "It has a kind of shader that Slang shaders can not have, so it needs to be rewritten to work with other display technologies. The README has an example";
            AddRuntimeMessage(isDrawn ? GH_RuntimeMessageLevel.Remark : GH_RuntimeMessageLevel.Warning, message);
        }

        // Reasons that the GLSL code can not be converted to Slang
        List<string> UnsupportedStages()
        {
            var rc = new List<string>();
            if (!string.IsNullOrWhiteSpace(_model.GeometryShaderCode))
                rc.Add("Slang shaders can not have a geometry shader, because Metal does not have them. The README shows how to draw the same thing with a StructuredBuffer");
            if (!string.IsNullOrWhiteSpace(_model.TessellationControlCode) || !string.IsNullOrWhiteSpace(_model.TessellationEvalualtionCode))
                rc.Add("Slang shaders can not have a tessellation shader");
            if (!string.IsNullOrWhiteSpace(_model.TransformFeedbackShaderCode))
                rc.Add("Slang shaders can not have a transform feedback shader");
            return rc;
        }

        protected void SolveInstanceHelper(IGH_DataAccess data, int startIndex)
        {
            if (Rhino.RhinoApp.ExeVersion == 6)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, VersionErrorMessage);
            }

            if (!_conduitEnabled)
            {
                Rhino.Display.DisplayPipeline.PostDrawObjects += PostDrawObjects;
                _conduitEnabled = true;
            }

            if (_model.Language == ShaderLanguage.Slang)
            {
                SolveSlang(data, startIndex);
                return;
            }

            var technology = SlangShader.ViewportTechnology;
            bool isDrawn = technology == DisplayTechnology.None || technology == DisplayTechnology.OpenGL;
            if (data.Iteration == 0)
                AddGlslMessage(isDrawn, technology);
            if (!isDrawn)
                return;

            if (!ActivateGlContext())
                return;

            if (!OpenGL.IsAvailable)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Unable to access required OpenGL features");

            if ( _majorVersion>0 || _minorVersion>1 )
            {
                data.SetData(0, $"{InstanceGuid}:color");
                data.SetData(1, $"{InstanceGuid}:depth");
            }

            if (data.Iteration == 0)
            {
                if (!_model.CompileProgram())
                {
                    foreach (var err in _model.AllCompileErrors())
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err.ToString());
                    }
                }

                _model.ClearData();
            }
            var uniformsAndAttributes = _model.GetUniformsAndAttributes(data.Iteration);

            for (int i = startIndex; i < Params.Input.Count; i++)
            {
                List<IGH_Goo> destinationList = null;
                if (Params.Input[i].Access == GH_ParamAccess.item)
                {
                    IGH_Goo destination = null;
                    data.GetData(i, ref destination);
                    destinationList = new List<IGH_Goo>(new[] { destination });
                }
                else
                {
                    destinationList = new List<IGH_Goo>();
                    data.GetDataList(i, destinationList);
                }

                string varname = Params.Input[i].NickName;
                if (varname.Contains("["))
                    varname = varname.Substring(0, varname.IndexOf('['));
                string datatype;
                int arrayLength;
                if (_model.TryGetUniformType(varname, out datatype, out arrayLength))
                {
                    switch (datatype)
                    {
                        case "int":
                            {
                                int[] values = new int[destinationList.Count];
                                for (int j = 0; j < values.Length; j++)
                                {
                                    IGH_Goo destination = destinationList[j];
                                    int value;
                                    if (!destination.CastTo(out value))
                                    {
                                        double dvalue;
                                        if (destination.CastTo(out dvalue))
                                            value = (int)dvalue;
                                        else
                                        {
                                            bool bvalue;
                                            if (destination.CastTo(out bvalue))
                                                value = bvalue ? 1 : 0;
                                        }
                                    }
                                    values[j] = value;
                                }

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "float":
                            {
                                float[] values = new float[destinationList.Count];
                                for (int j = 0; j < values.Length; j++)
                                {
                                    IGH_Goo destination = destinationList[j];
                                    double value;
                                    destination.CastTo(out value);
                                    if (!destination.CastTo(out value))
                                    {
                                        int ival;
                                        if (destination.CastTo(out ival))
                                            value = ival;
                                    }
                                    values[j] = (float)value;
                                }

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "vec3":
                            {
                                Point3f[] values = GooListToPoint3fArray(destinationList);

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                if ( values != null )
                                    uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "vec4":
                            {
                                Vec4[] values = new Vec4[destinationList.Count];
                                for (int j = 0; j < values.Length; j++)
                                {
                                    IGH_Goo destination = destinationList[j];
                                    if (destination.TypeName == "Colour")
                                    {
                                        System.Drawing.Color color;
                                        if (destination.CastTo(out color))
                                        {
                                            values[j] = new Vec4(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f, color.A / 255.0f);
                                        }
                                    }
                                }

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "mat4":
                            {
                                Mat4[] values = new Mat4[destinationList.Count];
                                for (int j = 0; j < values.Length; j++)
                                {
                                    IGH_Goo destination = destinationList[j];
                                    Transform xform;
                                    if (destination.CastTo(out xform))
                                    {
                                        values[j] = new Mat4(xform);
                                    }
                                }

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "bool":
                            {
                                int[] values = new int[destinationList.Count];
                                for (int j = 0; j < values.Length; j++)
                                {
                                    IGH_Goo destination = destinationList[j];
                                    bool value;
                                    if (!destination.CastTo(out value))
                                    {
                                        int ivalue;
                                        if (destination.CastTo(out ivalue))
                                            value = ivalue != 0;
                                    }
                                    values[j] = value ? 1 : 0;
                                }

                                // hack for iterations
                                if (arrayLength == 0 && data.Iteration < destinationList.Count)
                                    values[0] = values[data.Iteration];

                                uniformsAndAttributes.AddUniform(varname, values, arrayLength);
                                break;
                            }
                        case "sampler2D":
                            {
                                IGH_Goo destination = destinationList[0];
                                //Try casting to a string first. This will be interpreted as a path to an image file
                                string path;
                                if (destination.CastTo(out path))
                                {
                                    bool isComponentInput = false;
                                    // see if path refers to a component's output parameter
                                    if(path.EndsWith(":color") || path.EndsWith(":depth"))
                                    {
                                        string id = path.Substring(0, path.IndexOf(":"));
                                        isComponentInput = Guid.TryParse(id, out Guid compId);
                                    }

                                    if (!isComponentInput)
                                    {
                                        bool isUrl = path.StartsWith("http:/", StringComparison.InvariantCultureIgnoreCase) ||
                                            path.StartsWith("https:/", StringComparison.InvariantCultureIgnoreCase);
                                        if (!isUrl && !System.IO.File.Exists(path))
                                        {
                                            var ghdoc = OnPingDocument();
                                            if (ghdoc != null)
                                            {
                                                string workingDirectory = System.IO.Path.GetDirectoryName(ghdoc.FilePath);
                                                path = System.IO.Path.GetFileName(path);
                                                path = System.IO.Path.Combine(workingDirectory, path);
                                            }
                                        }
                                    }

                                    uniformsAndAttributes.AddSampler2DUniform(varname, path);
                                }
                                else
                                {
                                    System.Drawing.Bitmap bmp;
                                    if( destination.CastTo(out bmp) )
                                    {
                                        uniformsAndAttributes.AddSampler2DUniform(varname, bmp);
                                    }
                                }

                                break;
                            }
                    }
                    continue;
                }

                int location;
                if (_model.TryGetAttributeType(varname, out datatype, out location))
                {
                    if (datatype == "int" || datatype == "float")
                    {
                        List<IGH_Goo> goo = new List<IGH_Goo>();
                        if(data.GetDataList(i, goo))
                        {
                            int[] ints = datatype == "int" ? new int[goo.Count] : null;
                            float[] floats = ints == null ? new float[goo.Count] : null;
                            for (int index = 0; index < goo.Count; index++)
                            {
                                double dValue;
                                int iValue;
                                string sValue;
                                if (goo[index].CastTo(out dValue))
                                {
                                    if (ints != null)
                                        ints[index] = (int)dValue;
                                    if (floats != null)
                                        floats[index] = (float)dValue;
                                }
                                else if (goo[index].CastTo(out iValue))
                                {
                                    if (ints != null)
                                        ints[index] = iValue;
                                    if (floats != null)
                                        floats[index] = (float)iValue;
                                }
                                else if (goo[index].CastTo(out sValue))
                                {
                                    if (double.TryParse(sValue, out dValue))
                                    {
                                        if (ints != null)
                                            ints[index] = (int)dValue;
                                        if (floats != null)
                                            floats[index] = (float)dValue;
                                    }
                                }
                            }
                            if (ints != null && ints.Length > 0)
                                uniformsAndAttributes.AddAttribute(varname, location, ints);
                            if (floats != null && floats.Length > 0)
                                uniformsAndAttributes.AddAttribute(varname, location, floats);
                        }
                        if (goo.Count < 1 && datatype == "int")
                        {
                            List<int> int_destination = new List<int>();
                            if (data.GetDataList(i, int_destination) && int_destination.Count > 0)
                            {
                                int[] ints = int_destination.ToArray();
                                if (ints != null && ints.Length > 0)
                                    uniformsAndAttributes.AddAttribute(varname, location, ints);
                            }

                        }
                    }
                    if ( datatype == "vec2" )
                    {
                        //vec2 -> point2d
                        Point2f[] vec2_array = GooListToPoint2fArray(destinationList);
                        if (vec2_array != null)
                            uniformsAndAttributes.AddAttribute(varname, location, vec2_array);
                    }
                    if (datatype == "vec3")
                    {
                        //vec3 -> point3d
                        Point3f[] vec3_array = GooListToPoint3fArray(destinationList);
                        if( vec3_array!=null )
                            uniformsAndAttributes.AddAttribute(varname, location, vec3_array);
                    }
                    if (datatype == "vec4")
                    {
                        List<System.Drawing.Color> destination = new List<System.Drawing.Color>();
                        if (data.GetDataList(i, destination))
                        {
                            Vec4[] vec4_array = new Vec4[destination.Count];
                            for (int index = 0; index < destination.Count; index++)
                            {
                                Color4f color = new Color4f(destination[index]);
                                vec4_array[index] = new Vec4(color.R, color.G, color.B, color.A);
                            }
                            uniformsAndAttributes.AddAttribute(varname, location, vec4_array);
                        }
                    }
                    if (datatype == "mat4")
                    {
                        List<Transform> destination = new List<Transform>();
                        if (data.GetDataList(i, destination))
                        {
                            Mat4[] mat4_array = new Mat4[destination.Count];
                            for (int index = 0; index < destination.Count; index++)
                            {
                                mat4_array[index] = new Mat4(destination[index]);
                            }
                            uniformsAndAttributes.AddAttribute(varname, location, mat4_array);
                        }
                    }

                    continue;
                }

                // If we get here, we don't have a reference to this input in our code yet.
                // See if the input is an upstream texture since we know how to handle those
                if (destinationList.Count>0 && destinationList[0].CastTo(out string upstreamSampler))
                {
                    // see if path refers to a component's output parameter
                    if (upstreamSampler.EndsWith(":color") || upstreamSampler.EndsWith(":depth"))
                    {
                        string id = upstreamSampler.Substring(0, upstreamSampler.IndexOf(":"));
                        bool isComponentInput = Guid.TryParse(id, out Guid compId);
                        if (isComponentInput)
                            uniformsAndAttributes.AddSampler2DUniform(varname, upstreamSampler);
                    }
                }


            }
        }

        /// <summary>
        /// Meshes to draw, or null if this component does not have an input for them
        /// </summary>
        protected virtual List<Mesh> GetMeshes(IGH_DataAccess data) => null;

        void SolveSlang(IGH_DataAccess data, int startIndex)
        {
            if (data.Iteration == 0)
            {
                _model.Slang.ClearInputs();
                if (!_model.CompileProgram())
                {
                    foreach (var err in _model.AllCompileErrors())
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err.ToString());
                }
            }

            if (Params.Output.Count > 1)
            {
                data.SetData(0, FrameTextures.OutputId(InstanceGuid, true));
                data.SetData(1, FrameTextures.OutputId(InstanceGuid, false));
            }

            var inputs = GetInputs(this, data, startIndex);
            foreach (string problem in _model.Slang.SetInputs(data.Iteration, inputs, GetMeshes(data), _model.DrawMode, _model.VertexCount, GetFolder(this)))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, problem);
        }

        /// <summary>Get the data for one iteration of a component by the name of each input</summary>
        internal static Dictionary<string, List<IGH_Goo>> GetInputs(GH_Component component, IGH_DataAccess data, int startIndex)
        {
            var parameters = component.Params.Input;
            var inputs = new Dictionary<string, List<IGH_Goo>>();
            for (int i = startIndex; i < parameters.Count; i++)
            {
                var goo = new List<IGH_Goo>();
                if (parameters[i].Access == GH_ParamAccess.item)
                {
                    IGH_Goo item = null;
                    if (data.GetData(i, ref item))
                        goo.Add(item);
                }
                else
                    data.GetDataList(i, goo);

                string name = parameters[i].NickName;
                int bracket = name.IndexOf('[');
                inputs[bracket < 0 ? name : name.Substring(0, bracket)] = goo;
            }
            return inputs;
        }

        /// <summary>Folder of the definition, or null if it was not saved</summary>
        internal static string GetFolder(GH_Component component)
        {
            string path = component.OnPingDocument()?.FilePath;
            return string.IsNullOrWhiteSpace(path) ? null : System.IO.Path.GetDirectoryName(path);
        }

        /// <summary>Box around all geometry that a component uses</summary>
        internal static BoundingBox GetInputBox(GH_Component component)
        {
            var box = BoundingBox.Empty;
            foreach (var param in component.Params.Input)
            {
                foreach (var goo in param.VolatileData.AllData(true))
                {
                    if (goo is IGH_GeometricGoo geometry)
                        box.Union(geometry.Boundingbox);
                    else if (ComputeOutput.IsOutput(goo, out string id))
                        box.Union(ComputeOutput.FindComponent(id)?.InputBox ?? BoundingBox.Empty);
                }
            }
            return box;
        }

        static Point2f[] GooListToPoint2fArray(List<IGH_Goo> list)
        {
            int count = list.Count;
            if (count < 1 || list[0] == null)
                return null;

            Point2d point;
            if (list[0].CastTo(out point))
            {
                Point2f[] vec2_array = new Point2f[count];
                for (int i = 0; i < count; i++)
                {
                    if (list[i].CastTo(out point))
                    {
                        float x = (float)point.X;
                        float y = (float)point.Y;
                        vec2_array[i] = new Point2f(x, y);
                    }
                }
                return vec2_array;
            }

            Vector2d vector;
            if (list[0].CastTo(out vector))
            {
                Point2f[] vec2_array = new Point2f[count];
                for (int i = 0; i < count; i++)
                {
                    if (list[i].CastTo(out vector))
                    {
                        float x = (float)vector.X;
                        float y = (float)vector.Y;
                        vec2_array[i] = new Point2f(x, y);
                    }
                }
                return vec2_array;
            }
            return null;
        }

        static Point3f[] GooListToPoint3fArray(List<IGH_Goo> list)
        {
            int count = list.Count;
            if (count < 1 || list[0]==null)
                return null;

            Point3d point;
            if( list[0].CastTo(out point) )
            {
                Point3f[] vec3_array = new Point3f[count];
                for( int i=0; i<count; i++ )
                {
                    if (list[i].CastTo(out point))
                    {
                        float x = (float)point.X;
                        float y = (float)point.Y;
                        float z = (float)point.Z;
                        vec3_array[i] = new Point3f(x, y, z);
                    }
                }
                return vec3_array;
            }

            Vector3d vector;
            if( list[0].CastTo(out vector) )
            {
                Point3f[] vec3_array = new Point3f[count];
                for (int i = 0; i < count; i++)
                {
                    if (list[i].CastTo(out vector))
                    {
                        float x = (float)vector.X;
                        float y = (float)vector.Y;
                        float z = (float)vector.Z;
                        vec3_array[i] = new Point3f(x, y, z);
                    }
                }
                return vec3_array;
            }
            return null;
        }

        protected void ReportErrors(string errorMessage)
        {
            if (string.IsNullOrWhiteSpace(errorMessage))
                return;
            foreach (var line in errorMessage.Split('\n'))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, line.Trim());
        }

        class GlShaderComponentAttributes : GH_ComponentAttributes
        {
            readonly GLShaderComponentBase _component;
            readonly Action _doubleClickAction;
            public GlShaderComponentAttributes(GLShaderComponentBase component, Action doubleClickAction)
              : base(component)
            {
                _component = component;
                _doubleClickAction = doubleClickAction;
            }

            public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
            {
                _doubleClickAction();
                return base.RespondToMouseDoubleClick(sender, e);
            }

            public override void SetupTooltip(PointF point, GH_TooltipDisplayEventArgs e)
            {
                // Allow the base class to set up the tooltip.
                // It will handle those cases where the mouse is over a state icon.
                base.SetupTooltip(point, e);

                try
                {
                    using (var colorBuffer = PerFrameCache.GetTextureImage(_component, true))
                    using (var depthBuffer = PerFrameCache.GetTextureImage(_component, false))
                    {
                        if( colorBuffer!=null && depthBuffer!=null )
                        {
                            var size = colorBuffer.Size;
                            size.Width /= 2;
                            var bmp = new System.Drawing.Bitmap(size.Width, size.Height);
                            using (var g = System.Drawing.Graphics.FromImage(bmp))
                            {
                                g.DrawImage(colorBuffer, Rectangle.FromLTRB(0, 0, size.Width, size.Height / 2));
                                g.DrawImage(depthBuffer, Rectangle.FromLTRB(0, size.Height / 2, size.Width, size.Height));
                            }
                            e.Description = "Output Color/Depth Buffers";
                            e.Diagram = bmp;
                            //e.Diagram = GH_IconTable.ResizeImage(colorBuffer, new Size(300, 200),
                            //System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic,
                            //System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        }
                    }
                }
                catch { /* no action required. */ }
            }
        }

        public override void CreateAttributes()
        {
            Attributes = new GlShaderComponentAttributes(this, OpenEditor);
        }

        void AppendLanguageHelper(System.Windows.Forms.ToolStripMenuItem parent, string name, ShaderLanguage language)
        {
            var tsi_sub = new System.Windows.Forms.ToolStripMenuItem(name, null, (s, e) => {
                if (_model.Language == language)
                    return;
                _model.Language = language;
                OnPingDocument()?.Modified();
                ExpireSolution(true);
            });
            tsi_sub.Checked = _model.Language == language;
            parent.DropDown.Items.Add(tsi_sub);
        }

        void ConvertToSlangCommand()
        {
            const string title = "Convert to Slang";
            // New components, and definitions from before Slang was supported, have the default code
            var unchanged = (GLShaderComponentBase)Activator.CreateInstance(GetType());
            if (!string.IsNullOrWhiteSpace(_model.SlangCode) && _model.SlangCode != unchanged._model.SlangCode)
            {
                var answer = Rhino.UI.Dialogs.ShowMessage("This component already has Slang code. Replace it with a conversion of the GLSL code?",
                    title, Rhino.UI.ShowMessageButton.YesNo, Rhino.UI.ShowMessageIcon.Question);
                if (answer != Rhino.UI.ShowMessageResult.Yes)
                    return;
            }

            var result = ConvertToSlang();
            if (result.Errors.Count > 0)
            {
                Rhino.UI.Dialogs.ShowMessage("This component can not be converted.\n\n" + string.Join("\n", result.Errors),
                    title, Rhino.UI.ShowMessageButton.OK, Rhino.UI.ShowMessageIcon.Warning);
            }
            else if (result.Warnings.Count > 0)
            {
                Rhino.UI.Dialogs.ShowMessage("The component was converted. Some things need to be looked at.\n\n" + string.Join("\n", result.Warnings),
                    title, Rhino.UI.ShowMessageButton.OK, Rhino.UI.ShowMessageIcon.Information);
            }
        }

        /// <summary>
        /// Translate the GLSL code and start using the result. Nothing is changed when there are errors.
        /// </summary>
        internal GlslToSlang.Result ConvertToSlang()
        {
            var result = new GlslToSlang.Result();
            result.Errors.AddRange(UnsupportedStages());
            if (result.Errors.Count > 0)
                return result;

            string vertexCode = ExpandGlslify(_model.VertexShaderCode, result);
            string fragmentCode = ExpandGlslify(_model.FragmentShaderCode, result);
            if (result.Errors.Count > 0)
                return result;

            bool hasInput(string name) => SlangBuiltIn.FindUniform(name) != null ||
                Params.Input.Exists(p => p.NickName == name && p.VolatileDataCount > 0);
            result = GlslToSlang.Convert(vertexCode, fragmentCode, hasInput);
            if (result.Errors.Count > 0)
                return result;

            // The C and D outputs can only be used by components with the same language
            var connected = Params.Input.SelectMany(p => p.Sources).Concat(Params.Output.SelectMany(p => p.Recipients));
            var components = connected.Select(p => p.Attributes?.GetTopLevel?.DocObject).OfType<GLShaderComponentBase>().Distinct();
            foreach (var component in components.Where(c => c != this && c._model.Language == ShaderLanguage.Glsl))
                result.Warnings.Add($"'{component.NickName}' is connected to this component and still uses GLSL. It also needs to be converted");

            RecordUndoEvent("Convert to Slang");
            _model.SlangCode = result.Code;
            _model.Language = ShaderLanguage.Slang;
            OnPingDocument()?.Modified();
            ExpireSolution(true); // shows errors if it does not compile
            return result;
        }

        static string ExpandGlslify(string code, GlslToSlang.Result result)
        {
            if (code == null || !code.Contains("#pragma glslify:"))
                return code;
            string expanded = GlslifyPackage.GlslifyCode(code);
            // anything else is a message from the server
            if (expanded.Contains("#pragma glslify:") || !expanded.Contains("main"))
                result.Errors.Add("This shader uses glslify packages, and the glslify server did not return the code for them");
            return expanded;
        }

        void AppendModeHelper(System.Windows.Forms.ToolStripMenuItem parent, string name, uint mode)
        {
            var tsi_sub = new System.Windows.Forms.ToolStripMenuItem(name, null, (s, e) => {
                _model.DrawMode = mode;
                RedrawViewportControl();
            });
            tsi_sub.Checked = (_model.DrawMode == mode);
            parent.DropDown.Items.Add(tsi_sub);
        }

        public override void AppendAdditionalMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            base.AppendAdditionalMenuItems(menu);

            var tsi = new System.Windows.Forms.ToolStripMenuItem("&Edit code...", null, (sender, e) => { OpenEditor(); });
            tsi.Font = new System.Drawing.Font(tsi.Font, System.Drawing.FontStyle.Bold);
            menu.Items.Add(tsi);

            tsi = new System.Windows.Forms.ToolStripMenuItem("Shading Language");
            // the editor is for one language
            tsi.Enabled = _activeEditor == null;
            AppendLanguageHelper(tsi, "Slang", ShaderLanguage.Slang);
            AppendLanguageHelper(tsi, "GLSL (OpenGL only)", ShaderLanguage.Glsl);
            menu.Items.Add(tsi);
            bool isSlang = _model.Language == ShaderLanguage.Slang;

            if (!isSlang)
            {
                tsi = new System.Windows.Forms.ToolStripMenuItem("Convert to Slang", null, (sender, e) => ConvertToSlangCommand());
                tsi.Enabled = _activeEditor == null;
                tsi.ToolTipText = "Translate the GLSL code of this component, so it can be drawn with every display technology. The GLSL code is kept";
                menu.Items.Add(tsi);
            }

            tsi = new System.Windows.Forms.ToolStripMenuItem("Sort Order");
            for(int i=1; i<=10; i++)
            {
                int order = i;
                var tsi_sub = new System.Windows.Forms.ToolStripMenuItem(i.ToString(), null, (s, e) => {
                    PreviewSortOrder = order;
                    SortComponents();
                    var doc = Rhino.RhinoDoc.ActiveDoc;
                    if (doc != null)
                        doc.Views.Redraw();
                });
                tsi_sub.Checked = (PreviewSortOrder == order);
                tsi.DropDown.Items.Add(tsi_sub);
            }
            menu.Items.Add(tsi);

            tsi = new System.Windows.Forms.ToolStripMenuItem("Draw Mode");
            bool isGenericGLComponent = this is GLShaderComponent;
            AppendModeHelper(tsi, "GL_POINTS", OpenGL.GL_POINTS);
            AppendModeHelper(tsi, "GL_LINES", OpenGL.GL_LINES);
            if (isGenericGLComponent)
            {
                AppendModeHelper(tsi, "GL_LINE_LOOP", OpenGL.GL_LINE_LOOP);
                AppendModeHelper(tsi, "GL_LINE_STRIP", OpenGL.GL_LINE_STRIP);
            }
            AppendModeHelper(tsi, "GL_TRIANGLES", OpenGL.GL_TRIANGLES);
            if (isGenericGLComponent)
            {
                AppendModeHelper(tsi, "GL_TRIANGLE_STRIP", OpenGL.GL_TRIANGLE_STRIP);
                AppendModeHelper(tsi, "GL_TRIANGLE_FAN", OpenGL.GL_TRIANGLE_FAN);
                // The following are deprecated in core profile. I don't think we should add support for them
                //AppendModeHelper(tsi, "GL_QUADS", OpenGL.GL_QUADS);
                //AppendModeHelper(tsi, "GL_QUAD_STRIP", OpenGL.GL_QUAD_STRIP);
                //AppendModeHelper(tsi, "GL_POLYGON", OpenGL.GL_POLYGON);
                if (!isSlang)
                {
                    // these are only useful with a geometry shader
                    AppendModeHelper(tsi, "GL_LINES_ADJACENCY", OpenGL.GL_LINES_ADJACENCY);
                    AppendModeHelper(tsi, "GL_LINE_STRIP_ADJACENCY", OpenGL.GL_LINE_STRIP_ADJACENCY);
                    AppendModeHelper(tsi, "GL_TRIANGLES_ADJACENCY", OpenGL.GL_TRIANGLES_ADJACENCY);
                    AppendModeHelper(tsi, "GL_TRIANGLE_STRIP_ADJACENCY", OpenGL.GL_TRIANGLE_STRIP_ADJACENCY);
                }
                // Not yet, this may require a completely different component
                //AppendModeHelper(tsi, "GL_PATCHES", OpenGL.GL_PATCHES);
            }
            menu.Items.Add(tsi);

            if (isSlang && isGenericGLComponent) // a mesh has its own vertex count
            {
                bool hasInput = Params.Input.Exists(p => p.NickName == SlangIteration.VertexCountName && p.VolatileDataCount > 0);
                tsi = new System.Windows.Forms.ToolStripMenuItem(hasInput ? "Vertex Count (set by input)" : "Vertex Count");
                tsi.Enabled = !hasInput;
                var automatic = new System.Windows.Forms.ToolStripMenuItem("Automatic", null, (s, e) => SetVertexCount(0));
                automatic.ToolTipText = "Use the length of the lists for the vertex inputs";
                automatic.Checked = _model.VertexCount == 0;
                tsi.DropDown.Items.Add(automatic);
                string count = _model.VertexCount > 0 ? _model.VertexCount.ToString() : "";
                Menu_AppendTextItem(tsi.DropDown, count, VertexCountKeyDown, VertexCountTextChanged, true, 200, true);
                menu.Items.Add(tsi);
            }

            tsi = new System.Windows.Forms.ToolStripMenuItem("glLineWidth");
            Menu_AppendTextItem(tsi.DropDown, $"{_model.glLineWidth:F2}", (s, e) => MenuKeyDown(s, e, true), Menu_SingleDoubleValueTextChanged, true, 200, true);
            menu.Items.Add(tsi);
            tsi = new System.Windows.Forms.ToolStripMenuItem("glPointSize");
            Menu_AppendTextItem(tsi.DropDown, $"{_model.glPointSize:F2}", (s, e) => MenuKeyDown(s, e, false), Menu_SingleDoubleValueTextChanged, true, 200, true);
            menu.Items.Add(tsi);

            tsi = new System.Windows.Forms.ToolStripMenuItem("Depth Testing", null, (sender, e) =>
            {
                _model.DepthTestingEnabled = !_model.DepthTestingEnabled;
            });
            tsi.Checked = _model.DepthTestingEnabled;
            menu.Items.Add(tsi);

            tsi = new System.Windows.Forms.ToolStripMenuItem("Depth Writing", null, (sender, e) =>
            {
                _model.DepthWritingEnabled = !_model.DepthWritingEnabled;
            });
            tsi.Checked = _model.DepthWritingEnabled;
            menu.Items.Add(tsi);

            if (!isSlang)
            {
                // WebGL needs GLSL
                tsi = new System.Windows.Forms.ToolStripMenuItem("Export...", null, (sender, e) => { Export(); });
                menu.Items.Add(tsi);
            }
        }

        void SetVertexCount(int count)
        {
            if (_model.VertexCount == count)
                return;
            _model.VertexCount = count;
            OnPingDocument()?.Modified();
            // warnings can be different
            ExpireSolution(true);
        }

        static bool TryParseVertexCount(string text, out int count)
        {
            return int.TryParse(text, out count) && count > 0;
        }

        void VertexCountTextChanged(GH_MenuTextBox sender, string text)
        {
            bool valid = text.Length == 0 || TryParseVertexCount(text, out _);
            sender.TextBoxItem.ForeColor = valid ? System.Drawing.SystemColors.WindowText : System.Drawing.Color.Red;
        }

        void VertexCountKeyDown(GH_MenuTextBox sender, System.Windows.Forms.KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case System.Windows.Forms.Keys.Enter:
                    e.Handled = true;
                    // nothing is the same as automatic
                    int count = 0;
                    if (sender.Text.Length > 0 && !TryParseVertexCount(sender.Text, out count))
                        break;
                    sender.CloseEntireMenuStructure();
                    SetVertexCount(count);
                    break;
                case System.Windows.Forms.Keys.Escape:
                    sender.CloseEntireMenuStructure();
                    break;
            }
        }

        void Menu_SingleDoubleValueTextChanged(GH_MenuTextBox sender, string text)
        {
            if ((text.Length == 0))
            {
                sender.TextBoxItem.ForeColor = System.Drawing.SystemColors.WindowText;
            }
            else
            {
                double d;
                if ((GH_Convert.ToDouble(text, out d, GH_Conversion.Secondary) && d > 0))
                    sender.TextBoxItem.ForeColor = System.Drawing.SystemColors.WindowText;
                else
                    sender.TextBoxItem.ForeColor = System.Drawing.Color.Red;
            }
        }

        void MenuKeyDown(GH_MenuTextBox sender, System.Windows.Forms.KeyEventArgs e, bool lineWidth)
        {
            switch (e.KeyCode)
            {
                case System.Windows.Forms.Keys.Enter:
                    string text = sender.Text;
                    e.Handled = true;
                    double val;
                    if ((GH_Convert.ToDouble(text, out val, GH_Conversion.Secondary)) && val > 0)
                    {
                        if (lineWidth)
                            _model.glLineWidth = val;
                        else
                            _model.glPointSize = val;
                        ExpirePreview(true);
                    }
                    break;
                case System.Windows.Forms.Keys.Escape:
                    sender.CloseEntireMenuStructure();
                    break;
            }
            RedrawViewportControl();
        }

        GLSLEditorDialog _activeEditor;
        void OpenEditor()
        {
            if (_activeEditor!=null)
            {
                _activeEditor.Focus();
                return;
            }
            string savedVS = _model.VertexShaderCode;
            string savedGS = _model.GeometryShaderCode;
            string savedTC = _model.TessellationControlCode;
            string savedTE = _model.TessellationEvalualtionCode;
            string savedFS = _model.FragmentShaderCode;
            string savedXfrmFeedbackVertex = _model.TransformFeedbackShaderCode;
            string savedSlang = _model.SlangCode;

            _activeEditor = new GLSLEditorDialog(_model, false, NickName);

            var parent = Rhino.UI.Runtime.PlatformServiceProvider.Service.GetEtoWindow(Grasshopper.Instances.DocumentEditor.Handle);
            _model.Modified = false;
            _activeEditor.Closed += (s, e) =>
            {
                var dlg = _activeEditor;
                _activeEditor = null;
                if (!dlg.Canceled)
                {
                    if (_model.Modified)
                    {
                        var doc = OnPingDocument();
                        doc?.Modified();
                    }
                }
                else
                {
                    _model.VertexShaderCode = savedVS;
                    _model.GeometryShaderCode = savedGS;
                    _model.FragmentShaderCode = savedFS;
                    _model.TessellationControlCode = savedTC;
                    _model.TessellationEvalualtionCode = savedTE;
                    _model.TransformFeedbackShaderCode = savedXfrmFeedbackVertex;
                    _model.SlangCode = savedSlang;
                }
                _model.Modified = false;
                //recompile shader if necessary
                bool changed = _model.Language == ShaderLanguage.Slang ? _model.SlangCode != savedSlang : _model.ProgramId == 0;
                if (changed)
                    ExpireSolution(true);
            };
            _activeEditor.Owner = parent;
            _activeEditor.Show();
        }

        void Export()
        {
            var saveDlg = new Eto.Forms.SaveFileDialog();
            saveDlg.Filters.Add(new Eto.Forms.FileFilter("HTML file", new string[] { "html" }));
            var parent = Rhino.UI.Runtime.PlatformServiceProvider.Service.GetEtoWindow(Grasshopper.Instances.DocumentEditor.Handle);
            var ghDocPath = OnPingDocument()?.FilePath;
            if( !string.IsNullOrWhiteSpace(ghDocPath))
            {
                string path = System.IO.Path.GetDirectoryName(ghDocPath);
                string filename = System.IO.Path.GetFileNameWithoutExtension(ghDocPath);
                path = System.IO.Path.Combine(path, filename + ".html");
                saveDlg.FileName = path;
            }
            if (saveDlg.ShowDialog(parent) == Eto.Forms.DialogResult.Ok)
            {
                _model.ExportToHtml(saveDlg.FileName, this);
            }
        }

        public static void UpdateContext(DrawEventArgs args)
        {
            _hglrc = OpenGL.wglGetCurrentContext();
            _viewSerialNumber = args.Display.Viewport.ParentView.RuntimeSerialNumber;
        }

        static bool _conduitEnabled = false;
        static void PostDrawObjects(object sender, DrawEventArgs args)
        {
            if (_activeShaderComponents.Count < 1)
                return;

            var technology = args.Display.Technology;
            SlangShader.SetDrawnTechnology(technology);
            SlangBuiltIn.FrameTimes.BeginFrame(args.Display);
            ComputeFrames.BeginViewport(args.Display);

            // This finds the frame textures that shaders use, which also decide the order
            var frameTextures = new HashSet<string>();
            var computeComponents = new List<GLComputeComponent>();
            foreach (var component in _activeShaderComponents)
            {
                if (component._model.Language != ShaderLanguage.Slang || component.Hidden)
                    continue;
                if (component._model.Slang.Prepare(args.Display, component._model.DrawMode))
                {
                    frameTextures.UnionWith(component._model.Slang.FrameTextureIds);
                    GLComputeComponent.Prepare(args.Display, component._model.Slang.ComputeBufferIds, computeComponents);
                }
            }
            foreach (var component in computeComponents)
                frameTextures.UnionWith(component.Compute.FrameTextureIds);
            SortComponents();

            // Do not touch OpenGL unless there is something that needs it
            var glslComponents = _activeShaderComponents.FindAll(c => c._model.Language == ShaderLanguage.Glsl);
            bool drawGlsl = glslComponents.Count > 0 && technology == DisplayTechnology.OpenGL;
            if (drawGlsl)
            {
                if (!OpenGL.Initialized)
                    OpenGL.Initialize();
                drawGlsl = OpenGL.IsAvailable;
            }
            if (drawGlsl)
                UpdateContext(args);

            using (IDisposable lifetimeObject = drawGlsl ? PerFrameCache.BeginFrame(args.Display, glslComponents) : null)
            {
                FrameTextures.BeginFrame(args.Display, frameTextures);
                foreach (var component in computeComponents)
                {
                    component.Compute.Run(args.Display);
                    if (component.Compute.IsAnimated && !GLSLEditorDialog.EditorsOpen)
                        AnimationTimerEnabled = true;
                }
                foreach (var component in _activeShaderComponents)
                {
                    if (component.Hidden)
                        continue;
                    if (!drawGlsl && component._model.Language == ShaderLanguage.Glsl)
                        continue;

                    if (!GLSLEditorDialog.EditorsOpen && !AnimationTimerEnabled)
                    {
                        string dataType;
                        int arrayLength;
                        if ((component._model.Language == ShaderLanguage.Slang && component._model.Slang.IsAnimated) ||
                            component._model.TryGetUniformType("_time", out dataType, out arrayLength) ||
                            component._model.TryGetUniformType("_date", out dataType, out arrayLength) ||
                            component._model.TryGetUniformType("_mousePosition", out dataType, out arrayLength) ||
                            component._model.TryGetUniformType("_mouseDownPosition", out dataType, out arrayLength) ||
                            component._model.TryGetUniformType("_mouseState", out dataType, out arrayLength))
                            AnimationTimerEnabled = true;
                    }

                    component._model.Draw(args.Display, component);
                    FrameTextures.CaptureOutputs(args.Display, component.InstanceGuid);
                    // GLSL components can also use the output of a Slang component
                    if (drawGlsl && component._model.Language == ShaderLanguage.Slang)
                        PerFrameCache.CaptureOutputs(args.Display, component);
                }
            }
            if (drawGlsl)
                GLRecycleBin.Recycle();
            _activeShaderComponents.Clear();
        }

        // Inputs of any type can be drawn by a shader
        public override bool IsPreviewCapable => true;

        /// <summary>
        /// Grasshopper does not draw any previews when every clipping box is empty, and the default
        /// one does not include inputs. Without this nothing is drawn when the preview of the
        /// component that makes the geometry is turned off.
        /// </summary>
        public override BoundingBox ClippingBox
        {
            get
            {
                var box = base.ClippingBox;
                box.Union(GetInputBox(this));
                // Shaders can also make their own geometry. The location of that is not known, but
                // the box has to be valid for it to be drawn.
                return box.IsValid ? box : new BoundingBox(Point3d.Origin, Point3d.Origin);
            }
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            AddToActiveComponentList(this);
        }

        public int PreviewSortOrder { get; set; } = 5;

        static List<GLShaderComponentBase> _activeShaderComponents = new List<GLShaderComponentBase>();

        static void AddToActiveComponentList(GLShaderComponentBase comp)
        {
            AnimationTimerEnabled = false;
            foreach(var component in _activeShaderComponents)
            {
                if (comp == component)
                    return;
            }
            _activeShaderComponents.Add(comp);
            SortComponents();
        }

        static void SortComponents()
        {
            var sorted = new List<GLShaderComponentBase>(_activeShaderComponents.Count);
            var visited = new HashSet<GLShaderComponentBase>();
            void Add(GLShaderComponentBase component)
            {
                if (!visited.Add(component))
                    return;
                // everything that a component depends on must be drawn first
                foreach (var upstream in component.RequiredUpstreamComponents().OrderBy(c => c.PreviewSortOrder))
                    Add(upstream);
                sorted.Add(component);
            }
            foreach (var component in _activeShaderComponents.OrderBy(c => c.PreviewSortOrder))
                Add(component);
            _activeShaderComponents.Clear();
            _activeShaderComponents.AddRange(sorted);
        }

        /// <summary>
        /// If this component uses texture inputs that are the result of other
        /// components, then those other components must be drawn before this
        /// component (they are "upstream")
        /// </summary>
        /// <returns></returns>
        HashSet<GLShaderComponentBase> RequiredUpstreamComponents()
        {
            var upstream = new HashSet<GLShaderComponentBase>();

            // Just assume that all sampler inputs are the same across iterations for GLSL.
            var samplers = _model.Language == ShaderLanguage.Slang ?
                _model.Slang.FrameTextureIds :
                _model.GetUniformsAndAttributes(0).GetComponentSamplers();
            HashSet<Guid> ids = new HashSet<Guid>();
            foreach(var sampler in samplers)
            {
                if (FrameTextures.IsComponentOutput(sampler, out Guid componentId))
                    ids.Add(componentId);
            }

            foreach(var id in ids)
            {
                foreach(var component in _activeShaderComponents)
                {
                    if (component == this)
                        continue;
                    if (component.InstanceGuid == id)
                        upstream.Add(component);
                }
            }
            return upstream;
        }

        public IGH_Param CreateParameter(GH_ParameterSide side, int index)
        {
            if (side == GH_ParameterSide.Input)
                return new Param_ScriptVariable
                {
                    NickName = GH_ComponentParamServer.InventUniqueNickname("xyzuvwst", Params.Input),
                    Name = NickName,
                    Description = "Script variable " + NickName,
                    Access = GH_ParamAccess.list
                };
            return null;
        }

        bool IGH_VariableParameterComponent.DestroyParameter(GH_ParameterSide side, int index)
        {
            return true;
        }

        public virtual bool CanInsertParameter(GH_ParameterSide side, int index)
        {
            return side == GH_ParameterSide.Input;
        }

        bool IGH_VariableParameterComponent.CanRemoveParameter(GH_ParameterSide side, int index)
        {
            return (this as IGH_VariableParameterComponent).CanInsertParameter(side, index);
        }

        void IGH_VariableParameterComponent.VariableParameterMaintenance()
        {
            foreach (IGH_Param param in Params.Input)
                param.Name = param.NickName;
        }
    }
}
