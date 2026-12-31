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
- Declare `Texture2D _colorBuffer` or `Texture2D _depthBuffer` to read what Rhino drew before any shader components.
  Connect the C or D output of a component to an input for a `Texture2D` to read the frame after that component is
  drawn. These have one texel for each pixel and (0,0) is the upper left, so
  `_colorBuffer.Load(int3(int2(position.xy), 0))` is the pixel that is being drawn when `position` is the
  `SV_Position` input of the fragment function. Depth is in the red channel, from 0 (near) to 1 (far)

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
- `sketch` - redraws the open model as a pencil sketch. Uses `_colorBuffer` and `_depthBuffer`
- `depth_of_field` - blurs what is not in focus. Three components that use the C and D outputs of each other
- `particles` - particles that bounce off a sphere that can be dragged. Uses a GL Compute component
- `reaction_diffusion` - patterns that grow like the ones on fish and corals, with a brush point that can be dragged.
  A GL Compute component writes a texture
- `rain` - drops that land on a mesh, run down it and drip off. Uses a `Rhino::Mesh` input, and modules from Rhino for
  noise and lighting
- `flock` - birds that fly in flocks and get away from a hawk that can be dragged. Uses a `Rhino::NeighborGrid`
<<<<<<< Updated upstream
=======
- `scatter` - grass on a mesh, but not where it is steep or near a point that can be dragged. The GPU finds the places
  and counts them with `_counter`, which is connected to `_instanceCount`
- `growth` - a solid that grows like a coral around a point that can be dragged. One GL Compute component writes a
  `RWTexture3D`, and another one turns it into triangles and counts them for `_vertexCount`
- `smoke` - smoke that rises from a point that can be dragged. A GL Compute component writes a `RWTexture3D`, and a GL
  Shader follows rays through it. Uses `_depthBuffer` so other geometry can be in the smoke
- `smoke_solver` - smoke in air that flows around a mesh. One GL Compute component with nine functions moves the air and
  solves for the pressure. `_repeat_SolvePressure` sets how exact that is. Connect a closed mesh instead of the ball to
  see the air flow around it. Needs a fast graphics card. Lower the numbers for `_textureSize` when it is slow
- `cloth` - a cloth that falls on a ball that can be dragged. `_iterations` is the number of steps for each frame, and
  `_repeat_HoldTogether` is how often the threads are corrected in each step
>>>>>>> Stashed changes

The rest are copies of definitions in `samples`, `docs` and `src/tests`.
Most of them also keep their GLSL code, so the two can be compared by changing the language. These do not, and show
how to replace a geometry shader: `billboard_02`, `edgedraw`, `point_at`, `rectangles`, `sprite`, `symbols` and
`ticks`.

Definitions made with older versions keep using GLSL, which is only drawn when Rhino uses OpenGL. Right click
on a component and use _Convert to Slang_ to translate its code. GLSL components have a message about this. The GLSL code is kept, and _Shading Language_
switches between the two without translating anything.

- Components with a geometry, tessellation or transform feedback shader can not be converted
- Components that are connected by their C and D outputs all need to be converted
- A uniform with a default value and no input becomes a constant

Slang shaders can not have geometry or tessellation functions, because these do not exist on every
display technology. Lists in a `StructuredBuffer` can often be used instead. This example draws a
square for each point when the draw mode is GL_TRIANGLES, _Vertex Count_ is 6 and `_instanceCount` is
the number of points.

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

#### Modules from Rhino

Rhino has functions that every Slang shader can use. Put `import Rhino.Noise;` at the start of the code, and then call
them with `Rhino::` in front, like `Rhino::Noise(point)`. _Import Rhino Module_ in the editor lists the modules, and
typing `Rhino::` lists what is in the ones that are imported.

- `Rhino.Noise` - random numbers, `Noise`, `FractalNoise`, `CurlNoise` and `CellNoise`
- `Rhino.Color` - color spaces, and `FalseColor` for the colors of an analysis
- `Rhino.Lighting` - `DiffuseLight` and `SpecularLight` from up to 16 lights in the viewport
- `Rhino.Mesh` - find locations on a mesh
- `Rhino.Neighbors` - find points that are close to a location

Declare a `Rhino::Mesh` to use a mesh in any function, for example to make particles collide with it. The input with
the same name can be a mesh or anything that Grasshopper can convert to one. All meshes in a list are joined.

```slang
import Rhino.Mesh;
Rhino::Mesh obstacle;
```

- `obstacle.ClosestPoint(location, maxDistance)` finds the closest location, and `obstacle.Raycast(origin, direction, maxDistance)`
  the first place that a ray hits. Both return a struct with `isFound`, `position`, `normal`, `distance` and `isInside`
- The front of the faces has to be the outside. Flip a mesh when `isInside` is the wrong way around
- A mesh is copied when it changes. That takes time for large ones, so it is not for a mesh that is different in every frame

