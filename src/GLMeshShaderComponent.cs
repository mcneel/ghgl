using System.Drawing;
using System.Runtime.InteropServices;
using Grasshopper.Kernel;

namespace ghgl
{
    [Guid("FF4EB1F7-7AD6-47CD-BD2D-C50C87E13703")]
    public class GLMeshShaderComponent : GLShaderComponentBase
    {
        public GLMeshShaderComponent() : base("GL Mesh Shader", "GL Mesh", "Draw meshes with a Slang shader")
        {
            _model.DrawMode = OpenGL.GL_TRIANGLES;
            _model.VertexShaderCode =
@"#version 330

layout(location = 0) in vec3 _meshVertex;
layout(location = 1) in vec3 _meshNormal;

uniform mat4 _worldToClip;
out vec3 normal;

void main() {
  normal = _meshNormal;
  gl_Position = _worldToClip * vec4(_meshVertex , 1.0);
}
";

                _model.FragmentShaderCode =
@"#version 330

uniform vec3 _lightDirection[4];
uniform mat3 _worldToCameraNormal;

in  vec3 normal;
out vec4 fragment_color;

void main() {
  vec3 l = normalize(_lightDirection[0]);
  vec3 camNormal = _worldToCameraNormal * normal;
  float intensity = dot(l, normalize(camNormal.xyz));
  vec4 diffuse = vec4(1.0, 0.0, 1.0, 1.0);

  vec3 ambient = vec3(0.1, 0.1, 0.1) * diffuse.rgb;
  vec3 c = ambient + diffuse.rgb * abs(intensity);
  fragment_color = vec4(c, diffuse.a);
}
";

            _model.SlangCode =
@"uniform float4x4 _worldToClip;
uniform float3x3 _worldToCameraNormal;
uniform float3 _lightDirection[4];

struct VertexOutput
{
  float4 position : SV_Position;
  float3 normal;
};

[shader(""vertex"")]
VertexOutput vertexMain(float3 _meshVertex, float3 _meshNormal)
{
  VertexOutput o;
  o.position = mul(_worldToClip, float4(_meshVertex, 1));
  o.normal = mul(_worldToCameraNormal, _meshNormal);
  return o;
}

[shader(""fragment"")]
float4 fragmentMain(VertexOutput i) : SV_Target
{
  float3 l = normalize(_lightDirection[0]);
  float intensity = abs(dot(l, normalize(i.normal)));
  float3 diffuse = float3(1, 0, 1);
  return float4(diffuse * (0.1 + intensity), 1);
}
";
            _model.Language = ShaderLanguage.Slang;
        }

        protected override Bitmap Icon
        {
            get
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var stream = assembly.GetManifestResourceStream("ghgl.resources.GLSL_MeshComponent_24x24.png");
                return new Bitmap(stream);
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddMeshParameter("Mesh", "M", "Input Mesh", GH_ParamAccess.list);
        }

        public override bool CanInsertParameter(GH_ParameterSide side, int index)
        {
            return base.CanInsertParameter(side, index) && index > 0;
        }

        protected override System.Collections.Generic.List<Rhino.Geometry.Mesh> GetMeshes(IGH_DataAccess data)
        {
            var list = new System.Collections.Generic.List<Rhino.Geometry.Mesh>();
            data.GetDataList(0, list);
            list.RemoveAll(mesh => mesh == null);
            return list;
        }

        protected override void SolveInstance(IGH_DataAccess data)
        {
            SolveInstanceHelper(data, 1);
            if (_model.Language == ShaderLanguage.Slang)
                return; // uses GetMeshes
            var list = new System.Collections.Generic.List<Rhino.Geometry.Mesh>();
            if (data.GetDataList(0, list))
            {
                var uniformsAndAttributes = _model.GetUniformsAndAttributes(data.Iteration);
                foreach(var mesh in list)
                    uniformsAndAttributes.AddMesh(mesh);
            }
        }
    }
}
