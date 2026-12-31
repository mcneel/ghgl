using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace ghgl
{
    /// <summary>
    /// Copies the results of a GL Compute component from the GPU, so other components can use them
    /// </summary>
    [Guid("0D6C7E4F-3B0A-4C55-8D0B-92F1A7C4E6B3")]
    public class GLReadComponent : GH_Component
    {
        public GLReadComponent()
          : base("GL Read", "GL Read", "Read the results of a GL Compute component as points and numbers", "Display", "Preview")
        {
        }

        public override Guid ComponentGuid => GetType().GUID;
        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var stream = assembly.GetManifestResourceStream("ghgl.resources.GL_ReadComponent_24x24.png");
                return new System.Drawing.Bitmap(stream);
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Results", "R", "Output of a GL Compute component", GH_ParamAccess.item);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddPointParameter("Points", "P", "The first three numbers of each result. Empty when results only have one number", GH_ParamAccess.list);
            pManager.AddNumberParameter("X", "X", "First number of each result", GH_ParamAccess.list);
            pManager.AddNumberParameter("Y", "Y", "Second number of each result", GH_ParamAccess.list);
            pManager.AddNumberParameter("Z", "Z", "Third number of each result", GH_ParamAccess.list);
            pManager.AddNumberParameter("W", "W", "Fourth number of each result", GH_ParamAccess.list);
        }

        protected override void SolveInstance(IGH_DataAccess data)
        {
            string id = null;
            if (!data.GetData(0, ref id))
                return;
            var component = ComputeOutput.FindComponent(id);
            if (component == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "R needs to be connected to an output of a GL Compute component");
                return;
            }
            if (component.RuntimeMessageLevel == GH_RuntimeMessageLevel.Error)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The GL Compute component has an error");
                return;
            }

            // Results have to come from the technology that also draws them
            var technology = SlangShader.ViewportTechnology;
            if (technology == DisplayTechnology.None || !GpuCompute.IsSupported(technology))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The display technology of the active view can not run compute shaders");
                return;
            }

            var components = new List<GLComputeComponent>();
            GLComputeComponent.Prepare(technology, new[] { id }, components);
            string error = null;
            foreach (var upstream in components)
                error = upstream.Compute.RunWithoutView(technology) ?? error;
            if (error != null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, error);
                return;
            }

            var numbers = ComputeOutput.Read(id, out int count, out error);
            if (numbers == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, error);
                return;
            }

            int length = numbers.Length / count;
            if (count > 1)
            {
                var points = new GH_Point[length];
                for (int i = 0; i < length; i++)
                    points[i] = new GH_Point(new Point3d(numbers[i * count], numbers[i * count + 1], count > 2 ? numbers[i * count + 2] : 0));
                data.SetDataList(0, points);
            }
            for (int offset = 0; offset < count; offset++)
            {
                var values = new GH_Number[length];
                for (int i = 0; i < length; i++)
                    values[i] = new GH_Number(numbers[i * count + offset]);
                data.SetDataList(offset + 1, values);
            }
        }
    }
}