Declare a `Rhino::NeighborGrid` to find points that are close to each other. Add an input named `_neighborRadius` with
the distance to look in. Declare `uniform float _neighborRadius` to use it in the code.

```slang
import Rhino.Neighbors;
RWStructuredBuffer<float4> position;
Rhino::NeighborGrid _neighbors_position;
```

- `_neighbors_position` has the results that a GL Compute component wrote to `position` in its last step. It is made
  again before every step. There is nothing in it for the first step, unless `position` has starting values
- For any other name, connect a list of points or an output of a GL Compute component to an input with that name.
  This also works in a GL Shader
- The points have to be `float3` or `float4`. Only the first three numbers are used
- These lines go through the neighbors of particle `i`. It is one of them, so it has to be skipped

```slang
Rhino::NeighborQuery near = _neighbors_position.FindNeighbors(position[i].xyz, _neighborRadius);
while (near.Next())
{
  if (near.index != i)
    push += position[i].xyz - near.position;
}
```

The time that this takes depends on how many neighbors there are, so use a small radius when there are a lot of points.

The members of other structs are separate inputs with names like `material.color`.

#### Compute shaders

The GL Compute component runs a Slang function that is marked with `[shader("compute")]`. It writes to
`RWStructuredBuffer` and `RWTexture2D` variables, and each of these is an output of the component. Connect an output
to an input for a `StructuredBuffer` or `Texture2D` of a GL Shader or another GL Compute component. The results stay on the GPU,
so a panel only shows text that identifies them. GL Read copies them.

- An input with the name of a `RWStructuredBuffer` sets its starting values. They are 0 without one
- The function is called once for each starting value. Add an input named `_count` to use another number. Two or
  three numbers are for functions that use more than `id.x`. Declare `uniform int _count` (or `int2`, `int3`) to
  use it in the code
- The function is called in groups with the size in `[numthreads]`, so it can be called more often than `_count`. Check
  this before writing
- Right click on the component and use _Run_ to choose when it runs. _Every Frame_ continues with the results of the
  previous frame. _When Inputs Change_ calculates once from the starting values
- A simulation starts over when the starting values, `_count` or the code change, but not when other inputs do.
  _Restart_ in the menu or an input named `_reset` also do that. It stays at the first step while `_reset` is true
- `uniform int _step` is 0 the first time and `uniform float _timeDelta` is the seconds since the last step. It is
  never more than 0.1
- Declare `StructuredBuffer<float4> _previous_position` to read the results of the last step while writing to
  `RWStructuredBuffer<float4> position`. Use this when results depend on each other
- It only runs while a visible GL Shader or a GL Read uses the results, and once for each frame no matter how many
  viewports there are
- Outputs are updated when the editor is closed

These are different for textures:

- Use `RWTexture2D<float4>` or `RWTexture2D<float>`. They have 16 bit and 32 bit floats, so values can be negative or
  more than 1. Not every graphics card can filter `RWTexture2D<float>`, so read it with `Load` instead of `Sample`
- Add an input named `_textureSize` with two numbers, the width and height in pixels. Declare `uniform int2 _textureSize`
  to use it in the code. Without this input the size comes from the starting image, `_count` when that has two numbers,
  or the texture of another GL Compute component that is connected
- The function is called once for each pixel, unless there is a `_count` or a `RWStructuredBuffer` with starting values
- An input with the name of a `RWTexture2D` is for a starting image, which can be a file, a URL or a bitmap. The texture
  has the size of the image
- A `RWTexture2D<float4>` can only be written. Declare `Texture2D<float4> _previous_image` to read the results of the last
  step while writing to `RWTexture2D<float4> image`
- (0,0) is the lower left, like in other images

<<<<<<< Updated upstream
=======
A `RWTexture3D` works the same way, for example for the distance to a surface at every location in a box:

- `_textureSize` needs three numbers, the width, height and depth. The most is 2048 in each direction, but memory runs
  out before that. 256 in each direction is 128 megabytes with `float4`. `uniform int3 _textureSize` also works
- It can not have a starting image. Write the starting values when `_step` is 0
- `Texture3D` variables can only read the results of a GL Compute component. `Sample` repeats the texture, so the first
  and last pixels blend at the edges of the box

Some functions do not know how many results there will be, for example one that adds triangles to a list. Leave the count
on the GPU:

- Declare `RWStructuredBuffer<uint> _counter`. It is 0 at the start of every step, and becomes an output of the component

  ```slang
  uint first;
  InterlockedAdd(_counter[0], 3, first);
  if (first + 3 <= uint(_maximumCount))
  {
    vertices[first] = a;
    vertices[first + 1] = b;
    vertices[first + 2] = c;
  }
  ```
- Add an input named `_maximumCount` with the number of results that there is space for, when that is not `_count`. Declare
  `uniform int _maximumCount` to use it in the code
