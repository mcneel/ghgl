using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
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
    /// Runs Slang compute functions, in the order that they are in the code. There is an output for each RWStructuredBuffer, RWTexture2D and
    /// RWTexture3D in the code, which can be connected to a StructuredBuffer, Texture2D or Texture3D of a GL Shader or
    /// another GL Compute component.
    /// It only runs while something that is drawn uses the results.
    /// </summary>
    [Guid("6B0E3C52-6C0B-4E0E-9D43-4B1D5F0A7C98")]
    public class GLComputeComponent : GH_Component, IGH_VariableParameterComponent
    {
        readonly GLSLViewModel _model = new GLSLViewModel();
        GLSLEditorDialog _activeEditor;
        BoundingBox _inputBox = BoundingBox.Empty;

        const string DefaultCode = @"// Results. Starting values come from the input with the same name
RWStructuredBuffer<float4> position;

uniform int _count;
uniform float _timeDelta;

[shader(""compute"")]
[numthreads(64, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
  // This is called for groups of 64, so there can be more calls than results
  if (id.x >= uint(_count))
    return;

  // turn around the z axis
  float4 p = position[id.x];
  float s = sin(_timeDelta);
  float c = cos(_timeDelta);
  position[id.x] = float4(c * p.x - s * p.y, s * p.x + c * p.y, p.z, 1);
}
";

        public GLComputeComponent()
          : this("GL Compute", "GL Compute", "Calculate with a Slang compute shader. Connect the results to a GL Shader component to draw them", DefaultCode, false)
        {
        }

        protected GLComputeComponent(string name, string nickname, string description, string code, bool isWrangle)
          : base(name, nickname, description, "Display", "Preview")
        {
            GlslifyPackage.Initialize(); // the editor uses this
            _model.Language = ShaderLanguage.Slang;
            _model.Slang.IsCompute = true;
            _model.Slang.IsWrangle = isWrangle;
            _model.SlangCode = code;
            Compute = new ComputeShader(_model.Slang);
        }

        internal ComputeShader Compute { get; }

        internal WrangleSource Wrangle => _model.Slang.Wrangle;

        /// <summary>
        /// Box around the inputs. Components that draw the results use this, because the location of
        /// the results is only known by the GPU.
        /// </summary>
        internal BoundingBox InputBox => _inputBox;

        public override Guid ComponentGuid => GetType().GUID;
        public override GH_Exposure Exposure => GH_Exposure.tertiary;
        public override bool IsPreviewCapable => false;

        protected virtual string IconName => "GL_ComputeComponent_24x24.png";

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var stream = assembly.GetManifestResourceStream($"ghgl.resources.{IconName}");
                return new System.Drawing.Bitmap(stream);
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddScriptVariableParameter("position", "position", "", GH_ParamAccess.list);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(CreateOutput("position"));
        }

        protected static IGH_Param CreateOutput(string name)
        {
            var rc = new Param_String { Access = GH_ParamAccess.item, MutableNickName = false };
            SetOutputName(rc, name);
            return rc;
        }

        static void SetOutputName(IGH_Param param, string name)
        {
            param.Name = name;
            param.NickName = name;
            param.Description = $"Results in {name}. Connect this to an input of a GL Shader or GL Compute component that has the same type, or to GL Read";
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetString("SlangShader", _model.SlangCode);
            writer.SetBoolean("RunEveryFrame", Compute.RunEveryFrame);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            string code = "";
            if (reader.TryGetString("SlangShader", ref code))
                _model.SlangCode = code;
            bool everyFrame = true;
            Compute.RunEveryFrame = !reader.TryGetBoolean("RunEveryFrame", ref everyFrame) || everyFrame;
            return base.Read(reader);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            Release();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
                Release();
            base.DocumentContextChanged(document, context);
        }

        void Release()
        {
            ComputeOutput.Unregister(this);
            Compute.Dispose();
        }

        protected override void SolveInstance(IGH_DataAccess data)
        {
            if (data.Iteration == 0)
            {
                ComputeOutput.Register(this);
                Compute.ClearInputs();
                if (!_model.CompileProgram())
                {
                    foreach (var error in _model.AllCompileErrors())
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error.ToString());
                }
            }

            var inputs = GLShaderComponentBase.GetInputs(this, data, 0);
            foreach (string problem in Compute.SetInputs(data.Iteration, inputs, GLShaderComponentBase.GetFolder(this)))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, problem);

            for (int i = 0; i < Params.Output.Count; i++)
                data.SetData(i, ComputeOutput.Id(InstanceGuid, data.Iteration, Params.Output[i].NickName));
        }

        protected override void AfterSolveInstance()
        {
            _inputBox = GLShaderComponentBase.GetInputBox(this);
            // Parameters can not change during a solution. Wait for the editor to close, because
            // wires would be lost when a name is only half typed
            if (_activeEditor == null && !HasRightParameters())
            {
                OnPingDocument()?.ScheduleSolution(1, document =>
                {
                    if (_activeEditor != null || HasRightParameters())
                        return;
                    UpdateParameters();
                    ExpireSolution(false);
                });
            }
            base.AfterSolveInstance();
        }

        /// <summary>true if the inputs and outputs are the ones that the code needs</summary>
        protected virtual bool HasRightParameters()
        {
            var names = Compute.Outputs.Select(p => p.Name).ToList();
            // Keep them when the code does not compile
            return names.Count == 0 || names.SequenceEqual(Params.Output.Select(p => p.NickName));
        }

        /// <summary>Called when HasRightParameters is false</summary>
        protected virtual void UpdateParameters()
        {
            var names = Compute.Outputs.Select(p => p.Name).ToList();
            if (names.Count == 0)
                return; // the code does not compile
            var unused = Params.Output.Where(p => !names.Contains(p.NickName)).ToList();
            var outputs = new List<IGH_Param>();
            foreach (string name in names)
            {
                var param = Params.Output.Find(p => p.NickName == name);
                if (param == null && unused.Count > 0)
                {
                    // It probably has a new name, so keep the wires
                    param = unused[0];
                    unused.RemoveAt(0);
                }
                if (param == null)
                {
                    param = CreateOutput(name);
                    Params.RegisterOutputParam(param);
                }
                outputs.Add(param);
            }
            foreach (var param in unused)
                Params.UnregisterOutputParameter(param, true);
            for (int i = 0; i < outputs.Count; i++)
                SetOutputName(outputs[i], names[i]);
            Params.Output.Clear();
            Params.Output.AddRange(outputs);
            Params.OnParametersChanged();
        }

        /// <summary>
        /// Find the GL Compute components that calculate something, and get them ready to run
        /// </summary>
        /// <param name="technology"></param>
        /// <param name="bufferIds">the results that are used</param>
        /// <param name="components">they are added to this, in the order that they have to run</param>
        internal static void Prepare(DisplayTechnology technology, IEnumerable<string> bufferIds, List<GLComputeComponent> components)
        {
            foreach (string id in bufferIds.ToList())
            {
                var component = ComputeOutput.FindComponent(id);
                if (component == null || components.Contains(component))
                    continue;
                Prepare(technology, component.Compute.InputBufferIds, components);
                if (component.Compute.Prepare(technology))
                    components.Add(component);
            }
        }

        public override void CreateAttributes()
        {
            Attributes = new ComputeAttributes(this);
        }

        class ComputeAttributes : GH_ComponentAttributes
        {
            readonly GLComputeComponent _component;
            public ComputeAttributes(GLComputeComponent component) : base(component)
            {
                _component = component;
            }

            public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
            {
                _component.OpenEditor();
                return base.RespondToMouseDoubleClick(sender, e);
            }
        }

        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalMenuItems(menu);

            var tsi = new ToolStripMenuItem("&Edit code...", null, (sender, e) => OpenEditor());
            tsi.Font = new System.Drawing.Font(tsi.Font, System.Drawing.FontStyle.Bold);
            menu.Items.Add(tsi);

            tsi = new ToolStripMenuItem("Run");
            AppendRunHelper(tsi, "Every Frame", true, "Continue with the results of the previous frame. Use this for simulations");
            AppendRunHelper(tsi, "When Inputs Change", false, "Calculate once from the starting values");
            menu.Items.Add(tsi);

            tsi = new ToolStripMenuItem("Restart", null, (sender, e) =>
            {
                Compute.Restart();
                ExpireSolution(true); // something can read the results
            });
            tsi.ToolTipText = $"Go back to the starting values. An input named {ComputeIteration.ResetName} does the same";
            menu.Items.Add(tsi);
        }

        void AppendRunHelper(ToolStripMenuItem parent, string name, bool everyFrame, string description)
        {
            var tsi = new ToolStripMenuItem(name, null, (sender, e) =>
            {
                if (Compute.RunEveryFrame == everyFrame)
                    return;
                RecordUndoEvent("Run " + name);
                Compute.RunEveryFrame = everyFrame;
                Compute.Restart();
                OnPingDocument()?.Modified();
                ExpireSolution(true);
            });
            tsi.ToolTipText = description;
            tsi.Checked = Compute.RunEveryFrame == everyFrame;
            parent.DropDown.Items.Add(tsi);
        }

        protected bool IsEditorOpen => _activeEditor != null;

        protected void ReplaceCode(string code)
        {
            RecordUndoEvent("Replace code");
            _model.SlangCode = code;
            OnPingDocument()?.Modified();
            ExpireSolution(true);
        }

        void OpenEditor()
        {
            if (_activeEditor != null)
            {
                _activeEditor.Focus();
                return;
            }
            string savedCode = _model.SlangCode;
            var parent = Rhino.UI.Runtime.PlatformServiceProvider.Service.GetEtoWindow(Grasshopper.Instances.DocumentEditor.Handle);
            _model.Modified = false;
            _activeEditor = new GLSLEditorDialog(_model, false, NickName);
            _activeEditor.Closed += (s, e) =>
            {
                bool canceled = _activeEditor.Canceled;
                _activeEditor = null;
                if (canceled)
                    _model.SlangCode = savedCode;
                else if (_model.Modified)
                    OnPingDocument()?.Modified();
                _model.Modified = false;
                // The program is gone when the code was changed and then restored
                if (_model.SlangCode != savedCode || _model.Slang.NeedsCompile)
                    ExpireSolution(true);
            };
            _activeEditor.Owner = parent;
            _activeEditor.Show();
        }

        public virtual bool CanInsertParameter(GH_ParameterSide side, int index) => side == GH_ParameterSide.Input;

        public virtual bool CanRemoveParameter(GH_ParameterSide side, int index) => side == GH_ParameterSide.Input;

        public IGH_Param CreateParameter(GH_ParameterSide side, int index)
        {
            if (side != GH_ParameterSide.Input)
                return null; // the code decides
            return new Param_ScriptVariable
            {
                NickName = GH_ComponentParamServer.InventUniqueNickname("xyzuvwst", Params.Input),
                Name = NickName,
                Description = "Script variable " + NickName,
                Access = GH_ParamAccess.list
            };
        }

        public bool DestroyParameter(GH_ParameterSide side, int index) => true;

        public virtual void VariableParameterMaintenance()
        {
            foreach (var param in Params.Input)
            {
                param.Name = param.NickName;
                param.Optional = true;
            }
            foreach (var param in Params.Output)
                param.MutableNickName = false;
        }
    }
}
