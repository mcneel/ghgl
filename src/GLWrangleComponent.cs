using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;

namespace ghgl
{
    /// <summary>
    /// A GL Compute component that only needs a Slang function named Main. The parameters of the
    /// function are the inputs and outputs. See WrangleSource
    /// </summary>
    [Guid("5E1F0C77-3D0E-4B0A-A3D6-7C2B94F1E8A5")]
    public class GLWrangleComponent : GLComputeComponent
    {
        static readonly string[] _examples = { "Noise", "Spread", "Fall" };

        public GLWrangleComponent()
          : base("GL Wrangle", "GL Wrangle", "Run a Slang function for each value in a list. The parameters of the function are the inputs and outputs", ExampleCode("Noise"), true)
        {
            // The same as other components, so results only depend on the inputs
            Compute.RunEveryFrame = false;
        }

        protected override string IconName => "GL_WrangleComponent_24x24.png";

        static string ExampleCode(string name)
        {
            using (var stream = typeof(GLWrangleComponent).Assembly.GetManifestResourceStream($"ghgl.resources.Wrangle{name}.slang"))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd().Replace("\r\n", "\n");
        }

        // The base class calls these before there is any code
        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            var source = new WrangleSource(ExampleCode("Noise"));
            foreach (string name in source.InputNames())
                pManager.AddParameter(CreateInput(source, name));
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            var source = new WrangleSource(ExampleCode("Noise"));
            foreach (var parameter in source.Parameters.Where(p => p.IsOutput))
                pManager.AddParameter(CreateOutput(parameter.Name));
        }

        static IGH_Param CreateInput(WrangleSource source, string name)
        {
            var rc = new Param_ScriptVariable { Access = GH_ParamAccess.list, Optional = true };
            SetInputName(rc, source, name);
            return rc;
        }

        static void SetInputName(IGH_Param param, WrangleSource source, string name)
        {
            param.Name = name;
            param.NickName = name;
            param.Description = source.DescribeInput(name);
            param.MutableNickName = false; // the code decides
        }

        protected override bool HasRightParameters()
        {
            var source = Wrangle;
            // Keep them when the code can not be read
            bool hasInputs = source == null || source.Error != null || source.InputNames().SequenceEqual(Params.Input.Select(p => p.NickName));
            return hasInputs && base.HasRightParameters();
        }

        protected override void UpdateParameters()
        {
            base.UpdateParameters();
            var source = Wrangle;
            if (source == null || source.Error != null)
                return;

            var names = source.InputNames();
            var existing = Params.Input.ToList();
            var inputs = names.ConvertAll(name => existing.Find(p => p.NickName == name));
            for (int i = 0; i < names.Count; i++)
            {
                if (inputs[i] != null)
                    continue;
                // One in the same place that is not used anymore probably has a new name, so keep the wires
                var renamed = i < existing.Count && names[i][0] != '_' && !names.Contains(existing[i].NickName) &&
                    existing[i].NickName[0] != '_' ? existing[i] : null;
                inputs[i] = renamed ?? CreateInput(source, names[i]);
            }
            foreach (var param in existing)
                Params.UnregisterInputParameter(param, !inputs.Contains(param));
            for (int i = 0; i < names.Count; i++)
            {
                SetInputName(inputs[i], source, names[i]);
                Params.RegisterInputParam(inputs[i]);
            }
            Params.OnParametersChanged();
        }

        public override bool CanInsertParameter(GH_ParameterSide side, int index) => false;

        public override bool CanRemoveParameter(GH_ParameterSide side, int index) => false;

        public override void VariableParameterMaintenance()
        {
            base.VariableParameterMaintenance();
            foreach (var param in Params.Input)
                param.MutableNickName = false;
        }

        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalMenuItems(menu);
            var tsi = new ToolStripMenuItem("Replace With Example") { Enabled = !IsEditorOpen };
            foreach (string name in _examples)
                tsi.DropDown.Items.Add(new ToolStripMenuItem(name, null, (sender, e) => ReplaceCode(ExampleCode(name))));
            menu.Items.Add(tsi);
        }
    }
}