- Connect the `_counter` output to `_vertexCount` or `_instanceCount` of a GL Shader to only draw what was added
- Connect it to `_count` of another GL Compute to only run for what was added. That one has to declare
  `StructuredBuffer<uint> _count` and check `if (id.x >= _count[0]) return;`
- Both of these need to know the largest number that it can be. That is the length of the longest result that is connected to a
  `StructuredBuffer`. Add an input named `_maximumCount` to use another number, for example when a shader draws six
  vertices for each result
- GL Read returns all of the space, and the ones that were not added are 0. Read `_counter` too and split the list there

The code can have several functions that are marked with `[shader("compute")]`, for example to add forces, solve for the
pressure and move the smoke. They run one after the other in every step, in the order that they are in the code. They
share the variables, and each one gets what the ones before it wrote.

- Add an input named `_repeat_` followed by the name of a function to run that one more than once in every step, for
  example `_repeat_SolvePressure`. 0 leaves it out. `uniform int _repeat` is 0 the first time and 1 the second
  time. `_iterations` repeats all of the functions, and `_step` counts that
- Add an input named `_count_` followed by the name of a function to call it for another number than `_count`. This can also
  be the `_counter` output of another GL Compute component. `uniform int _count` is the number for the function that
  uses it
- A function that only writes textures is called once for each pixel, unless it has its own count
- `_previous_position` always has the newest results. A function that uses both `_previous_position` and `position` has to
  write every element, because the two are switched before each time that it runs. A function that only
  uses `position` changes the results in place
- `_counter` is 0 at the start of every step, and all of the functions add to the same one. `_previous__counter` is from
  the last step
- A `RWStructuredBuffer`, `RWTexture2D<float>` or `RWTexture3D<float>` can be read while it is written, when no other
  thread changes what is read. `_repeat` can choose which part to change. See `SolvePressure` in the `smoke_solver` sample
  and `HoldTogether` in `cloth`
- A `Rhino::NeighborGrid` is made once in every step, before the first function that uses it

>>>>>>> Stashed changes
Connect an output to a GL Read component to use the results in other Grasshopper components. It returns a
point for each result, and lists with the first, second, third and fourth number (X, Y, Z and W). Pixels of a
texture are in rows from left to right, starting with the bottom row.

- Grasshopper has to wait for the GPU, so leave it out when the results are only drawn
- It reads the results when a solution runs. To follow a simulation, connect a Timer to the GL Compute component
- A visible GL Shader is not needed. When nothing draws a simulation, each solution of the GL Compute component is
  one step
- Code that uses values of a view, like `_worldToClip` or `_colorBuffer`, and code that reads images
  only runs while a view is drawn

<<<<<<< Updated upstream
=======
#### Wrangles

The GL Wrangle component only needs a function named `Main`. It runs once for each value in the lists that are
connected, and the parameters of the function are the inputs and outputs of the component. The rest of the compute
shader is made for you.

```slang
import Rhino.Noise;

void Main(float3 position, out float3 moved, float size = 1.0)
{
  moved = position + Rhino::CurlNoise(position * 0.1) * size;
}
```

- Use `float`, `int`, `uint`, vectors of these like `float3`, or `bool`. The last value of a shorter list is repeated
- A default value makes an input optional
- `out` is an output, `inout` is an input and an output with the same name, and a value that is returned is named `result`.
  There can be 8 outputs
- `StructuredBuffer<float3> points` is the whole list. `Rhino::Mesh`, `float3x3` and `float4x4` also work
- `_index` is the number of the value and `_count` is how many there are. `_step`, `_time` and other uniforms from the
  menu in the editor can also be parameters
- `Rhino::NeighborGrid _neighbors_position` finds what is close to values of `position`. The component gets an input named
  `_neighborRadius`, which can also be a parameter
- `_count` sets the number of values when that is not the length of the longest list

A component with an `inout` parameter has an input named `_iterations`. Each iteration continues with the results of the
one before it. `StructuredBuffer<float3> _previous_position` has all values of `position` before the iteration. Results
always start from the inputs, unless _Run_ is changed to _Every Frame_. Hold Esc to cancel.

Connect the outputs to a GL Shader, GL Compute, GL Read or another GL Wrangle. Examples are in the right click menu.
An input named `_iterations` also works for GL Compute.

#### Tests

`src/tests` has definitions to open after a change. `compute_functions` has panels with the right numbers next to the ones
that were calculated.

>>>>>>> Stashed changes
#### Build and Publish

- Until there is a RhinoCommon package for Rhino 9.4, a Debug build of Rhino is needed. See the comment in `src/ghgl.csproj`
- Choose `Release` build target
- Build in Visual Studio or run a build task in vscode
- `ghgl.gha` and associated files will be placed under `dist/`
- Open `dist/` in terminal
- Use `yak` command line to build and publish
  - `yak build --platform win`
  - `yak push ghgl-9.0.0-rh9_0-win.yak` (or whichever yak package was produced during build)