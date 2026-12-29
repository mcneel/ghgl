# ghgl
OpenGL shader support in Grasshopper

See the wiki for instructions to use
https://github.com/mcneel/ghgl/wiki

Bugs and wishes can be found at
https://mcneel.myjetbrains.com/youtrack/issues/GHGL

-----

Videos on using GhGL can be found on youtube at
https://www.youtube.com/playlist?list=PLs-XUlmGDNIxuQTOSBrknv5EvlrpGCxTs

![ghgl preview](https://img.youtube.com/vi/ZwBptnbeFHE/maxresdefault.jpg)


#### Slang shaders

New components use the [Slang](https://shader-slang.org) shading language and draw with
`Rhino.Display.ShaderProgram`, which needs Rhino 9.4 and works with every display technology that
Rhino supports, including Metal on Mac. The source has one `[shader("vertex")]` and one
`[shader("fragment")]` function.

- Component inputs are matched by name to `uniform` variables, `Texture2D`, `StructuredBuffer` and
  the parameters of the vertex function
- To work on Mac, return a struct from the vertex function or give its `out` parameters semantics, for
  example `out float3 normal : TEXCOORD0`. Metal needs one of these
- _Insert Built-In Uniform_ in the editor lists the values that do not need an input
- Right click on a GL Shader component and use _Vertex Count_ to set how many vertices to draw when the
  vertex function only uses `SV_VertexID`. When the number depends on other data, add an input named
  `_vertexCount`. It is used instead of the setting
- An input named `_instanceCount` draws everything more than once, with a different `SV_InstanceID`. Declare
  `uniform int _instanceCount` to also use the number in the shader
- Texture coordinate (0,0) is the lower left of an image. In GLSL shaders it is the upper left

Slang samples are in `samples/slang`. These were made for Slang and are good ones to start with:

- `raymarch_blobs` - blobs that melt together, drawn without a mesh. Writes `SV_Depth` so other geometry can go through them
- `grass` - a field that moves in the wind and bends away from the mouse, made from a list of points
- `zebra` - reflected stripes that show how smooth a surface is
- `attractor` - points that flow along a Lorenz, Aizawa or Halvorsen attractor
- `dissolve` - noise makes holes with glowing edges
- `hologram` - moving lines, bright edges and glitches
- `flow_lines` - lines traced through a field of points that can be dragged, with pulses that move along them
- `section_cut` - cuts a mesh with a plane, with a glowing edge and a different color inside
- `facade` - panels on a curved wall that close in the sun and open near a point
- `ocean` - waves with foam that reflect the sky, drawn without a mesh

The rest are copies of definitions in `samples`, `docs` and `src/tests`.
Most of them also keep their GLSL code, so the two can be compared by changing the language. These do not, and show
how to replace a geometry shader: `billboard_02`, `edgedraw`, `point_at`, `rectangles`, `sprite`, `symbols` and
`ticks`.

Definitions made with older versions keep using GLSL, which is only drawn when Rhino uses OpenGL. The
language can be changed by right clicking on a component. This does not translate the code.

Slang shaders can not do the following yet. Use GLSL when these are needed.

- `_colorBuffer`, `_depthBuffer`, and using the output of one component as the input of another
- Geometry and tessellation shaders. Lists in a `StructuredBuffer` can often be used instead. This
  example draws a square for each point when the draw mode is GL_TRIANGLES, _Vertex Count_ is 6 and
  `_instanceCount` is the number of points

```slang
uniform float4x4 _worldToClip;
uniform float2 _viewportSize;
uniform float size;
uniform float4 color;
StructuredBuffer<float3> points;

static const float2 corners[6] = {
  float2(-1, -1), float2(1, -1), float2(1, 1),
  float2(1, 1), float2(-1, 1), float2(-1, -1)
};

[shader("vertex")]
float4 vertexMain(uint vertex : SV_VertexID, uint instance : SV_InstanceID) : SV_Position
{
  float4 position = mul(_worldToClip, float4(points[instance], 1));
  position.xy += corners[vertex] * size / _viewportSize * position.w;
  return position;
}

[shader("fragment")]
float4 fragmentMain() : SV_Target
{
  return color;
}
```

#### Build and Publish

- Until there is a RhinoCommon package for Rhino 9.4, a Debug build of Rhino is needed. See the comment in `src/ghgl.csproj`
- Choose `Release` build target
- Build in Visual Studio or run a build task in vscode
- `ghgl.gha` and associated files will be placed under `dist/`
- Open `dist/` in terminal
- Use `yak` command line to build and publish
  - `yak build --platform win`
  - `yak push ghgl-9.0.0-rh9_0-win.yak` (or whichever yak package was produced during build)